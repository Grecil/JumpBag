using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Security;
using System.Text.Json;
using System.Text.RegularExpressions;
using JumpBag.Core;

namespace JumpBag.Engine;

/// <summary>A boot change waiting for its one trial restart.</summary>
public sealed class BootTrialState
{
    /// <summary>The entry Windows booted from when the trial was armed, which stays the default throughout.</summary>
    public string Original { get; set; } = "";

    /// <summary>The copy the change was made on, booted once.</summary>
    public string Trial { get; set; } = "";

    /// <summary>The settings tried: a value to set, or null to remove the setting.</summary>
    public Dictionary<string, string?> Settings { get; set; } = [];

    /// <summary>The original entry's values before, for undo.</summary>
    public Dictionary<string, string?> Previous { get; set; } = [];

    public DateTimeOffset Armed { get; set; }
    public bool BitLockerSuspended { get; set; }
    public string Description { get; set; } = "";

    /// <summary>The change was kept, but the copy couldn't be deleted while Windows ran from it: the next start deletes it.</summary>
    public bool Kept { get; set; }
}

/// <summary>
/// Try-once for boot changes. The change goes on a copy of the boot entry Windows is running from, and that copy is
/// booted once (bcdedit /bootsequence) while the old entry stays the default. BitLocker is suspended for exactly
/// that restart, so the changed boot doesn't ask for the recovery key. Two minutes after the next start, a SYSTEM
/// task settles it:
/// <list type="bullet">
/// <item>Windows came up from the copy: the change is made on the original entry and the copy is deleted;</item>
/// <item>Windows came up from the old entry (the copy didn't start, or crashed before it got this far, and the boot
/// manager went back to the default): the copy is deleted and nothing changed.</item>
/// </list>
/// Before the restart, undo cancels the trial. Every step is bcdedit, read back by identifier, so it works in any
/// display language.
/// </summary>
public static partial class BootTrial
{
    /// <summary>What the trial calls out to: bcdedit, BitLocker and Task Scheduler. Tests swap them for fakes.</summary>
    internal static class Hooks
    {
        public static Func<string[], ProcessResult?> Bcdedit { get; set; } = arguments => ProcessRunner.RunSystem("bcdedit.exe", arguments, TimeSpan.FromSeconds(60));
        public static Func<bool> SuspendBitLocker { get; set; } = SuspendBitLockerOnce;
        public static Action ResumeBitLocker { get; set; } = BootTrial.ResumeBitLocker;
        public static Action<string> RegisterTask { get; set; } = RegisterSettleTask;

        /// <summary>Returns a sentence, with a space before it, when the task couldn't be deleted.</summary>
        public static Func<string?> RemoveTask { get; set; } = RemoveSettleTask;
    }

    private const string StateFile = "BOOT-TRIAL.json";
    public const string TaskName = @"\JumpBag\boot-trial";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public static string StatePath(string journalDirectory) => Path.Combine(journalDirectory, StateFile);

    public static BootTrialState? Pending(string journalDirectory)
    {
        var path = StatePath(journalDirectory);
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonSerializer.Deserialize<BootTrialState>(File.ReadAllText(path), Json) ?? throw Damaged(path);
        }
        catch (JsonException)
        {
            throw Damaged(path);
        }
    }

    private static InvalidOperationException Damaged(string path) =>
        new($"The boot trial record ({path}) is damaged and can't be read. Check the boot entries with 'bcdedit /enum', then remove {path}.");

    /// <summary>The identifier of the entry Windows is running from ({current}), as a GUID.</summary>
    public static string CurrentEntry() => Entry("{current}").Id;

    /// <summary>
    /// Settings read from the BCD hive by element, not from bcdedit's listing: bcdedit shows names in Windows' display
    /// language (German shows "Bezeichnung" for description), the hive's element ids are the same everywhere.
    /// </summary>
    private static readonly Dictionary<string, (string Element, Func<object, string> Read)> Elements = new(StringComparer.OrdinalIgnoreCase)
    {
        ["description"] = ("12000004", v => v.ToString() ?? ""),
        ["hypervisorlaunchtype"] = ("250000f0", v => Integer(v) switch { 0 => "Off", 1 => "Auto", var n => n.ToString(CultureInfo.InvariantCulture) }),
        ["testsigning"] = ("16000049", v => Integer(v) != 0 ? "Yes" : "No"),
    };

    /// <summary>An entry's setting as bcdedit /set takes it (Off, Auto, Yes, No, text), or null when it isn't set.</summary>
    internal static Func<string, string, string?> ReadSetting { get; set; } = (entry, name) =>
    {
        if (!Elements.TryGetValue(name, out var element))
            return Entry(entry).Settings.GetValueOrDefault(name); // a setting not mapped here: bcdedit's listing
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"BCD00000000\Objects\{entry}\Elements\{element.Element}");
        return key?.GetValue("Element") is { } value ? element.Read(value) : null;
    };

    /// <summary>A BCD integer or boolean: little-endian bytes in the hive.</summary>
    internal static long Integer(object value) => value switch
    {
        byte[] bytes => bytes.Length == 0 ? 0 : (long)BitConverter.ToUInt64([.. bytes, .. new byte[Math.Max(0, 8 - bytes.Length)]], 0),
        _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The entry whose settings an action captures and checks: the one Windows runs from, except after a kept trial,
    /// while Windows still runs from the copy until the next start. The change went onto the original, so that's the
    /// one to read; reading the copy made undo's own check fail and set a safety stop.
    /// </summary>
    internal static string SettingsEntry(string journalDirectory) =>
        Pending(journalDirectory) is { Kept: true } kept ? kept.Original : RunningOrDefault().Id;

    /// <summary>
    /// The entry Windows runs from, or the default when that's gone: {current} names nothing if its entry was deleted
    /// after this start (by an older JumpBag, or by hand), until the next restart.
    /// </summary>
    internal static (string Id, Dictionary<string, string> Settings) RunningOrDefault()
    {
        try
        {
            return Entry("{current}");
        }
        catch (InvalidOperationException)
        {
            return Entry("{default}");
        }
    }

    /// <summary>One entry's settings by name, read with /v so identifiers are GUIDs.</summary>
    internal static (string Id, Dictionary<string, string> Settings) Entry(string id)
    {
        var listing = Bcdedit("/enum", id, "/v");
        var parsed = Checkpoints.BootArea.Parse(listing);
        if (parsed.Count == 0)
            throw new InvalidOperationException($"bcdedit didn't list {id}.");
        var (entryId, settings) = parsed.First();
        return (entryId, settings);
    }

    /// <summary>Arms a trial: copies the current entry, changes the copy, boots it once and suspends BitLocker for that restart.</summary>
    public static BootTrialState Arm(string journalDirectory, IReadOnlyDictionary<string, string?> settings, string description)
    {
        if (Pending(journalDirectory) is { } waiting)
            throw new InvalidOperationException($"A boot change is already waiting for its trial restart ({waiting.Description}). Restart first, or undo it.");
        if (settings.Count == 0)
            throw new ArgumentException("Name at least one boot setting.");
        foreach (var name in settings.Keys)
        {
            if (!SettingName().IsMatch(name))
                throw new ArgumentException($"'{name}' isn't a boot setting name.");
        }

        var original = Entry("{current}").Id;
        var label = ReadSetting(original, "description") ?? "Windows";
        var copied = Bcdedit("/copy", "{current}", "/d", $"{label} (JumpBag trial: {description})");
        var trial = Guid().Match(copied) is { Success: true } match ? match.Value : throw new InvalidOperationException($"bcdedit /copy didn't name the copy: {copied.Trim()}");

        var state = new BootTrialState
        {
            Original = original,
            Trial = trial,
            Settings = new Dictionary<string, string?>(settings, StringComparer.OrdinalIgnoreCase),
            Previous = settings.Keys.ToDictionary(k => k, k => ReadSetting(original, k), StringComparer.OrdinalIgnoreCase),
            Armed = DateTimeOffset.Now,
            Description = description,
        };

        // The one-time boot goes last: once it's set, the next start boots the copy, and the record and the task that
        // settle it must be there already (the power can fail between any two steps).
        try
        {
            Apply(trial, state.Settings);
            state.BitLockerSuspended = Hooks.SuspendBitLocker();
            Directory.CreateDirectory(journalDirectory);
            AtomicFile.Write(StatePath(journalDirectory), JsonSerializer.Serialize(state, Json));
            Hooks.RegisterTask(journalDirectory);
            Bcdedit("/bootsequence", trial);
        }
        catch
        {
            // Half-armed: take the copy back out so the next restart is an ordinary one.
            TryBcdedit("/deletevalue", "{bootmgr}", "bootsequence");
            TryBcdedit("/delete", trial);
            if (state.BitLockerSuspended)
                Hooks.ResumeBitLocker();
            try
            {
                Hooks.RemoveTask();
            }
            catch (Exception)
            {
                // Not registered, or it can't be deleted now: the task finds no record when it runs, and deletes itself.
            }

            DeleteState(journalDirectory);
            throw;
        }

        return state;
    }

    /// <summary>What <c>jumpbag boot status</c> says about a trial. <paramref name="running"/> is the entry Windows started from.</summary>
    public static string Describe(BootTrialState trial, string running) =>
        // A kept trial may have been undone since, so this doesn't say the change is still in place.
        trial.Kept
            ? $"No boot change is waiting for a restart. The copy of the boot entry that tried {trial.Description} ({trial.Trial}) is out of the boot menu, and the next start deletes it."
            : running.Equals(trial.Trial, StringComparison.OrdinalIgnoreCase)
            ? $"Windows started from the trial entry for {trial.Description}: within about 2 minutes of the start it's settled and kept ('jumpbag boot settle' does it now)."
            : string.Create(CultureInfo.InvariantCulture, $"{trial.Description} is waiting for its trial restart (armed {trial.Armed.LocalDateTime:yyyy-MM-dd HH:mm}{(trial.BitLockerSuspended ? ", BitLocker suspended for it" : "")}). Restart to try it; two minutes after Windows starts it's kept, and if Windows doesn't start, the next restart is the old entry, unchanged.");

    /// <summary>
    /// After the trial restart: keeps the change if Windows came up from the copy, drops it otherwise, and says so in the
    /// journal entry of the change that armed the trial. Null when nothing was pending (then the task goes too). Holds
    /// the journal lock, so it never settles while a change runs; when the lock can't be had it throws and leaves the
    /// trial for the next run.
    /// </summary>
    /// <param name="lockWait">How long to wait for the lock. 5 minutes by default: at boot, the dead-man's switch's own
    /// settle can hold it while its check runs.</param>
    public static string? Settle(string journalDirectory, TimeSpan? lockWait = null)
    {
        if (!Directory.Exists(journalDirectory))
        {
            Hooks.RemoveTask();
            return null;
        }

        var journal = new Journal(journalDirectory);
        using var lockHandle = journal.AcquireLock(lockWait ?? TimeSpan.FromMinutes(5));
        if (Pending(journalDirectory) is not { } state)
        {
            Hooks.RemoveTask(); // nothing left to settle: a task left from an earlier trial
            return null;
        }

        // A copy left from a kept trial, which couldn't be deleted while Windows ran from it.
        if (state.Kept)
        {
            TryBcdedit("/delete", state.Trial, "/f");
            var left = Finish(journalDirectory);
            RecordTaskLeft(journal, ArmedBy(journal, state), left);
            return $"The trial entry left from {state.Description} was removed.{left}";
        }

        var current = CurrentEntry();
        // A kept settle that stopped part-way (a crash after it changed the original entry) already did the change:
        // finish keeping it. Every step of keeping is safe to repeat. The original counts only when the trial changes
        // something there: when it already had the trial's values before, they're no sign of a kept settle.
        var originalHasIt = state.Settings.Any(s => !string.Equals(state.Previous.GetValueOrDefault(s.Key), s.Value, StringComparison.OrdinalIgnoreCase))
            && state.Settings.All(s => string.Equals(ReadSetting(state.Original, s.Key), s.Value, StringComparison.OrdinalIgnoreCase));
        if (!current.Equals(state.Trial, StringComparison.OrdinalIgnoreCase) && !originalHasIt)
        {
            var dropped = $"Windows didn't start from the trial entry ({state.Description}), so the change was dropped: the original entry is as it was.";
            TryBcdedit("/delete", state.Trial, "/f");
            var entry = ArmedBy(journal, state);
            if (entry is not null)
            {
                entry.Record("boot-trial", "settle", false, dropped);
                entry.Outcome = Outcomes.RolledBack;
                entry.Error = dropped;
                journal.Save(entry);
            }

            var stays = Finish(journalDirectory);
            RecordTaskLeft(journal, entry, stays);
            return dropped + stays;
        }

        // Windows is running from the copy: the change worked. The original (still the default) gets it, and the copy
        // leaves the boot menu at once. It's deleted at the next start, not now: deleting the entry Windows runs from
        // leaves {current} naming nothing until the next restart, and every read of the boot entry fails meanwhile
        // (found on a real PC: the undo that followed couldn't check itself).
        Apply(state.Original, state.Settings);
        TryBcdedit("/displayorder", state.Trial, "/remove");
        var kept = $"Windows started with the change ({state.Description}), so it's kept: the original boot entry has it now. The trial entry is out of the boot menu, and is deleted at the next start.";
        if (ArmedBy(journal, state) is { } change)
        {
            // What the change left was read while the trial waited, so the kept settings differ from it: without this,
            // undo would say something else changed them.
            change.After = null;
            change.Record("boot-trial", "settle", true, kept);
            journal.Save(change);
        }

        state.Kept = true;
        AtomicFile.Write(StatePath(journalDirectory), JsonSerializer.Serialize(state, Json));
        return kept;
    }

    /// <summary>Settle's own output goes nowhere when the task runs it, so the journal says that the task is still there.</summary>
    private static void RecordTaskLeft(Journal journal, JournalEntry? entry, string? sentence)
    {
        if (entry is null || sentence is null)
            return;
        entry.Record("boot-trial", "task", true, sentence.Trim());
        journal.Save(entry);
    }

    /// <summary>
    /// The committed change that was running when the trial was armed: the lock lets one change run at a time, so it's
    /// the one. Null when there's none.
    /// </summary>
    private static JournalEntry? ArmedBy(Journal journal, BootTrialState state)
    {
        var now = DateTimeOffset.Now;
        return journal.List(int.MaxValue).FirstOrDefault(e =>
            e.Started <= state.Armed && (e.Finished ?? now) >= state.Armed
            && e.Outcome == Outcomes.Committed && e.UndoOf is null && e.UndoneBy is null
            && e.ActionId != Session.ExecRunner.ActionId && e.ActionId != Checkpoints.TimeMachine.RollbackActionId);
    }

    /// <summary>
    /// Undo. Before the trial restart, cancels it: the copy is deleted, the one-time boot cleared, BitLocker resumed.
    /// After it was kept, puts the original entry's previous values back.
    /// </summary>
    /// <remarks>
    /// A trial waiting for its restart is this change's only if it tries the settings this change saved: another
    /// change's trial stays (a second boot action is refused before it can arm, and its rollback mustn't cancel the
    /// first one's trial).
    /// </remarks>
    public static string Undo(string journalDirectory, string original, IReadOnlyDictionary<string, string?> previous)
    {
        var pending = Pending(journalDirectory);
        if (pending is { Kept: false } other && !other.Settings.Keys.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(previous.Keys.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            return "Nothing to undo here: the boot trial waiting for its restart belongs to another change, and stays.";

        // A kept trial waiting only for its copy to be deleted has already changed the original: that's undone below.
        if (pending is { Kept: false } state && state.Original.Equals(original, StringComparison.OrdinalIgnoreCase))
        {
            TryBcdedit("/deletevalue", "{bootmgr}", "bootsequence");
            TryBcdedit("/delete", state.Trial);
            if (state.BitLockerSuspended)
                Hooks.ResumeBitLocker();
            DeleteState(journalDirectory);
            return "The trial was cancelled before its restart: nothing changed." + Hooks.RemoveTask();
        }

        // BitLocker notices a changed boot entry at the next start and can ask for the recovery key, so it's suspended
        // for that start as it was for the trial. Not when the entry is already as it was.
        var suspended = previous.Any(p => !string.Equals(ReadSetting(original, p.Key), p.Value, StringComparison.OrdinalIgnoreCase)) && Hooks.SuspendBitLocker();
        try
        {
            Apply(original, previous);
        }
        catch when (suspended)
        {
            Hooks.ResumeBitLocker();
            throw;
        }

        return $"The boot entry's previous settings are back{(suspended ? ", and BitLocker is suspended for the next restart" : "")}.";
    }

    private static void DeleteState(string journalDirectory)
    {
        if (File.Exists(StatePath(journalDirectory)))
            File.Delete(StatePath(journalDirectory));
    }

    /// <summary>Removes the record and the task. Returns a sentence when the task couldn't be deleted.</summary>
    private static string? Finish(string journalDirectory)
    {
        DeleteState(journalDirectory);
        return Hooks.RemoveTask();
    }

    /// <summary>Sets the settings. Every name is checked first, here too: the record Settle reads them from is a file.</summary>
    private static void Apply(string entry, IReadOnlyDictionary<string, string?> settings)
    {
        foreach (var name in settings.Keys)
        {
            if (!SettingName().IsMatch(name))
                throw new ArgumentException($"'{name}' isn't a boot setting name.");
        }

        foreach (var (name, value) in settings)
        {
            if (value is null)
                TryBcdedit("/deletevalue", entry, name);
            else
                Bcdedit("/set", entry, name, value);
        }
    }

    // ---- BitLocker ------------------------------------------------------------------------------------------

    /// <summary>Suspends BitLocker on the system drive for one restart, if it's protecting it. Returns whether it did.</summary>
    internal static bool SuspendBitLockerOnce()
    {
        var drive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        if (!BitLockerProtects(drive))
            return false;
        var result = ProcessRunner.RunSystem("manage-bde.exe", ["-protectors", "-disable", drive, "-RebootCount", "1"], TimeSpan.FromSeconds(60));
        if (result is not { ExitCode: 0 })
            throw new InvalidOperationException($"BitLocker couldn't be suspended for the next restart, so nothing was changed: {(result?.Output + result?.Error)?.Trim()}");
        return true;
    }

    private static void ResumeBitLocker()
    {
        var drive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        ProcessRunner.RunSystem("manage-bde.exe", ["-protectors", "-enable", drive], TimeSpan.FromSeconds(60));
    }

    /// <summary>Whether BitLocker protection is on for the drive (Win32_EncryptableVolume, which needs administrator rights).</summary>
    internal static bool BitLockerProtects(string drive)
    {
        var notes = new List<string>();
        var rows = Core.Insight.Wmi.Query(@"root\cimv2\Security\MicrosoftVolumeEncryption", $"SELECT ProtectionStatus FROM Win32_EncryptableVolume WHERE DriveLetter = '{drive}'", notes, "BitLocker");
        return rows.Count > 0 && Convert.ToInt32(rows[0]["ProtectionStatus"], CultureInfo.InvariantCulture) == 1;
    }

    // ---- the settle task ------------------------------------------------------------------------------------

    /// <summary>The settle task. It has no end date: whenever the restart comes, the trial must be settled.</summary>
    internal static string TaskXml(string exe, string journal, string? dll) => ScheduledTasks.BuildSystemTaskXml(
        "JumpBag boot trial: after the restart, keeps a boot change if Windows started with it, and drops it otherwise.",
        """
            <BootTrigger>
              <Delay>PT2M</Delay>
              <Enabled>true</Enabled>
            </BootTrigger>
        """,
        exe,
        $"{(dll is null ? "" : $"\"{SecurityElement.Escape(dll)}\" ")}boot settle --journal {ScheduledTasks.Quoted(journal)}");

    private static void RegisterSettleTask(string journal)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("This program's path isn't known.");
        var (ok, error) = ScheduledTasks.Register(TaskName, TaskXml(exe, journal, ProcessRunner.HostedDll(exe)), ScheduledTasks.ServiceAccount);
        if (!ok)
            throw new InvalidOperationException($"The task that settles the trial after the restart couldn't be registered, so nothing was changed: {error}");
    }

    private static string? RemoveSettleTask() => ScheduledTasks.Delete(TaskName) is (false, var error)
        ? $" The task {TaskName} couldn't be deleted ({error.TrimEnd('.')}): if it's still there, it runs again at the next start and tries once more."
        : null;

    // ---- bcdedit --------------------------------------------------------------------------------------------

    private static string Bcdedit(params string[] arguments)
    {
        var result = Hooks.Bcdedit(arguments);
        if (result is not { ExitCode: 0 })
            throw new InvalidOperationException($"bcdedit {string.Join(' ', arguments)} failed: {(result?.Output + result?.Error)?.Trim()}");
        return result.Output;
    }

    private static bool TryBcdedit(params string[] arguments) =>
        Hooks.Bcdedit(arguments) is { ExitCode: 0 };

    [GeneratedRegex(@"\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}")]
    private static partial Regex Guid();

    /// <summary>A bcdedit setting name: letters and digits only, so nothing else can ride along on the command line.</summary>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]{1,40}$")]
    private static partial Regex SettingName();
}

/// <summary>Start-BootTrial -Settings @{ hypervisorlaunchtype = 'Off' } -Description '...': for pack scripts.</summary>
[Cmdlet(VerbsLifecycle.Start, "BootTrial")]
public sealed class StartBootTrialCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public Hashtable Settings { get; set; } = [];

    [Parameter(Mandatory = true)]
    public string Description { get; set; } = "";

    protected override void ProcessRecord()
    {
        var settings = Settings.Cast<DictionaryEntry>().ToDictionary(e => e.Key.ToString()!, e => e.Value?.ToString(), StringComparer.OrdinalIgnoreCase);
        var state = BootTrial.Arm(Journal.DefaultDirectory, settings, Description);
        WriteObject(new Hashtable
        {
            ["original"] = state.Original,
            ["trial"] = state.Trial,
            ["previous"] = new Hashtable(state.Previous),
            ["bitLockerSuspended"] = state.BitLockerSuspended,
        });
    }
}

/// <summary>Get-BootSetting -Names a, b: the current entry's values (null when not set), and its identifier. No names: just whether a trial is waiting.</summary>
[Cmdlet(VerbsCommon.Get, "BootSetting")]
public sealed class GetBootSettingCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    [AllowEmptyCollection]
    public string[] Names { get; set; } = [];

    protected override void ProcessRecord()
    {
        var journal = Journal.DefaultDirectory;
        var id = BootTrial.SettingsEntry(journal);
        var values = new Hashtable();
        foreach (var name in Names)
            values[name] = BootTrial.ReadSetting(id, name);
        var pending = BootTrial.Pending(journal);
        WriteObject(new Hashtable
        {
            ["entry"] = id,
            ["values"] = values,
            // A kept trial waits only for its copy to be deleted: no trial is waiting for a restart.
            ["trialPending"] = pending is { Kept: false },
            // Its copy is deleted at the next start: until then, a new trial would copy that copy.
            ["trialCopyLeft"] = pending is { Kept: true },
            ["trialSettings"] = pending is { Kept: false } ? new Hashtable(pending.Settings) : null,
        });
    }
}

/// <summary>Undo-BootChange -Original {guid} -Previous @{...}: cancels a trial not yet restarted, or puts the previous values back.</summary>
[Cmdlet(VerbsCommon.Undo, "BootChange")]
public sealed class UndoBootChangeCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Original { get; set; } = "";

    [Parameter(Mandatory = true)]
    public Hashtable Previous { get; set; } = [];

    protected override void ProcessRecord() =>
        WriteObject(BootTrial.Undo(Journal.DefaultDirectory, Original, Previous.Cast<DictionaryEntry>().ToDictionary(e => e.Key.ToString()!, e => e.Value?.ToString(), StringComparer.OrdinalIgnoreCase)));
}
