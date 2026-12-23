using System.Text;
using System.Xml.Linq;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>
/// Try-once for boot changes, against a fake boot store that answers bcdedit the way Windows does: arm, then a
/// restart into the copy (kept) or back into the old entry (dropped), and undo before the restart.
/// </summary>
[Collection(nameof(BootTrialTests))] // the hooks are static
public sealed class BootTrialTests : IDisposable
{
    private readonly string journal = Path.Combine(Path.GetTempPath(), "jumpbag-boottrial-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeBootStore store = new();
    private bool bitLockerSuspended;
    private int tasks;

    private readonly Func<string, string, string?> realRead = BootTrial.ReadSetting;

    public BootTrialTests()
    {
        BootTrial.ReadSetting = (entry, name) => store.Entries.TryGetValue(entry, out var settings) ? settings.GetValueOrDefault(name) : null;
        BootTrial.Hooks.Bcdedit = store.Run;
        BootTrial.Hooks.SuspendBitLocker = () => bitLockerSuspended = true;
        BootTrial.Hooks.ResumeBitLocker = () => bitLockerSuspended = false;
        BootTrial.Hooks.RegisterTask = _ => tasks++;
        BootTrial.Hooks.RemoveTask = () =>
        {
            tasks--;
            return null;
        };
    }

    public void Dispose()
    {
        BootTrial.ReadSetting = realRead;
        BootTrial.Hooks.Bcdedit = arguments => ProcessRunner.RunSystem("bcdedit.exe", arguments, TimeSpan.FromSeconds(60));
        BootTrial.Hooks.SuspendBitLocker = BootTrial.SuspendBitLockerOnce;
        BootTrial.Hooks.ResumeBitLocker = () => { };
        BootTrial.Hooks.RegisterTask = _ => { };
        BootTrial.Hooks.RemoveTask = () => null;
        if (Directory.Exists(journal))
            Directory.Delete(journal, recursive: true);
    }

    private BootTrialState Arm() => BootTrial.Arm(journal, new Dictionary<string, string?> { ["hypervisorlaunchtype"] = "Off" }, "hypervisor off");

    /// <summary>
    /// The check every boot action starts with, run as the engine runs it. The pack's own tests replace Get-BootSetting
    /// with a stand-in, which hid that the real one refused the check's empty list of names.
    /// </summary>
    [Fact]
    public void TheCheckBeforeEveryBootChangeRuns()
    {
        using var session = new ScriptSession();

        var passed = session.Invoke(Path.Combine(Repo.Root, "packs", "boot", "actions", "boot.ps1"), "NoTrialPending", new Dictionary<string, object?>(), []).Last();

        Assert.Equal("true", ScriptHost.ToJson(passed)?.ToJsonString());
    }

    [Fact]
    public void ArmingChangesOnlyACopyAndBootsItOnce()
    {
        var state = Arm();

        Assert.Equal(FakeBootStore.Windows, state.Original);
        Assert.Equal("Auto", state.Previous["hypervisorlaunchtype"]);
        Assert.Equal("Off", store.Entries[state.Trial]["hypervisorlaunchtype"]);
        Assert.Equal("Auto", store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"]); // the default is untouched
        Assert.Equal(state.Trial, store.BootSequence);
        Assert.True(bitLockerSuspended);
        Assert.Equal(1, tasks);
        Assert.NotNull(BootTrial.Pending(journal));
    }

    [Fact]
    public void WindowsStartingFromTheCopyKeepsTheChange()
    {
        var state = Arm();
        store.Restart();

        var result = BootTrial.Settle(journal);

        Assert.Contains("kept", result, StringComparison.Ordinal);
        Assert.Equal("Off", store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"]);
        Assert.DoesNotContain(state.Trial, store.DisplayOrder); // out of the boot menu at once
        Assert.True(store.Entries.ContainsKey(state.Trial)); // but Windows is running from it: deleted at the next start
        Assert.True(BootTrial.Pending(journal)!.Kept);

        store.Restart();
        BootTrial.Settle(journal);

        Assert.False(store.Entries.ContainsKey(state.Trial));
        Assert.Null(BootTrial.Pending(journal));
        Assert.Equal(0, tasks);
    }

    [Fact]
    public void NeverDeletesTheEntryWindowsIsRunningFrom()
    {
        // Found on a real PC: deleting it left {current} naming nothing, and every read of the boot entry failed until
        // the next restart (the undo that followed couldn't check itself).
        Arm();
        store.Restart();
        store.RefuseDeletingCurrent = true;

        BootTrial.Settle(journal);

        Assert.Equal(0, store.DeletesOfCurrent);
    }

    [Fact]
    public void WindowsStartingFromTheOldEntryDropsIt()
    {
        var state = Arm();
        store.Restart();
        store.Restart(); // the trial didn't get as far as the settle task: the boot manager went back to the default

        var result = BootTrial.Settle(journal);

        Assert.Contains("dropped", result, StringComparison.Ordinal);
        Assert.Equal("Auto", store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"]);
        Assert.False(store.Entries.ContainsKey(state.Trial));
        Assert.Null(BootTrial.Pending(journal));
    }

    [Fact]
    public void UndoingAKeptChangeSuspendsBitLockerForTheNextRestart()
    {
        var state = Arm();
        store.Restart();
        BootTrial.Settle(journal);
        bitLockerSuspended = false; // Windows resumes it by itself after the trial restart

        var message = BootTrial.Undo(journal, state.Original, state.Previous);

        Assert.True(bitLockerSuspended);
        Assert.Contains("BitLocker is suspended for the next restart", message, StringComparison.Ordinal);

        bitLockerSuspended = false;
        BootTrial.Undo(journal, state.Original, state.Previous);
        Assert.False(bitLockerSuspended); // nothing left to change, so nothing for BitLocker to notice
    }

    [Fact]
    public void BitLockerIsResumedWhenTheUndoCouldNotChangeTheEntry()
    {
        var state = Arm();
        store.Restart();
        BootTrial.Settle(journal);
        bitLockerSuspended = false;
        BootTrial.Hooks.Bcdedit = arguments => arguments[0] == "/set" ? new ProcessResult(1, "", "refused", false) : store.Run(arguments);

        Assert.Throws<InvalidOperationException>(() => BootTrial.Undo(journal, state.Original, state.Previous));

        Assert.False(bitLockerSuspended);
    }

    [Fact]
    public void UndoBeforeTheRestartCancelsTheTrial()
    {
        var state = Arm();

        BootTrial.Undo(journal, state.Original, state.Previous);

        Assert.False(store.Entries.ContainsKey(state.Trial));
        Assert.Null(store.BootSequence);
        Assert.False(bitLockerSuspended);
        Assert.Null(BootTrial.Pending(journal));
        Assert.Equal(0, tasks);
    }

    [Fact]
    public void UndoAfterItWasKeptPutsTheOldValueBack()
    {
        var state = Arm();
        store.Restart();
        BootTrial.Settle(journal);

        BootTrial.Undo(journal, state.Original, state.Previous);

        Assert.Equal("Auto", store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"]);
        // Until the next start deletes the copy, the status mustn't say the undone change was kept.
        var status = BootTrial.Describe(BootTrial.Pending(journal)!, "");
        Assert.StartsWith("No boot change is waiting for a restart.", status, StringComparison.Ordinal);
        Assert.DoesNotContain("was kept", status, StringComparison.Ordinal);
    }

    [Fact]
    public void AfterAKeptTrialSettingsAreReadFromTheOriginalNotTheCopyWindowsRunsFrom()
    {
        // Undo's own check re-reads the entry. While Windows still runs from the copy, reading {current} saw the copy's
        // value, the check failed, and a safety stop was set.
        var state = Arm();
        store.Restart();
        BootTrial.Settle(journal);
        BootTrial.Undo(journal, state.Original, state.Previous);

        Assert.Equal(FakeBootStore.Windows, BootTrial.SettingsEntry(journal));
        Assert.Equal("Auto", BootTrial.ReadSetting(BootTrial.SettingsEntry(journal), "hypervisorlaunchtype"));
    }

    [Fact]
    public void ASecondChangesRollbackLeavesTheFirstChangesTrialAlone()
    {
        var first = Arm();

        // A second boot action (test signing) captured, then failed to arm; its rollback undoes with what it saved.
        var result = BootTrial.Undo(journal, first.Original, new Dictionary<string, string?> { ["testsigning"] = null });

        Assert.Contains("belongs to another change", result, StringComparison.Ordinal);
        Assert.NotNull(BootTrial.Pending(journal));
        Assert.Equal(first.Trial, store.BootSequence);
    }

    [Theory]
    [InlineData(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0 }, 1)]
    [InlineData(new byte[] { 0 }, 0)]
    [InlineData(new byte[] { 30, 0, 0, 0, 0, 0, 0, 0 }, 30)]
    public void ReadsBcdIntegersFromTheHive(byte[] bytes, long value) => Assert.Equal(value, BootTrial.Integer(bytes));

    [Fact]
    public void OneTrialAtATime()
    {
        Arm();

        Assert.Throws<InvalidOperationException>(Arm);
    }

    [Fact]
    public void AFailedStepLeavesAnOrdinaryRestart()
    {
        store.FailOn = "/bootsequence";

        Assert.Throws<InvalidOperationException>(Arm);

        Assert.Single(store.Entries.Keys, k => k != FakeBootStore.Manager); // the copy was taken out again
        Assert.Null(store.BootSequence);
        Assert.Null(BootTrial.Pending(journal));
    }

    [Theory]
    [InlineData("hypervisorlaunchtype /f")]
    [InlineData("x")]
    [InlineData("")]
    public void RefusesSettingNamesThatArentOne(string name) =>
        Assert.Throws<ArgumentException>(() => BootTrial.Arm(journal, new Dictionary<string, string?> { [name] = "Off" }, "test"));

    [Fact]
    public void TheSettleTaskRunsAsSystemAfterBoot()
    {
        var xml = XDocument.Parse(BootTrial.TaskXml(@"C:\JumpBag\jumpbag.exe", @"C:\j", null));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("S-1-5-18", xml.Descendants(ns + "UserId").Single().Value);
        Assert.Single(xml.Descendants(ns + "BootTrigger"));
        Assert.StartsWith("boot settle --journal", xml.Descendants(ns + "Arguments").Single().Value, StringComparison.Ordinal);
    }

    [Fact]
    public void SettleTaskHasNoEndBoundaryAndQuotesTrailingBackslash()
    {
        var xml = XDocument.Parse(BootTrial.TaskXml(@"C:\JumpBag\jumpbag.exe", @"D:\j\", null));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Empty(xml.Descendants(ns + "EndBoundary"));
        Assert.Empty(xml.Descendants(ns + "DeleteExpiredTaskAfter"));
        Assert.Equal("boot settle --journal \"D:\\j\\\\\"", xml.Descendants(ns + "Arguments").Single().Value);
    }

    [Fact]
    public void ArmWritesStateAndRegistersTaskBeforeSettingBootSequence()
    {
        var order = new List<string>();
        BootTrial.Hooks.RegisterTask = _ =>
        {
            order.Add($"state={File.Exists(BootTrial.StatePath(journal))}");
            order.Add("task");
            tasks++;
        };
        BootTrial.Hooks.Bcdedit = arguments =>
        {
            if (arguments[0] == "/bootsequence")
                order.Add("bootsequence");
            return store.Run(arguments);
        };

        Arm();

        Assert.Equal(["state=True", "task", "bootsequence"], order);
    }

    [Fact]
    public void ArmRemovesTaskIfBootSequenceFails()
    {
        store.FailOn = "/bootsequence";

        Assert.Throws<InvalidOperationException>(Arm);

        Assert.Equal(0, tasks);
        Assert.False(File.Exists(BootTrial.StatePath(journal)));
        Assert.False(bitLockerSuspended);
    }

    /// <summary>The change whose apply armed the trial: it started before and finished after the trial was armed.</summary>
    private JournalEntry SaveTheChangeAroundArm()
    {
        var entries = new Journal(journal);
        var entry = new JournalEntry
        {
            Id = "20261221-boot",
            Started = DateTimeOffset.Now.AddSeconds(-1),
            ActionId = "boot.hypervisor.set",
            After = [null],
        };
        Arm();
        entry.Finished = DateTimeOffset.Now.AddSeconds(1);
        entry.Outcome = Outcomes.Committed;
        entries.Save(entry);
        return entry;
    }

    [Fact]
    public void SettleRecordsDroppedTrialInItsJournalEntry()
    {
        var entry = SaveTheChangeAroundArm();
        var other = new JournalEntry { Id = "20261221-later", Started = DateTimeOffset.Now.AddMinutes(1), Finished = DateTimeOffset.Now.AddMinutes(2), ActionId = "boot.testsigning.set", Outcome = Outcomes.Committed };
        new Journal(journal).Save(other);
        store.Restart();
        store.Restart(); // back into Windows: the trial didn't get as far as the settle task

        var result = BootTrial.Settle(journal);

        var saved = new Journal(journal).Load(entry.Id)!;
        Assert.Equal(Outcomes.RolledBack, saved.Outcome);
        Assert.Equal(result, saved.Error);
        Assert.Contains(saved.Steps, s => s.Phase == "boot-trial" && !s.Ok);
        Assert.Equal(Outcomes.Committed, new Journal(journal).Load(other.Id)!.Outcome);
    }

    [Fact]
    public void SettleForgetsTheAfterStateOfAKeptTrial()
    {
        // After was read while the trial waited: the kept settings differ from it, and undo mustn't call that someone else's change.
        var entry = SaveTheChangeAroundArm();
        store.Restart();

        BootTrial.Settle(journal);

        var saved = new Journal(journal).Load(entry.Id)!;
        Assert.Null(saved.After);
        Assert.Equal(Outcomes.Committed, saved.Outcome);
        Assert.Contains(saved.Steps, s => s.Phase == "boot-trial" && s.Ok);
    }

    [Fact]
    public void ACrashWhileKeepingIsKeptAtTheNextStart()
    {
        // The kept settle put the setting on the original entry, then the PC lost power before it wrote the record.
        var entry = SaveTheChangeAroundArm();
        store.Restart();
        store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"] = "Off";
        store.Restart();
        Assert.Equal(FakeBootStore.Windows, BootTrial.CurrentEntry());

        var result = BootTrial.Settle(journal);

        Assert.Contains("kept", result, StringComparison.Ordinal);
        var saved = new Journal(journal).Load(entry.Id)!;
        Assert.Equal(Outcomes.Committed, saved.Outcome);
        Assert.Contains(saved.Steps, s => s.Phase == "boot-trial" && s.Ok);
        Assert.True(BootTrial.Pending(journal)!.Kept);
    }

    [Fact]
    public void ATrialThatChangedNothingIsDroppedWhenWindowsStartsFromTheOriginal()
    {
        // The original already had the trial's value before the trial was armed: that's no sign of a kept settle.
        store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"] = "Off";
        var entry = SaveTheChangeAroundArm();
        store.Restart();
        store.Restart(); // back into Windows: the trial didn't get as far as the settle task

        var result = BootTrial.Settle(journal);

        Assert.Contains("dropped", result, StringComparison.Ordinal);
        Assert.Equal(Outcomes.RolledBack, new Journal(journal).Load(entry.Id)!.Outcome);
        Assert.Null(BootTrial.Pending(journal));
    }

    [Fact]
    public void SettleChangesNoJournalEntryWhenNoneWasRunningAtArmed()
    {
        var state = Arm();
        var before = new JournalEntry { Id = "20261221-before", Started = state.Armed.AddHours(-2), Finished = state.Armed.AddHours(-1), ActionId = "boot.hypervisor.set", Outcome = Outcomes.Committed };
        new Journal(journal).Save(before);
        store.Restart();
        store.Restart();

        BootTrial.Settle(journal);

        var saved = new Journal(journal).Load(before.Id)!;
        Assert.Equal(Outcomes.Committed, saved.Outcome);
        Assert.Empty(saved.Steps);
    }

    [Fact]
    public void SettleLeavesTheTrialAloneWhileTheJournalIsLocked()
    {
        Arm();
        store.Restart();
        using (new Journal(journal).AcquireLock())
            Assert.Throws<EngineException>(() => BootTrial.Settle(journal, TimeSpan.Zero));

        Assert.False(BootTrial.Pending(journal)!.Kept);
        Assert.Equal("Auto", store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"]);
        Assert.Equal(1, tasks);
    }

    [Fact]
    public void SettleRemovesOrphanTaskWhenNoTrialIsPending()
    {
        Directory.CreateDirectory(journal);
        tasks = 1;

        Assert.Null(BootTrial.Settle(journal));

        Assert.Equal(0, tasks);
    }

    [Fact]
    public void PendingThrowsHelpfulMessageWhenStateFileIsCorrupt()
    {
        Directory.CreateDirectory(journal);
        File.WriteAllText(BootTrial.StatePath(journal), "{ not json");

        var error = Assert.Throws<InvalidOperationException>(() => BootTrial.Pending(journal));

        Assert.Contains("BOOT-TRIAL.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("bcdedit /enum", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordHoldingNullIsDamaged()
    {
        Directory.CreateDirectory(journal);
        File.WriteAllText(BootTrial.StatePath(journal), "null");

        Assert.Contains("damaged", Assert.Throws<InvalidOperationException>(() => BootTrial.Pending(journal)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SaysWhenItsTaskCouldNotBeDeleted()
    {
        const string stays = " The task \\JumpBag\\boot-trial couldn't be deleted (denied): if it's still there, it runs again at the next start and tries once more.";
        BootTrial.Hooks.RemoveTask = () => stays;

        // Nobody reads what the settle task prints, so the journal entry of the change says it too.
        void Recorded(string id, string outcome)
        {
            var saved = new Journal(journal).Load(id)!;
            Assert.Equal(outcome, saved.Outcome);
            Assert.Contains(saved.Steps, s => s is { Phase: "boot-trial", Name: "task", Ok: true } && s.Detail == stays.Trim());
        }

        var kept = SaveTheChangeAroundArm();
        store.Restart();
        BootTrial.Settle(journal); // kept: the task stays on purpose, for the copy
        store.Restart();
        Assert.EndsWith(stays, BootTrial.Settle(journal), StringComparison.Ordinal);
        Recorded(kept.Id, Outcomes.Committed);

        store.Entries[FakeBootStore.Windows]["hypervisorlaunchtype"] = "Auto";
        var dropped = SaveTheChangeAroundArm(); // under the same id, over the first
        store.Restart();
        store.Restart(); // back in the old entry: dropped
        Assert.EndsWith(stays, BootTrial.Settle(journal), StringComparison.Ordinal);
        Recorded(dropped.Id, Outcomes.RolledBack);

        var state = Arm();
        Assert.EndsWith(stays, BootTrial.Undo(journal, state.Original, state.Previous), StringComparison.Ordinal);
    }

    [Fact]
    public void SettleValidatesSettingNamesBeforeApplying()
    {
        var state = Arm();
        state.Settings = new Dictionary<string, string?> { ["hypervisorlaunchtype /f"] = "Off" };
        File.WriteAllText(BootTrial.StatePath(journal), System.Text.Json.JsonSerializer.Serialize(state, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
        store.Restart();
        var sets = 0;
        BootTrial.Hooks.Bcdedit = arguments =>
        {
            if (arguments[0] == "/set")
                sets++;
            return store.Run(arguments);
        };

        Assert.Throws<ArgumentException>(() => BootTrial.Settle(journal));

        Assert.Equal(0, sets);
    }

    /// <summary>A boot store that answers the bcdedit commands the trial uses, as Windows prints them with /v.</summary>
    private sealed class FakeBootStore
    {
        public const string Manager = "{9dea862c-5cdd-4e70-acc1-f32b344d4795}";
        public const string Windows = "{791a51f2-f159-11f1-aa59-00155d4a8601}";

        public Dictionary<string, Dictionary<string, string>> Entries { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            [Manager] = new(StringComparer.OrdinalIgnoreCase) { ["description"] = "Windows Boot Manager", ["timeout"] = "30" },
            [Windows] = new(StringComparer.OrdinalIgnoreCase) { ["description"] = "Windows 11", ["hypervisorlaunchtype"] = "Auto" },
        };

        public List<string> DisplayOrder { get; } = [Windows];
        public string Current { get; private set; } = Windows;
        public string Default { get; } = Windows;
        public string? BootSequence { get; private set; }
        public bool RefuseDeletingCurrent { get; set; }
        public int DeletesOfCurrent { get; private set; }
        public string? FailOn { get; set; }

        /// <summary>A restart: the one-time entry if there is one (then it's gone), the default otherwise.</summary>
        public void Restart()
        {
            Current = BootSequence ?? Default;
            BootSequence = null;
        }

        private string Resolve(string id) => id switch
        {
            "{current}" => Current,
            "{default}" => Default,
            "{bootmgr}" => Manager,
            _ => id,
        };

        public ProcessResult? Run(string[] arguments)
        {
            if (FailOn is not null && arguments[0] == FailOn)
                return new ProcessResult(1, "", "The operation failed.", false);
            switch (arguments)
            {
                case ["/enum", var id, "/v"] when Entries.TryGetValue(Resolve(id), out var settings):
                    var text = new StringBuilder("Windows Boot Loader\n-------------------\n").Append($"identifier              {Resolve(id)}\n");
                    foreach (var (name, value) in settings)
                        text.Append($"{name,-24}{value}\n");
                    return Ok(text.ToString());
                case ["/copy", var source, "/d", var description]:
                    var copy = $"{{{Guid.NewGuid()}}}";
                    Entries[copy] = new(Entries[Resolve(source)], StringComparer.OrdinalIgnoreCase) { ["description"] = description };
                    DisplayOrder.Add(copy);
                    return Ok($"The entry was successfully copied to {copy}.");
                case ["/set", var id, var name, var value]:
                    Entries[Resolve(id)][name] = value;
                    return Ok("The operation completed successfully.");
                case ["/deletevalue", "{bootmgr}", "bootsequence"]:
                    BootSequence = null;
                    return Ok("");
                case ["/deletevalue", var id, var name]:
                    Entries[Resolve(id)].Remove(name);
                    return Ok("");
                case ["/bootsequence", var id]:
                    BootSequence = Resolve(id);
                    return Ok("");
                case ["/displayorder", var id, "/remove"]:
                    DisplayOrder.Remove(Resolve(id));
                    return Ok("");
                case ["/delete", var id, ..]:
                    if (Resolve(id) == Current)
                        DeletesOfCurrent++;
                    if (RefuseDeletingCurrent && Resolve(id) == Current)
                        return new ProcessResult(1, "", "The boot entry is in use.", false);
                    Entries.Remove(Resolve(id));
                    DisplayOrder.Remove(Resolve(id));
                    return Ok("");
                default:
                    return new ProcessResult(1, "", $"unexpected: {string.Join(' ', arguments)}", false);
            }
        }

        private static ProcessResult Ok(string output) => new(0, output, "", false);
    }
}

[CollectionDefinition(nameof(BootTrialTests), DisableParallelization = true)]
public sealed class BootTrialCollection;
