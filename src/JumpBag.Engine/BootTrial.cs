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
        public static Action RemoveTask { get; set; } = RemoveSettleTask;
    }

    private const string StateFile = "BOOT-TRIAL.json";
    public const string TaskName = @"\JumpBag\boot-trial";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public static string StatePath(string journalDirectory) => Path.Combine(journalDirectory, StateFile);

    public static BootTrialState? Pending(string journalDirectory)
    {
        var path = StatePath(journalDirectory);
        return File.Exists(path) ? JsonSerializer.Deserialize<BootTrialState>(File.ReadAllText(path), Json) : null;
    }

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

    public const string BootManager = "{9dea862c-5cdd-4e70-acc1-f32b344d4795}";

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

        try
        {
            Apply(trial, state.Settings);
            Bcdedit("/bootsequence", trial);
            state.BitLockerSuspended = Hooks.SuspendBitLocker();
            Directory.CreateDirectory(journalDirectory);
            File.WriteAllText(StatePath(journalDirectory), JsonSerializer.Serialize(state, Json));
            Hooks.RegisterTask(journalDirectory);
        }
        catch
        {
            // Half-armed: take the copy back out so the next restart is an ordinary one.
            TryBcdedit("/deletevalue", "{bootmgr}", "bootsequence");
            TryBcdedit("/delete", trial);
            if (state.BitLockerSuspended)
                Hooks.ResumeBitLocker();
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

    /// <summary>After the trial restart: keeps the change if Windows came up from the copy, drops it otherwise. Null when nothing was pending.</summary>
    public static string? Settle(string journalDirectory)
    {
        if (Pending(journalDirectory) is not { } state)
            return null;

        // A copy left from a kept trial, which couldn't be deleted while Windows ran from it.
        if (state.Kept)
        {
            TryBcdedit("/delete", state.Trial, "/f");
            Finish(journalDirectory);
            return $"The trial entry left from {state.Description} was removed.";
        }

        var current = CurrentEntry();
        if (!current.Equals(state.Trial, StringComparison.OrdinalIgnoreCase))
        {
            TryBcdedit("/delete", state.Trial, "/f");
            Finish(journalDirectory);
            return $"Windows didn't start from the trial entry ({state.Description}), so the change was dropped: the original entry is as it was.";
        }

        // Windows is running from the copy: the change worked. The original (still the default) gets it, and the copy
        // leaves the boot menu at once. It's deleted at the next start, not now: deleting the entry Windows runs from
        // leaves {current} naming nothing until the next restart, and every read of the boot entry fails meanwhile
        // (found on a real PC: the undo that followed couldn't check itself).
        Apply(state.Original, state.Settings);
        TryBcdedit("/displayorder", state.Trial, "/remove");
        state.Kept = true;
        File.WriteAllText(StatePath(journalDirectory), JsonSerializer.Serialize(state, Json));
        return $"Windows started with the change ({state.Description}), so it's kept: the original boot entry has it now. The trial entry is out of the boot menu, and is deleted at the next start.";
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
            Hooks.RemoveTask();
            return "The trial was cancelled before its restart: nothing changed.";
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

    private static void Finish(string journalDirectory)
    {
        DeleteState(journalDirectory);
        Hooks.RemoveTask();
    }

    private static void Apply(string entry, IReadOnlyDictionary<string, string?> settings)
    {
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

    internal static string TaskXml(string exe, string journal, string? dll) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>JumpBag boot trial: after the restart, keeps a boot change if Windows started with it, and drops it otherwise.</Description>
          </RegistrationInfo>
          <Triggers>
            <BootTrigger>
              <Delay>PT2M</Delay>
              <Enabled>true</Enabled>
            </BootTrigger>
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>S-1-5-18</UserId>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <StartWhenAvailable>true</StartWhenAvailable>
            <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>
            <Enabled>true</Enabled>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(exe)}</Command>
              <Arguments>{(dll is null ? "" : $"\"{SecurityElement.Escape(dll)}\" ")}boot settle --journal "{SecurityElement.Escape(journal)}"</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    private static void RegisterSettleTask(string journal)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("This program's path isn't known.");
        var dll = ProcessRunner.HostedDll(exe);
        var xml = Path.Combine(Path.GetTempPath(), $"jumpbag-boot-trial-{System.Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xml, TaskXml(exe, journal, dll), System.Text.Encoding.Unicode);
            var result = ProcessRunner.RunSystem("schtasks.exe", ["/Create", "/TN", TaskName, "/XML", xml, "/F"], TimeSpan.FromSeconds(30));
            if (result is not { ExitCode: 0 })
                throw new InvalidOperationException($"The task that settles the trial after the restart couldn't be registered, so nothing was changed: {(result?.Output + result?.Error)?.Trim()}");
        }
        finally
        {
            File.Delete(xml);
        }
    }

    private static void RemoveSettleTask() =>
        ProcessRunner.RunSystem("schtasks.exe", ["/Delete", "/TN", TaskName, "/F"], TimeSpan.FromSeconds(30));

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
