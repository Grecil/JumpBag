using System.Text.Json.Nodes;
using JumpBag.Core.Packs;
using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>Undo never wipes a later change to the same thing, and the vocabulary only promises what the engine does.</summary>
public sealed class UndoSafetyTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-undo-tests", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagUndoTests\{Guid.NewGuid():N}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        if (Directory.Exists(scratch))
            Directory.Delete(scratch, recursive: true);
    }

    private static string Packs() => Path.Combine(Repo.Root, "packs");

    private TransactionEngine Engine() => new(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());

    private JournalEntry Set(TransactionEngine engine, string name, string value)
    {
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = $@"HKCU:\{keySubpath}", ["name"] = name, ["type"] = "String", ["value"] = value },
            new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);
        Thread.Sleep(20); // distinct start times
        return run;
    }

    private string? Read(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keySubpath);
        return key?.GetValue(name) as string;
    }

    /// <summary>A pack with one action, test.flag.set at <paramref name="tier"/>, that sets Flag to "one". The engine puts it back.</summary>
    private TransactionEngine FlagEngine(string tier, string preconditions = "")
    {
        var packs = Path.Combine(scratch, $"{tier}-packs");
        var pack = Path.Combine(packs, "test");
        var keyPath = $@"HKCU:\{keySubpath}";
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "tests", "flag.Tests.ps1"), "Describe 'x' { }");
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flag.set.yaml"), $$"""
            id: test.flag.set
            version: 1.0.0
            title: Set a flag
            tier: {{tier}}
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Out-Null]
            {{preconditions}}
            capture:
              - registry_value: { path: '{{keyPath}}', name: Flag }
            apply: flag.ps1#Apply
            verify:
              - registry_value_equals: { path: '{{keyPath}}', name: Flag, value: one }
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "flag.ps1"), $$"""
            function Apply {
                if (-not (Test-Path -Path '{{keyPath}}')) { New-Item -Path '{{keyPath}}' -Force | Out-Null }
                Set-ItemProperty -Path '{{keyPath}}' -Name 'Flag' -Value 'one'
            }
            """);
        var catalog = ActionCatalog.Load(packs);
        Assert.Empty(catalog.Problems);
        return new TransactionEngine(catalog, new Journal(Path.Combine(scratch, $"{tier}-journal")), TestEngineOptions.Safe());
    }

    [Fact]
    public void StopsWithoutYesForAnAutoUndoChangeWhenSomethingElseChangedTheValue()
    {
        // At the auto-undo tier nothing else asks first: only the comparison stops this undo.
        var engine = FlagEngine("auto-undo");
        var first = engine.Run("test.flag.set", new Dictionary<string, string>(), new RunRequest());
        Assert.Equal(Outcomes.Committed, first.Outcome);
        using (var key = Registry.CurrentUser.CreateSubKey(keySubpath))
            key.SetValue("Flag", "external", RegistryValueKind.String);

        var ex = Assert.Throws<EngineException>(() => engine.Undo(first.Id, new RunRequest(Approved: false)));

        Assert.Contains("one", ex.Message, StringComparison.Ordinal);
        Assert.Contains("external", ex.Message, StringComparison.Ordinal);
        Assert.Contains("--yes", ex.Message, StringComparison.Ordinal);
        Assert.Equal("external", Read("Flag")); // nothing was touched
    }

    [Fact]
    public void StopsWithoutYesEvenForConfirmTierWhenSomethingElseChangedTheValue()
    {
        var engine = FlagEngine("confirm");
        var first = engine.Run("test.flag.set", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, first.Outcome);
        using (var key = Registry.CurrentUser.CreateSubKey(keySubpath))
            key.SetValue("Flag", "external", RegistryValueKind.String);

        var ex = Assert.Throws<EngineException>(() => engine.Undo(first.Id, new RunRequest(Approved: false)));

        Assert.Contains("one", ex.Message, StringComparison.Ordinal);
        Assert.Contains("external", ex.Message, StringComparison.Ordinal);
        Assert.Equal("external", Read("Flag"));
    }

    [Fact]
    public void UndoNamesTheHazardTheChangeWasApprovedFor()
    {
        // The precondition only names the Winlogon value: the script writes the test's own key.
        var engine = FlagEngine("confirm", """
            preconditions:
              - registry_write_allowed: { path: 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon', name: Shell, hive: HKCU }
            """);
        var run = engine.Run("test.flag.set", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);

        var refused = engine.Undo(run.Id, new RunRequest(Approved: false));
        var undo = engine.Undo(run.Id, new RunRequest(Approved: true));

        Assert.Equal(Outcomes.Refused, refused.Outcome);
        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.All([refused, undo], entry => Assert.Contains(entry.Steps, s => s.Phase == "hazard" && s.Detail.Contains("Winlogon", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Undo is a hazard when the value it writes back is one, not when the change was. The firewall service's own key is
    /// only named here: undo stops for the missing yes before it writes.
    /// </summary>
    [Theory]
    [InlineData(4, 2, false, true)] // the change turned it on, so undo turns it off
    [InlineData(2, 4, true, false)] // the change turned it off, so undo turns it on
    public void UndoNamesTheHazardOfTheValueItWritesBack(int saved, int written, bool approved, bool hazard)
    {
        const string path = @"HKLM:\SYSTEM\CurrentControlSet\Services\mpssvc";
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var change = new JournalEntry
        {
            Id = "20261201-120000-abc124",
            Started = DateTimeOffset.Now.AddDays(-1),
            ActionId = "registry.machine-value.set",
            ActionVersion = ActionCatalog.Load(Packs()).Find("registry.machine-value.set")!.Manifest.Version,
            Tier = "confirm",
            Outcome = Outcomes.Committed,
            Parameters = new() { ["path"] = path, ["name"] = "Start", ["type"] = "DWord", ["value"] = $"{written}" },
            Captured = [new CapturedState("registry_value", new JsonObject { ["path"] = path, ["name"] = "Start" }, new JsonObject { ["keyExists"] = true, ["valueExists"] = true, ["kind"] = "DWord", ["value"] = saved })],
        };
        if (approved)
            change.Record("hazard", "security", true, $"approved: {JumpBag.Core.Safety.Hazards.Registry(path, "Start", "4")}");
        change.Record("hazard", "disk", true, "approved: Something else. Risk."); // not about a saved value: always kept
        journal.Save(change);
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), journal, TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var refused = engine.Undo(change.Id, new RunRequest(Approved: false));

        Assert.Equal(Outcomes.Refused, refused.Outcome);
        Assert.Equal(hazard ? ["disk", "security"] : ["disk"], refused.Steps.Where(s => s.Phase == "hazard").Select(s => s.Name));
    }

    /// <summary>A pack with one action, test.state.set: a script capture that takes the parameter, and a rollback script. No guards, no registry capture.</summary>
    private (TransactionEngine Engine, Journal Journal) StateEngine(string capture, string rollback)
    {
        var packs = Path.Combine(scratch, "state-packs");
        var pack = Path.Combine(packs, "test");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "tests", "state.Tests.ps1"), "Describe 'x' { }");
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "state.set.yaml"), $$"""
            id: test.state.set
            version: 1.0.0
            title: Set some state
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Set-Content]
            params:
              service: { type: string, required: true }
            capture:
              - {{capture}}
            apply: state.ps1#Apply
            verify:
              - script: state.ps1#Ok
            rollback: state.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "state.ps1"), $$"""
            function Apply { param([string] $Service) }
            function Ok { $true }
            function Rollback {
                param([hashtable] $Captured)
                {{rollback}}
            }
            """);
        var catalog = ActionCatalog.Load(packs);
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(scratch, "state-journal"));
        return (new TransactionEngine(catalog, journal, TestEngineOptions.Safe()), journal);
    }

    [Fact]
    public void ARollbackScriptRunsWhenTheSavedParametersNoLongerBind()
    {
        var marker = Path.Combine(scratch, "rollback-ran.txt");
        var (engine, journal) = StateEngine("service_state: { name: $service }", $"Set-Content -Path '{marker}' -Value 'ran'; return 'One thing stays.'");
        var run = engine.Run("test.state.set", new Dictionary<string, string> { ["service"] = "Spooler" }, new RunRequest());
        Assert.Equal(Outcomes.Committed, run.Outcome);
        var entry = journal.Load(run.Id)!;
        entry.Parameters = [];
        journal.Save(entry);

        var undo = engine.Undo(run.Id, new RunRequest());

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.True(File.Exists(marker), string.Join(" | ", undo.Steps.Select(s => s.Detail)));
        Assert.Contains(undo.Steps, s => s is { Phase: "undo", Ok: true, Detail: "One thing stays." }); // what the script said is in the journal
    }

    [Fact]
    public void ARollbackScriptThatFailsIsNamedThoughTheSavedStateIsBack()
    {
        var (engine, journal) = StateEngine("service_state: { name: $service }", "throw 'no such thing'");
        var run = engine.Run("test.state.set", new Dictionary<string, string> { ["service"] = "Spooler" }, new RunRequest());

        var undo = engine.Undo(run.Id, new RunRequest());

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.Contains("no such thing", undo.Error, StringComparison.Ordinal);
        Assert.Null(journal.SafetyStop);
    }

    [Fact]
    public void AValueSavedWithoutItsTypeIsRefusedBeforeAnythingChanges()
    {
        var engine = Engine();
        var run = Set(engine, "Flag", "one");
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var entry = journal.Load(run.Id)!;
        entry.Captured[0] = entry.Captured[0] with { State = new JsonObject { ["keyExists"] = true, ["valueExists"] = true, ["kind"] = "Unknown", ["value"] = "old" } };
        journal.Save(entry);

        var ex = Assert.Throws<EngineException>(() => engine.Undo(run.Id, new RunRequest(Approved: true)));

        Assert.Contains("registry type", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", ex.Message, StringComparison.Ordinal);
        Assert.Equal([run.Id], journal.List().Select(e => e.Id));
        Assert.Null(journal.SafetyStop);
        Assert.Equal("one", Read("Flag"));
    }

    [Fact]
    public void UndoOfAnEntryFromTheOldMajorVersionIsRefusedBeforeAnythingChanges()
    {
        // beta.1 to beta.3 ran persistence.appinit.clear 1.0.0, which saved its values with one script capture.
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var old = new JournalEntry
        {
            Id = "20261201-120000-abc123",
            Started = DateTimeOffset.Now.AddDays(-1),
            ActionId = "persistence.appinit.clear",
            ActionVersion = "1.0.0",
            Pack = "persistence",
            Tier = "confirm",
            Outcome = Outcomes.Committed,
            Captured = [new CapturedState("script", JsonValue.Create("persistence.ps1#GetAppInit"), JsonNode.Parse("""{ "values": [] }""")!)],
        };
        journal.Save(old);

        var ex = Assert.Throws<EngineException>(() => Engine().Undo(old.Id, new RunRequest(Approved: true)));

        Assert.Contains("major version", ex.Message, StringComparison.Ordinal);
        Assert.Contains("jumpbag rollback", ex.Message, StringComparison.Ordinal);
        Assert.Equal([old.Id], journal.List().Select(e => e.Id)); // no undo entry was written, so no rollback ran
        Assert.Null(journal.Load(old.Id)!.UndoneBy);
    }

    [Fact]
    public void WithYesUndoProceedsAndRecordsWhatItReplaced()
    {
        var engine = Engine();
        var first = Set(engine, "Flag", "one");
        using (var key = Registry.CurrentUser.CreateSubKey(keySubpath))
            key.SetValue("Flag", "external", RegistryValueKind.String);

        var undo = engine.Undo(first.Id, new RunRequest(Approved: true));

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.Null(Read("Flag"));
        Assert.NotNull(undo.Replaced);
        var replaced = Assert.Single(undo.Replaced);
        Assert.Equal("external", replaced.State["value"]?.ToString());
        Assert.Contains(undo.Steps, s => s.Phase == "replaced" && s.Detail.Contains("external", StringComparison.Ordinal));
    }

    [Fact]
    public void UndoesInOrderNewestFirst()
    {
        var engine = Engine();
        var first = Set(engine, "Flag", "one");
        var second = Set(engine, "Flag", "two");

        Assert.Equal(Outcomes.Undone, engine.Undo(second.Id, new RunRequest(Approved: true)).Outcome);
        Assert.Equal("one", Read("Flag"));
        Assert.Equal(Outcomes.Undone, engine.Undo(first.Id, new RunRequest(Approved: true)).Outcome);
        Assert.Null(Read("Flag"));
    }

    [Fact]
    public void ChangesToDifferentThingsUndoInAnyOrder()
    {
        var engine = Engine();
        var first = Set(engine, "One", "1");
        Set(engine, "Two", "2");

        Assert.Equal(Outcomes.Undone, engine.Undo(first.Id, new RunRequest(Approved: true)).Outcome);
        Assert.Null(Read("One"));
        Assert.Equal("2", Read("Two"));
    }

    [Fact]
    public void UndoStillRunsRestoreWhenStateAlreadyMatchesBefore()
    {
        var customPacks = Path.Combine(scratch, "noop-packs");
        var pack = Path.Combine(customPacks, "test");
        var marker = Path.Combine(scratch, "rollback-ran.txt");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "tests", "noop.Tests.ps1"), "Describe 'x' { }");
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "noop.run.yaml"), """
            id: test.noop.run
            version: 1.0.0
            title: No-op with rollback marker
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Set-Content]
            capture:
              - script: noop.ps1#State
            apply: noop.ps1#Apply
            verify:
              - script: noop.ps1#Ok
            rollback: noop.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "noop.ps1"), $$"""
            function State { @{ same = 'yes' } }
            function Apply { }
            function Ok { $true }
            function Rollback {
                param([hashtable] $Captured)
                Set-Content -Path '{{marker}}' -Value 'ran'
            }
            """);
        var catalog = ActionCatalog.Load(customPacks);
        Assert.Empty(catalog.Problems);
        var engine = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "noop-journal")), TestEngineOptions.Safe());

        var run = engine.Run("test.noop.run", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);

        var undo = engine.Undo(run.Id, new RunRequest(Approved: false));

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void UndoWorksWhenAfterCaptureFailedOrIsMissing()
    {
        var customPacks = Path.Combine(scratch, "flaky-packs");
        var pack = Path.Combine(customPacks, "test");
        var appliedMarker = Path.Combine(scratch, "applied.txt");
        var keyPath = $@"HKCU:\{keySubpath}";
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "tests", "flaky.Tests.ps1"), "Describe 'x' { }");
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flaky.set.yaml"), $$"""
            id: test.flaky.set
            version: 1.0.0
            title: Flaky after capture
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Set-Content, Out-Null]
            capture:
              - registry_value: { path: '{{keyPath}}', name: Flaky }
              - script: flaky.ps1#FlakyState
            apply: flaky.ps1#Apply
            verify:
              - registry_value_equals: { path: '{{keyPath}}', name: Flaky, value: one }
            rollback: flaky.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "flaky.ps1"), $$"""
            function FlakyState {
                if (Test-Path -Path '{{appliedMarker}}') { throw 'read failed after apply' }
                @{ ok = $true }
            }
            function Apply {
                if (-not (Test-Path -Path '{{keyPath}}')) { New-Item -Path '{{keyPath}}' -Force | Out-Null }
                Set-ItemProperty -Path '{{keyPath}}' -Name 'Flaky' -Value 'one'
                Set-Content -Path '{{appliedMarker}}' -Value '1'
            }
            function Rollback {
                param([object[]] $Captured)
                if (Test-Path -Path '{{keyPath}}') { Remove-ItemProperty -Path '{{keyPath}}' -Name 'Flaky' -ErrorAction SilentlyContinue }
            }
            """);
        var catalog = ActionCatalog.Load(customPacks);
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(scratch, "flaky-journal"));
        var engine = new TransactionEngine(catalog, journal, TestEngineOptions.Safe());

        var first = engine.Run("test.flaky.set", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, first.Outcome);
        Assert.NotNull(first.After);
        Assert.Equal(2, first.After.Count);
        Assert.NotNull(first.After[0]);
        Assert.Null(first.After[1]);

        File.Delete(appliedMarker);
        Assert.Equal(Outcomes.Undone, engine.Undo(first.Id, new RunRequest(Approved: false)).Outcome);
        Assert.Null(Read("Flaky"));

        var legacy = Set(Engine(), "Legacy", "one");
        var mainJournal = new Journal(Path.Combine(scratch, "journal"));
        legacy.After = null;
        mainJournal.Save(legacy);
        Assert.Equal(Outcomes.Undone, Engine().Undo(legacy.Id, new RunRequest(Approved: true)).Outcome);
        Assert.Null(Read("Legacy"));
    }

    [Fact]
    public void MatchesStateDoesNotMutateCurrentJsonObject()
    {
        var captured = JsonNode.Parse("""{"keyExists":true,"valueExists":true,"kind":"String","value":"one"}""")!;
        var current = JsonNode.Parse("""{"keyExists":true,"valueExists":true,"kind":"String","value":"one","existingParent":"Software\\Test"}""")!;

        Assert.True(StepRunner.MatchesState("registry_value", captured, current));
        Assert.Equal(@"Software\Test", current["existingParent"]?.ToString());
    }

    [Fact]
    public void UndoPersistsReplacedStateBeforeRestoreRuns()
    {
        var customPacks = Path.Combine(scratch, "persist-packs");
        var pack = Path.Combine(customPacks, "test");
        var journalDir = Path.Combine(scratch, "persist-journal");
        var snapshot = Path.Combine(scratch, "mid-restore-entry.json");
        var keyPath = $@"HKCU:\{keySubpath}";
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "tests", "persist.Tests.ps1"), "Describe 'x' { }");
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "persist.set.yaml"), $$"""
            id: test.persist.set
            version: 1.0.0
            title: Persist replaced before restore
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Get-ChildItem, Get-Content, Copy-Item, Out-Null]
            capture:
              - registry_value: { path: '{{keyPath}}', name: PersistFlag }
            apply: persist.ps1#Apply
            verify:
              - registry_value_equals: { path: '{{keyPath}}', name: PersistFlag, value: one }
            rollback: persist.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "persist.ps1"), $$"""
            function Apply {
                if (-not (Test-Path -Path '{{keyPath}}')) { New-Item -Path '{{keyPath}}' -Force | Out-Null }
                Set-ItemProperty -Path '{{keyPath}}' -Name 'PersistFlag' -Value 'one'
            }
            function Rollback {
                param([hashtable] $Captured)
                $undoFile = Get-ChildItem -Path '{{journalDir}}' -Filter '*.json' |
                    Where-Object { (Get-Content -Path $_.FullName -Raw) -match '"outcome":\s*"applying"' } |
                    Select-Object -First 1
                if ($undoFile) { Copy-Item -Path $undoFile.FullName -Destination '{{snapshot}}' -Force }
                if (Test-Path -Path '{{keyPath}}') { Remove-ItemProperty -Path '{{keyPath}}' -Name 'PersistFlag' -ErrorAction SilentlyContinue }
            }
            """);
        var catalog = ActionCatalog.Load(customPacks);
        Assert.Empty(catalog.Problems);
        var engine = new TransactionEngine(catalog, new Journal(journalDir), TestEngineOptions.Safe());

        var first = engine.Run("test.persist.set", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, first.Outcome);
        using (var key = Registry.CurrentUser.CreateSubKey(keySubpath))
            key.SetValue("PersistFlag", "external", RegistryValueKind.String);

        var undo = engine.Undo(first.Id, new RunRequest(Approved: true));

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.Null(Read("PersistFlag"));
        Assert.True(File.Exists(snapshot));
        var midRestore = JsonNode.Parse(File.ReadAllText(snapshot))!;
        var replaced = Assert.Single(midRestore["replaced"]!.AsArray())!;
        Assert.Equal("external", replaced["state"]!["value"]?.ToString());
        Assert.Contains(midRestore["steps"]!.AsArray(), s => s!["phase"]?.ToString() == "replaced");
    }

    [Fact]
    public void TheVocabularyOnlyNamesStepsTheEngineImplements()
    {
        Assert.Empty(Vocabulary.CaptureProviders.Except(StepRunner.Captures));
        Assert.Empty(Vocabulary.Checks.Except(StepRunner.Checks));
        Assert.Empty(Vocabulary.Preconditions.Except(StepRunner.Preconditions));
    }
}
