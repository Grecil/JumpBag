using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>jumpbag undo --since: the range, newest first, one approval, and stopping at a failure.</summary>
public sealed class GroupUndoTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static JournalEntry Entry(string id, int minute, string outcome = Outcomes.Committed, bool irreversible = false, string? undoOf = null, string? undoneBy = null, string tier = "auto-undo") => new()
    {
        Id = id,
        ActionId = "demo.flag.set",
        Started = T0.AddMinutes(minute),
        Outcome = outcome,
        Irreversible = irreversible,
        UndoOf = undoOf,
        UndoneBy = undoneBy,
        Tier = tier,
    };

    // ----- the plan -----

    [Fact]
    public void LeavesOutUndosUndoneAndUnfinishedChanges()
    {
        var user = new[]
        {
            Entry("a", 1),
            Entry("b", 2, undoneBy: "b-undo"),           // already undone
            Entry("b-undo", 3, Outcomes.Undone, undoOf: "b"),
            Entry("c", 4, Outcomes.RolledBack),           // never kept
            Entry("d", 5, Outcomes.Refused),
            Entry("e", 6),
        };

        Assert.Equal(["e", "a"], GroupUndo.Plan("a", user).ToUndo.Select(i => i.Entry.Id));
    }

    [Fact]
    public void ListsIrreversibleChangesWithoutUndoingThem()
    {
        var plan = GroupUndo.Plan("a", [Entry("a", 1), Entry("sfc", 2, irreversible: true), Entry("c", 3)]);

        Assert.Equal(["c", "a"], plan.ToUndo.Select(i => i.Entry.Id));
        Assert.Equal("sfc", Assert.Single(plan.Irreversible).Entry.Id);
    }

    [Theory]
    [InlineData("nope", "No change nope")]
    [InlineData("a-undo", "itself an undo")]
    public void SaysWhyThereIsNoPlan(string since, string error)
    {
        var plan = GroupUndo.Plan(since, [Entry("a", 1, undoneBy: "a-undo"), Entry("a-undo", 2, Outcomes.Undone, undoOf: "a")]);

        Assert.Contains(error, plan.Error, StringComparison.Ordinal);
        Assert.Empty(plan.ToUndo);
    }

    [Fact]
    public void NothingLeftToUndoIsSaid() =>
        Assert.Contains("Nothing to undo", GroupUndo.Plan("a", [Entry("a", 1, undoneBy: "x")]).Error, StringComparison.Ordinal);

    // ----- running it -----

    [Fact]
    public void StopsAtTheFirstFailureAndReportsWhatsLeft()
    {
        var plan = GroupUndo.Plan("a", [Entry("a", 1), Entry("b", 2), Entry("c", 3), Entry("d", 4)]);
        var tried = new List<string>();

        var result = GroupUndo.Run(plan, item =>
        {
            tried.Add(item.Entry.Id);
            return item.Entry.Id == "c" ? (false, "rollback failed") : (true, "undone");
        });

        Assert.Equal(["d", "c"], tried); // nothing older is touched after the failure
        Assert.False(result.Complete);
        Assert.Equal(["d"], result.Undone.Select(i => i.Entry.Id));
        Assert.Equal("c", result.FailedAt!.Entry.Id);
        Assert.Equal(["b", "a"], result.Left.Select(i => i.Entry.Id));
    }

    // ----- end to end, through the engine: three changes to one value, undone as a group -----

    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-group-undo", Guid.NewGuid().ToString("N"));
    private readonly string keyName = Guid.NewGuid().ToString("N");
    private string KeyPath => $@"HKCU:\Software\JumpBagPlaceholder\GroupUndo\{keyName}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\JumpBagPlaceholder\GroupUndo\{keyName}", throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private (TransactionEngine Engine, Journal Journal) Setup()
    {
        var pack = Path.Combine(root, "packs", "test");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flag.set.yaml"), $$"""
            id: test.flag.set
            version: 1.0.0
            title: Set a test flag
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Remove-Item, Out-Null]
            params:
              value:
                type: string
                required: true
            capture:
              - registry_value: { path: '{{KeyPath}}', name: Flag }
            apply: flag.ps1#Apply
            verify:
              - registry_value_equals: { path: '{{KeyPath}}', name: Flag, value: $value }
            rollback: flag.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "flag.ps1"), $$"""
            function Apply {
                param([string] $Value)
                if (-not (Test-Path -Path '{{KeyPath}}')) { New-Item -Path '{{KeyPath}}' -Force | Out-Null }
                Set-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -Value $Value
            }

            function Rollback {
                param([hashtable] $Captured)
                if ($Captured.ValueExists) { Set-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -Value $Captured.Value; return }
                if (Test-Path -Path '{{KeyPath}}') { Remove-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' }
            }
            """);
        File.WriteAllText(Path.Combine(pack, "tests", "flag.Tests.ps1"), "Describe 'x' { }");

        var catalog = ActionCatalog.Load(Path.Combine(root, "packs"));
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(root, "journal"));
        return (new TransactionEngine(catalog, journal, TestEngineOptions.Safe()), journal);
    }

    private object? Flag()
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"Software\JumpBagPlaceholder\GroupUndo\{keyName}");
        return key?.GetValue("Flag");
    }

    [Fact]
    public void UndoesAGroupForRealAndPutsBackTheFirstState()
    {
        var (engine, journal) = Setup();
        var first = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "two" }, new RunRequest());
        var third = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "three" }, new RunRequest());
        Assert.Equal("three", Flag());

        // The newest was already undone by itself: the group skips it and still ends where the first began.
        Assert.Equal(Outcomes.Undone, engine.Undo(third.Id, new RunRequest()).Outcome);
        var plan = GroupUndo.Plan(first.Id, journal.Since(first.Started.AddSeconds(-1)));
        Assert.Equal(2, plan.ToUndo.Count);

        var result = GroupUndo.Run(plan, item =>
        {
            var undo = engine.Undo(item.Entry.Id, new RunRequest());
            return (undo.Outcome == Outcomes.Undone, undo.Error ?? undo.Outcome);
        });

        Assert.True(result.Complete);
        Assert.Null(Flag()); // before the first change there was no value
        Assert.All(journal.Since(first.Started.AddSeconds(-1)).Where(e => e.UndoOf is null), e => Assert.NotNull(e.UndoneBy));
    }

    /// <summary>
    /// Adds an action like test.flag.set that sets the value <paramref name="name"/>, at <paramref name="tier"/>.
    /// Its capture and verify name the key as <paramref name="spelledAs"/>, when given.
    /// </summary>
    private TransactionEngine AddAction(string id, string name, string tier = "auto-undo", string? spelledAs = null, string preconditions = "")
    {
        var named = spelledAs ?? KeyPath;
        var pack = Path.Combine(root, "packs", "test");
        var file = id.Replace("test.", "", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(pack, "actions", $"{file}.yaml"), $$"""
            id: {{id}}
            version: 1.0.0
            title: Set another test flag
            tier: {{tier}}
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Out-Null]
            params:
              value:
                type: string
                required: true
            {{preconditions}}
            capture:
              - registry_value: { path: '{{named}}', name: {{name}} }
            apply: {{file}}.ps1#Apply
            verify:
              - registry_value_equals: { path: '{{named}}', name: {{name}}, value: $value }
            rollback: {{file}}.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", $"{file}.ps1"), $$"""
            function Apply {
                param([string] $Value)
                if (-not (Test-Path -Path '{{KeyPath}}')) { New-Item -Path '{{KeyPath}}' -Force | Out-Null }
                Set-ItemProperty -Path '{{KeyPath}}' -Name '{{name}}' -Value $Value
            }

            function Rollback {
                param([hashtable] $Captured)
                if ($Captured.ValueExists) { Set-ItemProperty -Path '{{KeyPath}}' -Name '{{name}}' -Value $Captured.Value; return }
                if (Test-Path -Path '{{KeyPath}}') { Remove-ItemProperty -Path '{{KeyPath}}' -Name '{{name}}' }
            }
            """);
        var catalog = ActionCatalog.Load(Path.Combine(root, "packs"));
        Assert.Empty(catalog.Problems);
        return new TransactionEngine(catalog, new Journal(Path.Combine(root, "journal")), TestEngineOptions.Safe());
    }

    private ProcessResult UndoSince(string since, params string[] more)
    {
        Assert.False(JumpBag.Engine.Session.SessionClient.Open() is { } session && session.WhyNotMine() is null, "A JumpBag session is open: it would run this test's jumpbag command elevated and record it in your journal. End it ('jumpbag session end') and run the tests again.");
        var dll = JournalDurabilityTests.FindCliDll();
        var run = ProcessRunner.Run("dotnet", [dll, "undo", "--since", since, .. more, "--packs", Path.Combine(root, "packs"), "--journal", Path.Combine(root, "journal")], TimeSpan.FromSeconds(30))!;
        Assert.False(run.Error.Contains("with administrator rights", StringComparison.Ordinal), run.Error);
        return run;
    }

    private void SetFlag(string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\JumpBagPlaceholder\GroupUndo\{keyName}");
        key.SetValue("Flag", value, RegistryValueKind.String);
    }

    [Fact]
    public void UndoSinceReportsAlreadyUndoneItemsWhenEngineThrows()
    {
        Setup();
        var engine = AddAction("test.other.set", "Other");
        var first = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        Thread.Sleep(20);
        var second = engine.Run("test.other.set", new Dictionary<string, string> { ["value"] = "two" }, new RunRequest());
        Assert.Equal(Outcomes.Committed, first.Outcome);
        Assert.Equal(Outcomes.Committed, second.Outcome);

        // The first change's action is gone, so its undo throws after the second one is undone.
        File.Delete(Path.Combine(root, "packs", "test", "actions", "flag.set.yaml"));
        var run = UndoSince(first.Id);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"undone  {second.Id}", run.Output, StringComparison.Ordinal);
        Assert.Contains($"FAILED  {first.Id}", run.Output, StringComparison.Ordinal);
        Assert.Contains("Stopped there. 1 undone", run.Output, StringComparison.Ordinal);
    }

    /// <summary>What UndoSince passes, as the commands it suggests repeat it.</summary>
    private string Folders => $" --journal \"{Path.Combine(root, "journal")}\" --packs \"{Path.Combine(root, "packs")}\"";

    [Fact]
    public void UndoSinceStopsBeforeAnythingWhenAnOlderVersionOfTheActionMadeOne()
    {
        var (engine, journal) = Setup();
        var first = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        Thread.Sleep(20);
        engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "two" }, new RunRequest());
        var old = journal.Load(first.Id)!;
        old.ActionVersion = "0.9.0";
        journal.Save(old);

        var run = UndoSince(first.Id, "--yes");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"{first.Id} can't be undone: test.flag.set changed from 0.9.0 to 1.0.0", run.Output, StringComparison.Ordinal);
        Assert.Contains($"'jumpbag undo{Folders} <id>'", run.Output, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was changed.", run.Output.TrimEnd(), StringComparison.Ordinal);
        Assert.Equal("two", Flag());
    }

    [Fact]
    public void UndoSinceSaysWhenARollbackScriptFailedThoughTheStateIsBack()
    {
        var (engine, _) = Setup();
        var change = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        File.AppendAllText(Path.Combine(root, "packs", "test", "actions", "flag.ps1"), "\nfunction Rollback { param([hashtable] $Captured) throw 'no such thing' }\n");

        var run = UndoSince(change.Id);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"undone  {change.Id}", run.Output, StringComparison.Ordinal);
        Assert.Contains("no such thing", run.Output, StringComparison.Ordinal);
        Assert.Null(Flag());
    }

    /// <summary>A sets the flag, something else changes it, then B (Confirm-tier) sets it again.</summary>
    private (JournalEntry A, JournalEntry B, Journal Journal) AnOutsideChangeBetweenTwoChanges()
    {
        var (_, journal) = Setup();
        var engine = AddAction("test.confirm.set", "Flag", tier: "confirm");
        var a = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        SetFlag("five");
        Thread.Sleep(20);
        var b = engine.Run("test.confirm.set", new Dictionary<string, string> { ["value"] = "two" }, new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, a.Outcome);
        Assert.Equal(Outcomes.Committed, b.Outcome);
        return (a, b, journal);
    }

    [Fact]
    public void UndoSinceShowsAnOutsideChangeFirstAndChangesNothingEvenWithAConfirmTierChange()
    {
        var (a, b, journal) = AnOutsideChangeBetweenTwoChanges();

        var run = UndoSince(a.Id);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"Something else changed what {a.Id}", run.Output, StringComparison.Ordinal);
        Assert.Contains("five", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain($"Something else changed what {b.Id}", run.Output, StringComparison.Ordinal); // B found what it left
        Assert.EndsWith("Nothing was changed.", run.Output.TrimEnd(), StringComparison.Ordinal);
        Assert.Equal("two", Flag());
        Assert.All(journal.Since(a.Started.AddSeconds(-1)), e => Assert.Null(e.UndoneBy));
    }

    [Fact]
    public void UndoSinceDoesntFlagAChainOfChangesToTheSameValue()
    {
        var (engine, journal) = Setup();
        var a = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        Thread.Sleep(20);
        var b = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "two" }, new RunRequest());

        Assert.Empty(engine.GroupDifferences([b, a]));
        var run = UndoSince(a.Id);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("All 2 change(s) undone.", run.Output, StringComparison.Ordinal);
        Assert.Null(Flag());
        Assert.All(journal.Since(a.Started.AddSeconds(-1)).Where(e => e.UndoOf is null), e => Assert.NotNull(e.UndoneBy));
    }

    [Fact]
    public void UndoSinceSeesOneValueUnderTwoSpellings()
    {
        Setup();
        var engine = AddAction("test.flag-upper.set", "Flag", spelledAs: KeyPath.ToUpperInvariant());
        var a = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        Thread.Sleep(20);
        var b = engine.Run("test.flag-upper.set", new Dictionary<string, string> { ["value"] = "two" }, new RunRequest());
        Assert.Equal(Outcomes.Committed, a.Outcome);
        Assert.Equal(Outcomes.Committed, b.Outcome);

        Assert.Empty(engine.GroupDifferences([b, a]));
    }

    [Fact]
    public void TheDefaultValueHasOneSpelling()
    {
        static System.Text.Json.Nodes.JsonObject Named(string name) => new() { ["path"] = @"HKCU:\Software\X", ["name"] = name };

        Assert.Equal(TransactionEngine.RegistryTarget(Named("")), TransactionEngine.RegistryTarget(Named("(Default)")));
        Assert.NotEqual(TransactionEngine.RegistryTarget(Named("")), TransactionEngine.RegistryTarget(Named("Flag")));
    }

    [Fact]
    public void GroupDifferencesFindsAnOutsideChangeBetweenTwoChangesToTheSameValue()
    {
        var (a, b, _) = AnOutsideChangeBetweenTwoChanges();
        var engine = new TransactionEngine(ActionCatalog.Load(Path.Combine(root, "packs")), new Journal(Path.Combine(root, "journal")), TestEngineOptions.Safe());

        var found = Assert.Single(engine.GroupDifferences([b, a]));

        Assert.Equal(a.Id, found.Entry.Id);
    }

    [Fact]
    public void UndoSinceKeepsOnlyInTheCommandItSuggests()
    {
        var (a, b, _) = AnOutsideChangeBetweenTwoChanges();

        var run = UndoSince(a.Id, "--only", $"{a.Id},{b.Id}");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"'jumpbag undo{Folders} --since {a.Id} --only {a.Id},{b.Id} --yes'", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void UndoSinceWithYesSaysWhatEachUndoReplaced()
    {
        var (a, _, _) = AnOutsideChangeBetweenTwoChanges();

        var run = UndoSince(a.Id, "--yes");

        Assert.Equal(0, run.ExitCode);
        var undoneA = run.Output.IndexOf($"undone  {a.Id}", StringComparison.Ordinal);
        Assert.True(undoneA >= 0, run.Output);
        Assert.Contains("replaced", run.Output[undoneA..], StringComparison.Ordinal);
        Assert.Contains("five", run.Output[undoneA..], StringComparison.Ordinal);
        Assert.Null(Flag());
    }

    [Fact]
    public void UndoSinceNamesTheHazardAChangeWasApprovedFor()
    {
        // The precondition only names the Winlogon value: the script writes the test's own key.
        Setup();
        var engine = AddAction("test.hazard.set", "Flag", preconditions: """
            preconditions:
              - registry_write_allowed: { path: 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon', name: Shell, hive: HKCU }
            """);
        var change = engine.Run("test.hazard.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, change.Outcome);

        var run = UndoSince(change.Id);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("hazard sign-in: undo writes back where this hazard was approved: Winlogon", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyNarrowsTheGroupToTheseChanges()
    {
        var plan = GroupUndo.Only(GroupUndo.Plan("a", [Entry("a", 1), Entry("b", 2), Entry("c", 3), Entry("d", 4)]), new HashSet<string> { "a", "d" });

        Assert.Equal(["d", "a"], plan.ToUndo.Select(i => i.Entry.Id)); // b and c, made meanwhile, stay
    }

    // ----- the fixers offer to put their fixes back -----

    [Fact]
    public void AFixerOffersToPutBackFixesThatDidntHelp()
    {
        var output = new StringWriter();
        var fixes = 0;
        IReadOnlyList<string>? putBack = null;
        var broken = new DoctorReport([new DoctorCheck("dns", "failed", ["DNS doesn't work."])], "broken", true,
            [new JumpBag.Core.Network.SuggestedFix("network.dns.flush", [], "Clear the DNS cache.")]);
        var doctor = new Doctor("intro", "working", () => broken,
            fix => new ActionPlan(new CatalogAction("network", "", "", new JumpBag.Core.Packs.ActionManifest { Id = fix.Action, Tier = "auto-undo" }), new Dictionary<string, object>(), [], []),
            _ => new FixOutcome(true, "Done.") { EntryId = $"fix{++fixes}" },
            new StringReader("y\ny\ny\ny\n"),
            output)
        {
            PutBack = ids =>
            {
                putBack = ids;
                return new FixOutcome(true, "All 3 change(s) undone.");
            },
        };

        Assert.Equal(1, doctor.Run());
        Assert.Equal(["fix1", "fix2", "fix3"], putBack); // exactly the run's own fixes
        Assert.Contains("Put back the 3 change(s) this run made?", output.ToString(), StringComparison.Ordinal);
    }
}
