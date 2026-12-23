using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>
/// End-to-end engine tests. Each test gets its own pack and a registry key under
/// HKCU\Software\JumpBagPlaceholder\Tests that is removed afterwards.
/// </summary>
public sealed class EngineTests : IDisposable
{
    private const string Commands = "commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Remove-Item, Out-Null]";

    private readonly string root = Path.Combine(Path.GetTempPath(), "agent-engine-tests", Guid.NewGuid().ToString("N"));
    private readonly string keyName = Guid.NewGuid().ToString("N");

    private string KeySubpath => $@"Software\JumpBagPlaceholder\Tests\{keyName}";
    private string KeyPath => $@"HKCU:\{KeySubpath}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(KeySubpath, throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Script(string apply = "", string rollback = "") => $$"""
        function Apply {
            param([string] $Value)
            if (-not (Test-Path -Path '{{KeyPath}}')) { New-Item -Path '{{KeyPath}}' -Force | Out-Null }
            Set-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -Value $Value
            {{apply}}
        }

        function Rollback {
            param([hashtable] $Captured)
            {{rollback}}
            if ($Captured.ValueExists) { Set-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -Value $Captured.Value; return }
            if (Test-Path -Path '{{KeyPath}}') { Remove-Item -Path '{{KeyPath}}' -Recurse -Force }
        }
        """;

    private string Manifest(string tier = "auto-undo", string verifyValue = "$value", string extra = "", string commands = Commands) => $"""
        id: test.flag.set
        version: 1.0.0
        title: Set a test flag
        tier: {tier}
        elevation: none
        reboot: none
        touches: [registry]
        {commands}
        params:
          value:
            type: string
            required: true
        capture:
          - registry_value: {"{"} path: '{KeyPath}', name: Flag {"}"}
        apply: flag.ps1#Apply
        verify:
          - registry_value_equals: {"{"} path: '{KeyPath}', name: Flag, value: '{verifyValue}' {"}"}
        rollback: flag.ps1#Rollback
        {extra}
        """;

    private (TransactionEngine Engine, Journal Journal) Setup(string manifest, string script, EngineOptions? options = null)
    {
        var pack = Path.Combine(root, "packs", "test");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flag.set.yaml"), manifest.Replace("'$value'", "$value", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(pack, "actions", "flag.ps1"), script);
        File.WriteAllText(Path.Combine(pack, "tests", "flag.Tests.ps1"), "Describe 'x' { }");

        var catalog = ActionCatalog.Load(Path.Combine(root, "packs"));
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(root, "journal"));
        return (new TransactionEngine(catalog, journal, TestEngineOptions.Safe(options)), journal);
    }

    private object? FlagValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeySubpath);
        return key?.GetValue("Flag");
    }

    private bool KeyExists()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeySubpath);
        return key is not null;
    }

    private static readonly Dictionary<string, string> On = new() { ["value"] = "on" };

    [Fact]
    public void CommitsAndUndoes()
    {
        var (engine, journal) = Setup(Manifest(), Script());

        var run = engine.Run("test.flag.set", On, new RunRequest());
        Assert.Equal(Outcomes.Committed, run.Outcome);
        Assert.Equal("on", FlagValue());

        var undo = engine.Undo(run.Id, new RunRequest());
        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.False(KeyExists());
        Assert.Equal(undo.Id, journal.Load(run.Id)!.UndoneBy);
    }

    [Fact]
    public void RestoresAnEarlierValueOnUndo()
    {
        Registry.CurrentUser.CreateSubKey(KeySubpath)!.SetValue("Flag", "old");
        var (engine, _) = Setup(Manifest(), Script());

        var run = engine.Run("test.flag.set", On, new RunRequest());
        engine.Undo(run.Id, new RunRequest());

        Assert.Equal("old", FlagValue());
    }

    [Fact]
    public void RollsBackWhenVerifyFails()
    {
        var (engine, _) = Setup(Manifest(verifyValue: "something-else"), Script());

        var run = engine.Run("test.flag.set", On, new RunRequest());

        Assert.Equal(Outcomes.RolledBack, run.Outcome);
        Assert.False(KeyExists());
        Assert.Contains(run.Steps, s => s is { Phase: "rollback-check", Ok: true });
    }

    [Fact]
    public void RollsBackWhenAVerifyCheckThrows()
    {
        // An unknown .wslconfig key throws InvalidOperationException, like a WMI check throws ManagementException on a broken PC.
        var manifest = Manifest().ReplaceLineEndings("\n").Replace("verify:\n", "verify:\n  - wsl_config_is: { key: not-a-setting }\n", StringComparison.Ordinal);
        var (engine, _) = Setup(manifest, Script());

        var run = engine.Run("test.flag.set", On, new RunRequest());

        Assert.Equal(Outcomes.RolledBack, run.Outcome);
        Assert.False(KeyExists());
        Assert.Contains(run.Steps, s => s is { Phase: "verify", Name: "wsl_config_is", Ok: false });
    }

    [Fact]
    public void RollsBackWhenApplyThrows()
    {
        var (engine, _) = Setup(Manifest(), Script(apply: "throw 'boom'"));

        var run = engine.Run("test.flag.set", On, new RunRequest());

        Assert.Equal(Outcomes.RolledBack, run.Outcome);
        Assert.Contains("boom", run.Error);
        Assert.False(KeyExists());
    }

    [Fact]
    public void FailedRollbackSetsTheSafetyStop()
    {
        // The engine puts the value back before the script runs, so this script leaves the PC changed: the saved state decides.
        var (engine, journal) = Setup(Manifest(verifyValue: "something-else"),
            Script(rollback: $"New-Item -Path '{KeyPath}' -Force | Out-Null; Set-ItemProperty -Path '{KeyPath}' -Name 'Flag' -Value 'left behind'; throw 'rollback broke'"));

        var run = engine.Run("test.flag.set", On, new RunRequest());

        Assert.Equal(Outcomes.RollbackFailed, run.Outcome);
        Assert.NotNull(journal.SafetyStop);

        var blocked = engine.Run("test.flag.set", On, new RunRequest());
        Assert.Equal(Outcomes.Refused, blocked.Outcome);
        Assert.Contains("safety stop", blocked.Error, StringComparison.OrdinalIgnoreCase);

        // Approval doesn't lift it: --yes is the agent's word about this change, not a look at the failed one.
        Assert.Equal(Outcomes.Refused, engine.Run("test.flag.set", On, new RunRequest(Approved: true)).Outcome);

        journal.ClearSafetyStop();
        Assert.NotEqual(Outcomes.Refused, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
    }

    [Fact]
    public void ConfirmTierNeedsApproval()
    {
        var (engine, _) = Setup(Manifest(tier: "confirm"), Script());

        var refused = engine.Run("test.flag.set", On, new RunRequest(Approved: false));
        Assert.Equal(Outcomes.Refused, refused.Outcome);
        Assert.False(KeyExists());

        var approved = engine.Run("test.flag.set", On, new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, approved.Outcome);
    }

    [Fact]
    public void ConfirmTierRequestsARestorePointAndRecordsTheResult()
    {
        var (engine, _) = Setup(Manifest(tier: "confirm"), Script());

        var run = engine.Run("test.flag.set", On, new RunRequest(Approved: true));

        Assert.Equal(Outcomes.Committed, run.Outcome);
        var step = Assert.Single(run.Steps, s => s.Phase == "restore-point");
        Assert.Equal("skipped: test run", step.Detail);
    }

    [Fact]
    public void AutoUndoTierDoesNotRequestARestorePoint()
    {
        var (engine, _) = Setup(Manifest(tier: "auto-undo"), Script());

        var run = engine.Run("test.flag.set", On, new RunRequest());

        Assert.DoesNotContain(run.Steps, s => s.Phase == "restore-point");
    }

    [Fact]
    public void DeadmanRevertsWhenItsCheckFails()
    {
        var options = new EngineOptions
        {
            DeadmanWindowOverride = TimeSpan.FromMilliseconds(50),
            DeadmanRetryDelay = TimeSpan.FromMilliseconds(10),
            DeadmanAttempts = 2,
            DeadmanCheck = _ => new CheckResult(false, "simulated: the network went down"),
        };
        var (engine, _) = Setup(Manifest(extra: "deadman:\n  window_s: 15\n  check: internet_reachable"), Script(), options);

        var run = engine.Run("test.flag.set", On, new RunRequest());

        Assert.Equal(Outcomes.RolledBack, run.Outcome);
        Assert.Contains("Dead-man", run.Error);
        Assert.False(KeyExists());
    }

    [Fact]
    public void ArmsTheDeadmanBackstopOnlyForAdminActions()
    {
        var armed = 0;
        var options = new EngineOptions
        {
            DeadmanWindowOverride = TimeSpan.Zero,
            DeadmanCheck = _ => new CheckResult(true, "ok"),
            DeadmanBackstop = (_, _) => { armed++; return null; },
            IsElevated = () => true,
        };
        var perUser = Manifest(extra: "deadman: { window_s: 15, check: internet_reachable }");

        var (engine, _) = Setup(perUser, Script(), options);
        Assert.Equal(Outcomes.Committed, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
        Assert.Equal(0, armed);

        // Setup rewrites the same pack in place, so the second run sees the admin manifest.
        (engine, _) = Setup(perUser.Replace("elevation: none", "elevation: required", StringComparison.Ordinal), Script(), options);
        Assert.Equal(Outcomes.Committed, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
        Assert.Equal(1, armed);
    }

    [Fact]
    public void ScriptsMayRunCommandsTheyDontList()
    {
        // commands documents what a script runs; it doesn't limit it.
        var (engine, _) = Setup(Manifest(commands: "commands: [Set-ItemProperty]"), Script());

        Assert.True(engine.Plan("test.flag.set", On).CanRun);
        Assert.Equal(Outcomes.Committed, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
        Assert.Equal("on", FlagValue());
    }

    [Fact]
    public void ScriptsRunInFullPowerShell()
    {
        var marker = Path.Combine(root, "dotnet.txt");
        var (engine, _) = Setup(Manifest(), Script(apply: $"[System.IO.File]::WriteAllText('{marker}', 'ok'); $name = 'Get-Date'; & $name | Out-Null"));

        var run = engine.Run("test.flag.set", On, new RunRequest());

        Assert.Equal(Outcomes.Committed, run.Outcome);
        Assert.Equal("ok", File.ReadAllText(marker));
    }

    [Fact]
    public void AHazardIsNamedInThePlanAndNeedsApproval()
    {
        // Never executed (if ($false)), but a bcdedit edit in the apply script makes the change a boot hazard.
        var (engine, _) = Setup(Manifest(), Script(apply: "if ($false) { bcdedit.exe /set '{current}' testsigning on }"));

        var plan = engine.Plan("test.flag.set", On);
        Assert.True(plan.CanRun);
        Assert.True(plan.NeedsApproval);
        var hazard = Assert.Single(plan.Hazards);
        Assert.Equal("boot", hazard.Kind);
        Assert.Contains("BitLocker", hazard.ToString(), StringComparison.Ordinal);

        Assert.Equal(Outcomes.Refused, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
        Assert.False(KeyExists());

        var approved = engine.Run("test.flag.set", On, new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, approved.Outcome);
        Assert.Contains(approved.Steps, s => s.Phase == "hazard" && s.Name == "boot");
        Assert.Contains(approved.Steps, s => s.Phase == "restore-point");
    }

    [Fact]
    public void ScriptWritesToHazardKeysAreNamedNotRefused()
    {
        var hijack = @"if ($false) { Set-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\notepad.exe' -Name Debugger -Value 'x' }";
        var (engine, _) = Setup(Manifest(), Script(apply: hijack));

        var plan = engine.Plan("test.flag.set", On);

        Assert.True(plan.CanRun);
        Assert.Contains(plan.Hazards, h => h.Kind == "sign-in" && h.What.Contains("Image File Execution Options", StringComparison.Ordinal));
    }

    [Fact]
    public void PreconditionsNameRegistryAndServiceHazards()
    {
        var extra = """
            preconditions:
              - registry_write_allowed: { path: 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System', name: EnableLUA }
              - service_change_allowed: { name: Dhcp, start_type: Disabled }
            """;
        var (engine, _) = Setup(Manifest(extra: extra), Script());

        var plan = engine.Plan("test.flag.set", On);

        Assert.True(plan.CanRun);
        Assert.Contains(plan.Hazards, h => h.Kind == "security" && h.What.Contains("User Account Control", StringComparison.Ordinal));
        Assert.Contains(plan.Hazards, h => h.Kind == "core-service" && h.What.Contains("Dhcp", StringComparison.Ordinal));
    }

    [Fact]
    public void ComputedRegistryWritesRunWithoutAGuard()
    {
        var computed = Script().Replace(
            $"Set-ItemProperty -Path '{KeyPath}' -Name 'Flag' -Value $Value",
            $"$target = '{KeyPath}'; Set-ItemProperty -Path $target -Name 'Flag' -Value $Value",
            StringComparison.Ordinal);
        var (engine, _) = Setup(Manifest(), computed);

        Assert.Equal(Outcomes.Committed, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
    }

    /// <summary>Simulates a crash after apply: the entry is left at "applying", as a killed process leaves it.</summary>
    private static JournalEntry Crash(Journal journal, JournalEntry committed)
    {
        var entry = journal.Load(committed.Id)!;
        entry.Outcome = Outcomes.Applying;
        entry.Finished = null;
        journal.Save(entry);
        return entry;
    }

    [Fact]
    public void InterruptedChangeBlocksNewChangesUntilUndone()
    {
        var (engine, journal) = Setup(Manifest(), Script());
        var crashed = Crash(journal, engine.Run("test.flag.set", On, new RunRequest()));

        var blocked = engine.Run("test.flag.set", On, new RunRequest());
        Assert.Equal(Outcomes.Refused, blocked.Outcome);
        Assert.Contains("interrupted", blocked.Error);
        Assert.Equal(Outcomes.Refused, engine.Run("test.flag.set", On, new RunRequest(Approved: true)).Outcome); // nor with approval
        Assert.Equal(Outcomes.Interrupted, journal.Load(crashed.Id)!.Outcome);

        Assert.Equal(Outcomes.Undone, engine.Undo(crashed.Id, new RunRequest()).Outcome);
        Assert.False(KeyExists());
        Assert.Equal(Outcomes.Committed, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
    }

    [Fact]
    public void InterruptedChangeCanBeKeptAfterReview()
    {
        var (engine, journal) = Setup(Manifest(), Script());
        var crashed = Crash(journal, engine.Run("test.flag.set", On, new RunRequest()));

        Assert.Single(engine.CheckInterrupted());
        Assert.Equal(Outcomes.InterruptedResolved, engine.ResolveInterrupted(crashed.Id).Outcome);

        Assert.Empty(engine.CheckInterrupted());
        Assert.Equal("on", FlagValue());
        Assert.Equal(Outcomes.Committed, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
    }

    [Fact]
    public void OnlyOneChangeRunsAtATime()
    {
        var (engine, journal) = Setup(Manifest(), Script());
        journal.ChangeWait = TimeSpan.Zero;

        using (journal.AcquireLock())
        {
            var error = Assert.Throws<EngineException>(() => engine.Run("test.flag.set", On, new RunRequest()));
            Assert.Contains("in progress", error.Message);
        }

        Assert.Equal(Outcomes.Committed, engine.Run("test.flag.set", On, new RunRequest()).Outcome);
    }

    [Fact]
    public async Task ASecondChangeWaitsForTheFirst()
    {
        var (engine, journal) = Setup(Manifest(), Script());

        var held = journal.AcquireLock();
        var second = Task.Run(() => engine.Run("test.flag.set", On, new RunRequest()));
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(200)));
        held.Dispose();
        Assert.Equal(Outcomes.Committed, (await second).Outcome);
    }

    /// <summary>One refusal says everything the command still needs, and nothing about the steps it couldn't fill in.</summary>
    [Fact]
    public void MissingParametersSayWhatTheyTake()
    {
        var specs = new Dictionary<string, JumpBag.Core.Packs.ParamSpec>
        {
            ["hz"] = new() { Type = "int", Required = true, Max = 600 },
            ["state"] = new() { Type = "string", Required = true, Values = ["on", "off"] },
            ["dns"] = new() { Type = "ip[]", Required = true, Max = 4 },
        };
        var error = Assert.Throws<EngineException>(() => Parameters.Bind(specs, new Dictionary<string, string>())).Message;
        Assert.Contains("'hz' is required: a whole number up to 600.", error, StringComparison.Ordinal);
        Assert.Contains("'state' is required: one of on, off.", error, StringComparison.Ordinal);
        Assert.Contains("'dns' is required: a list with commas between the items, at most 4, each an IP address.", error, StringComparison.Ordinal);

        var problem = Assert.Single(new TransactionEngine(ActionCatalog.Load(Path.Combine(Repo.Root, "packs")), new Journal(Path.GetTempPath()), new EngineOptions { IsElevated = () => true })
            .Plan("display.refresh-rate.set", new Dictionary<string, string>()).Problems);
        Assert.DoesNotContain("Step refers", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABriefHolderOfTheLockIsWaitedFor()
    {
        var (_, journal) = Setup(Manifest(), Script());

        var held = journal.AcquireLock();
        var next = Task.Run(() => journal.AcquireLock(TimeSpan.FromSeconds(30)));
        Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(200)));
        held.Dispose();
        (await next).Dispose();
    }

    /// <summary>Windows also refuses access while it deletes the last holder's file. After a moment that's a real refusal, and it says so.</summary>
    [Fact]
    public void ALockFileThatWindowsRefusesIsNotAChangeInProgress()
    {
        var (_, journal) = Setup(Manifest(), Script());
        var path = Path.Combine(Directory.CreateDirectory(journal.Directory).FullName, "ENGINE.lock");
        File.WriteAllText(path, "");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.Contains("ENGINE.lock", Assert.Throws<EngineException>(() => journal.AcquireLock()).Message, StringComparison.Ordinal);

            var waited = System.Diagnostics.Stopwatch.StartNew(); // a wait is for a change, not for permissions
            Assert.Throws<EngineException>(() => journal.AcquireLock(TimeSpan.FromMinutes(2)));
            Assert.InRange(waited.Elapsed.TotalSeconds, 0, 30);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    /// <summary>An agent runs commands in parallel: each takes the lock for a moment, and none may be refused for it.</summary>
    [Fact]
    public void CommandsThatCheckAtTheSameMomentAllGetTheirTurn()
    {
        var (_, journal) = Setup(Manifest(), Script());

        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ => journal.AcquireLock(TimeSpan.FromSeconds(30)).Dispose());
    }

    private string Tweak(string tier = "auto-undo") => $"""
        id: test.flag.set
        version: 1.0.0
        title: Declarative test tweak
        tier: {tier}
        elevation: none
        reboot: none
        applies: explorer-restart
        touches: [registry]
        set_registry:
          - path: '{KeyPath}'
            name: Old
            type: String
            value: after
          - path: '{KeyPath}\Nested'
            name: Count
            type: DWord
            value: '7'
          - path: '{KeyPath}\Nested'
            name: Bytes
            type: Binary
            value: '3,0,1'
        """;

    [Fact]
    public void DeclarativeTweakWritesVerifiesAndUndoes()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeySubpath))
            key.SetValue("Old", "before");
        var (engine, _) = Setup(Tweak(), Script());

        var run = engine.Run("test.flag.set", new Dictionary<string, string>(), new RunRequest());

        Assert.Equal(Outcomes.Committed, run.Outcome);
        Assert.Equal(3, run.Captured.Count);
        Assert.Equal(3, run.Steps.Count(s => s is { Phase: "verify", Ok: true }));
        using (var key = Registry.CurrentUser.OpenSubKey(KeySubpath)!)
            Assert.Equal("after", key.GetValue("Old"));
        using (var nested = Registry.CurrentUser.OpenSubKey($@"{KeySubpath}\Nested")!)
        {
            Assert.Equal(7, nested.GetValue("Count"));
            Assert.Equal(new byte[] { 3, 0, 1 }, (byte[])nested.GetValue("Bytes")!);
        }

        var undo = engine.Undo(run.Id, new RunRequest());

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        using var restored = Registry.CurrentUser.OpenSubKey(KeySubpath)!;
        Assert.Equal("before", restored.GetValue("Old"));
        Assert.Null(Registry.CurrentUser.OpenSubKey($@"{KeySubpath}\Nested")); // created by the tweak, so removed
    }

    [Fact]
    public void DeclarativeTweakPlanDescribesEveryValue()
    {
        var (engine, _) = Setup(Tweak(), Script());

        var plan = engine.Plan("test.flag.set", new Dictionary<string, string>());

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
        Assert.Equal(3, plan.Steps.Count(s => s.StartsWith("Set: ", StringComparison.Ordinal)));
        Assert.Contains(plan.Steps, s => s == "Takes effect: explorer restart");
    }

    [Fact]
    public void RejectsUnknownAndInvalidParameters()
    {
        var (engine, _) = Setup(Manifest(), Script());

        var plan = engine.Plan("test.flag.set", new Dictionary<string, string> { ["value"] = "on", ["extra"] = "1" });

        Assert.Contains(plan.Problems, p => p.Contains("Unknown parameter 'extra'", StringComparison.Ordinal));
    }
    // A warning that applies is shown with the plan and recorded in the journal, but never stops the action.
    [Fact]
    public void AWarningIsShownButDoesntBlock()
    {
        var before = PlanWarnings.ReadUpdateManagement;
        PlanWarnings.ReadUpdateManagement = () => new JumpBag.Core.Settings.UpdateManagement { Wsus = true };
        try
        {
            var (engine, _) = Setup(Manifest(extra: "warnings:\n  - windows_update_managed: {}"), Script());

            var plan = engine.Plan("test.flag.set", On);
            var run = engine.Run("test.flag.set", On, new RunRequest());

            Assert.True(plan.CanRun);
            Assert.Contains(plan.Warnings, w => w.Contains("WSUS", StringComparison.Ordinal));
            Assert.Equal(Outcomes.Committed, run.Outcome);
            Assert.Contains(run.Steps, s => s.Phase == "warning");
        }
        finally
        {
            PlanWarnings.ReadUpdateManagement = before;
        }
    }

    // A change made with administrator rights isn't undone without them: refused before anything runs, so a
    // rollback can't fail halfway and set the safety stop.
    [Fact]
    public void UndoingAnAdminChangeNeedsElevationAndChangesNothingWithout()
    {
        var manifest = Manifest().Replace("elevation: none", "elevation: required", StringComparison.Ordinal);
        var (elevated, journal) = Setup(manifest, Script(), new EngineOptions { IsElevated = () => true });
        var run = elevated.Run("test.flag.set", On, new RunRequest());
        Assert.Equal(Outcomes.Committed, run.Outcome);

        var normal = new TransactionEngine(ActionCatalog.Load(Path.Combine(root, "packs")), journal, TestEngineOptions.Safe(new EngineOptions { IsElevated = () => false }));
        var refused = Assert.Throws<EngineException>(() => normal.Undo(run.Id, new RunRequest(Approved: true)));

        Assert.Contains("administrator rights", refused.Message, StringComparison.Ordinal);
        Assert.Equal("on", FlagValue());
        Assert.Null(journal.SafetyStop);
        Assert.Equal(Outcomes.Undone, elevated.Undo(run.Id, new RunRequest()).Outcome);
    }

    // pack validate asks for a registry_write_allowed guard on computed registry paths, so plans can name hazards
    // there; a plan never refuses for it.
    [Fact]
    public void ValidationAsksForAGuardOnComputedRegistryPaths()
    {
        var computed = Script().Replace(
            $"Set-ItemProperty -Path '{KeyPath}' -Name 'Flag' -Value $Value",
            $"$target = '{KeyPath}'; Set-ItemProperty -Path $target -Name 'Flag' -Value $Value",
            StringComparison.Ordinal);
        Setup(Manifest(), computed);
        var unguarded = ActionCatalog.Load(Path.Combine(root, "packs")).Find("test.flag.set")!;
        Assert.Contains(TransactionEngine.AuthoringProblems(unguarded), p => p.Contains("computed at run time", StringComparison.Ordinal));
        Assert.Empty(TransactionEngine.StaticProblems(unguarded));

        var guard = $"preconditions:\n  - registry_write_allowed:\n      path: '{KeyPath}'\n      name: Flag\n      hive: HKCU";
        Directory.Delete(Path.Combine(root, "packs"), recursive: true);
        Setup(Manifest(extra: guard), computed);
        Assert.Empty(TransactionEngine.AuthoringProblems(ActionCatalog.Load(Path.Combine(root, "packs")).Find("test.flag.set")!));
    }

    // Add-Type compiles against PowerShell's reference files, which a release's single-file programs don't have.
    [Fact]
    public void AScriptThatNeedsAddTypeIsRefusedBecauseAReleaseCantRunIt()
    {
        const string unused = "\nfunction NobodyCallsThis { Add-Type -AssemblyName System.Windows.Forms }\n";
        Setup(Manifest(), Script() + unused);
        Assert.Empty(TransactionEngine.StaticProblems(ActionCatalog.Load(Path.Combine(root, "packs")).Find("test.flag.set")!));

        Directory.Delete(Path.Combine(root, "packs"), recursive: true);
        Setup(Manifest(), "Add-Type -AssemblyName System.Windows.Forms\n" + Script());
        Assert.Contains("Add-Type", Assert.Single(TransactionEngine.StaticProblems(ActionCatalog.Load(Path.Combine(root, "packs")).Find("test.flag.set")!)), StringComparison.Ordinal);
    }

    // Admin actions run from an elevated terminal; there's no other route to administrator rights.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdminActionsNeedAnElevatedTerminal(bool elevated)
    {
        var manifest = Manifest().Replace("elevation: none", "elevation: required", StringComparison.Ordinal);
        var (engine, _) = Setup(manifest, Script(), new EngineOptions { IsElevated = () => elevated });

        var plan = engine.Plan("test.flag.set", On);

        Assert.Equal(elevated, plan.CanRun);
        Assert.Equal(!elevated, plan.Problems.Any(p => p.Contains("elevated terminal", StringComparison.Ordinal)));
    }
}
