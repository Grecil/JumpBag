using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JumpBag.Core;
using JumpBag.Core.Insight;
using JumpBag.Core.Safety;
using JumpBag.Core.Virtualization;
using Microsoft.Win32;

namespace JumpBag.Engine.Checkpoints;

/// <summary>Reads and writes one small JSON file in a checkpoint's folder.</summary>
internal static class AreaFile
{
    public static void Write<T>(string folder, string name, T value) =>
        File.WriteAllText(Path.Combine(folder, name), JsonSerializer.Serialize(value, CheckpointStore.Json));

    public static T? Read<T>(string folder, string name) =>
        File.Exists(Path.Combine(folder, name)) ? JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(folder, name)), CheckpointStore.Json) : default;

    public static string Failure(ProcessResult? result) =>
        result is null ? "it couldn't be started" : (result.Error + " " + result.Output).Trim() is { Length: > 0 } text ? text : $"exit code {result.ExitCode}";

    /// <summary>
    /// Runs a Windows PowerShell command line (for modules PowerShell 7 lacks: Defender, Appx). An error is its message
    /// only: left to itself, Windows PowerShell writes errors and progress as XML when nobody sits at its console.
    /// </summary>
    public static ProcessResult? PowerShell(string script) =>
        ProcessRunner.Run(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(
                $"{ProcessRunner.PowerShellUtf8}$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; try {{ {script} }} catch {{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }}"))],
            TimeSpan.FromMinutes(5));

    /// <summary>A PowerShell string. PowerShell ends one at a curly quote too, so a path such as C:\It’s has to double those as well.</summary>
    public static string Quote(string text) => "'" + Regex.Replace(text, "['\u2018-\u201B]", "$0$0") + "'";
}

/// <summary>
/// The boot configuration (BCD): an export to put back, and bcdedit's listing to compare. Needs administrator rights.
/// Putting it back is a boot hazard. The entries that the PC's firmware keeps (its boot order, USB sticks, the network,
/// other systems) are left out: they change by themselves, and Windows gives them new ids.
/// </summary>
internal sealed class BootArea : ICheckpointArea
{
    public string Name => "boot";

    private const string Backup = "bcd.backup";
    private const string Listing = "bcd.txt";

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        if (!info.Elevated)
        {
            notes.Add("boot: reading the boot configuration needs administrator rights, so it isn't saved.");
            return;
        }

        var export = Bcdedit(["/export", Path.Combine(folder, Backup)]);
        var listing = Bcdedit(["/enum", "all", "/v"]);
        if (export is not { Succeeded: true } || listing is not { Succeeded: true })
        {
            notes.Add($"boot: the boot configuration couldn't be saved ({AreaFile.Failure(export is { Succeeded: true } ? listing : export)}).");
            File.Delete(Path.Combine(folder, Backup));
            return;
        }

        File.WriteAllText(Path.Combine(folder, Listing), listing.Output);
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        var path = Path.Combine(folder, Listing);
        if (!File.Exists(path))
            return [];
        var now = Bcdedit(["/enum", "all", "/v"]);
        if (now is not { Succeeded: true })
        {
            notes.Add($"boot: the boot configuration couldn't be read now ({AreaFile.Failure(now)}).");
            return [];
        }

        return Compare(Parse(File.ReadAllText(path)), Parse(now.Output));
    }

    internal static List<Change> Compare(Dictionary<string, Dictionary<string, string>> old, Dictionary<string, Dictionary<string, string>> now)
    {
        var hazard = Hazards.Script("bcdedit /import").FirstOrDefault();
        var changes = new List<Change>();
        Change Make(string id, string what, string item, string? before, string? after) =>
            new() { Area = "boot", Item = item, What = what, Before = before, After = after, NeedsAdmin = true, Hazard = hazard, Key = new BootEntry(id, Saved: old.ContainsKey(id)) };

        foreach (var (id, settings) in old)
        {
            var name = settings.GetValueOrDefault("description") is { } description ? $"{id} ({description})" : id;
            if (!now.TryGetValue(id, out var current))
            {
                changes.Add(Make(id, "removed", $"boot entry {name}", null, null));
                continue;
            }

            foreach (var (setting, value) in settings)
            {
                if (!current.TryGetValue(setting, out var newValue))
                    changes.Add(Make(id, "removed", $"boot entry {name}: {setting}", value, null));
                else if (newValue != value)
                    changes.Add(Make(id, "changed", $"boot entry {name}: {setting}", value, newValue));
            }

            foreach (var (setting, value) in current.Where(s => !settings.ContainsKey(s.Key)))
                changes.Add(Make(id, "added", $"boot entry {name}: {setting}", null, value));
        }

        foreach (var (id, settings) in now.Where(e => !old.ContainsKey(e.Key)))
            changes.Add(Make(id, "added", $"boot entry {id}{(settings.GetValueOrDefault("description") is { } d ? $" ({d})" : "")}", null, null));
        return changes;
    }

    /// <summary>
    /// bcdedit /enum all /v: blocks of "name   value" lines under a title and a line of dashes; a value that runs on
    /// is indented. The first setting of each block is its identifier. Names are in Windows' display language.
    /// </summary>
    /// <remarks>A firmware entry has its type in its title in every language: "Firmware Application (101fffff)".</remarks>
    internal static Dictionary<string, Dictionary<string, string>> Parse(string listing)
    {
        var entries = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        string? last = null;
        string? title = null;
        var afterDashes = false;
        foreach (var raw in listing.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Length > 0 && raw.Trim().All(c => c == '-'))
            {
                current = null;
                last = null;
                afterDashes = true;
                continue;
            }

            if (raw.Trim().Length == 0)
            {
                current = null;
                continue;
            }

            // A block's title ("Windows Boot Loader") comes before its dashes: only the line after them starts an entry.
            if (current is null && !afterDashes)
            {
                title = raw;
                continue;
            }

            afterDashes = false;

            if (char.IsWhiteSpace(raw[0]))
            {
                if (current is not null && last is not null)
                    current[last] += ", " + raw.Trim();
                continue;
            }

            var cut = raw.IndexOf(' ', StringComparison.Ordinal);
            if (cut < 0)
                continue;
            var name = raw[..cut];
            var value = raw[cut..].Trim();
            if (current is null)
            {
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!value.Equals(FirmwareBootManager, StringComparison.OrdinalIgnoreCase) && title?.Contains(FirmwareApplication, StringComparison.OrdinalIgnoreCase) != true)
                    entries[value] = current;
                last = null;
                title = null;
                continue;
            }

            current[name] = value;
            last = name;
        }

        return entries;
    }

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        // Not bcdedit /import: on a PC with UEFI it adds every firmware entry of the backup a second time, and with
        // /clean it first deletes the ones the firmware has now, such as another system's.
        var backup = Path.Combine(folder, Backup);
        Restore(changes, log, id => CopyFrom(backup, id), id => Bcdedit(["/delete", id, "/f"]) is var deleted && deleted is { Succeeded: true }
            ? null
            : $"bcdedit /delete failed: {AreaFile.Failure(deleted)}");
    }

    /// <summary>
    /// The saved entries first, and the added ones deleted only when all of those are back: until then the boot
    /// manager's list can name an added entry.
    /// </summary>
    /// <param name="copy">Puts one entry back from the checkpoint. Null, or why it couldn't.</param>
    /// <param name="delete">Deletes one entry. Null, or why it couldn't.</param>
    internal static void Restore(IReadOnlyList<Change> changes, RestoreLog log, Func<string, string?> copy, Func<string, string?> delete)
    {
        var allBack = true;
        foreach (var entry in changes.GroupBy(c => (BootEntry)c.Key!).OrderByDescending(e => e.Key.Saved))
        {
            var failure = entry.Key.Saved ? copy(entry.Key.Id)
                : allBack ? delete(entry.Key.Id)
                : "left there, because an entry that can refer to it couldn't be put back";
            allBack &= failure is null || !entry.Key.Saved;
            foreach (var change in entry)
                log.Record(change, failure is null, failure ?? (entry.Key.Saved ? "boot entry put back" : "boot entry removed"));
        }
    }

    /// <summary>Which entry a change belongs to, and whether the checkpoint has it.</summary>
    private sealed record BootEntry(string Id, bool Saved);

    private const string FirmwareBootManager = "{a5a30fa2-3d06-4e9f-b5f4-a01df9d1fcba}";
    private const string FirmwareApplication = "(101fffff)";

    /// <summary>Replaces one entry of the boot configuration with the one in a backup. Null, or why it couldn't.</summary>
    private static string? CopyFrom(string backup, string id)
    {
        const uint deleteExisting = 2;
        try
        {
            var scope = new ManagementScope(Wmi.Wmi32, new ConnectionOptions { EnablePrivileges = true, Impersonation = ImpersonationLevel.Impersonate });
            using var store = new ManagementObject(scope, new ManagementPath("BcdStore.FilePath=\"\""), null);
            using var arguments = store.GetMethodParameters("CopyObject");
            arguments["SourceStoreFile"] = backup;
            arguments["SourceId"] = id;
            arguments["Flags"] = deleteExisting;
            using var result = store.InvokeMethod("CopyObject", arguments, null);
            return result?["ReturnValue"] is true ? null : "Windows didn't copy the entry from the backup";
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return $"Windows couldn't copy the entry from the backup: {ex.Message.Trim()}";
        }
    }

    private static ProcessResult? Bcdedit(string[] arguments) =>
        ProcessRunner.Run(RegistryArea.System32("bcdedit.exe"), arguments, TimeSpan.FromSeconds(60));
}

/// <summary>Optional Windows features, on or off, through the DISM API. Needs administrator rights; changes apply after a restart.</summary>
internal sealed class FeaturesArea : ICheckpointArea
{
    public string Name => "features";

    private const string FileName = "features.json";

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        if (!info.Elevated)
        {
            notes.Add("features: reading optional features needs administrator rights, so they aren't saved.");
            return;
        }

        try
        {
            AreaFile.Write(folder, FileName, WindowsFeatures.All());
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            notes.Add($"features: {ex.Message}");
        }
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        if (AreaFile.Read<Dictionary<string, int>>(folder, FileName) is not { } old)
            return [];
        Dictionary<string, int> now;
        try
        {
            now = WindowsFeatures.All();
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            notes.Add($"features: {ex.Message}");
            return [];
        }

        return old.Where(f => now.TryGetValue(f.Key, out var state) && WindowsFeatures.IsOn(state) != WindowsFeatures.IsOn(f.Value))
            .OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Select(f => new Change
            {
                Area = "features",
                Item = f.Key,
                What = "changed",
                Before = WindowsFeatures.StateName(f.Value),
                After = WindowsFeatures.StateName(now[f.Key]),
                NeedsAdmin = true,
                Key = WindowsFeatures.IsOn(f.Value),
            })
            .ToList();
    }

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        foreach (var change in changes)
        {
            var on = (bool)change.Key!;
            var result = ProcessRunner.Run(RegistryArea.System32("dism.exe"),
                ["/online", on ? "/enable-feature" : "/disable-feature", $"/featurename:{change.Item}", .. on ? new[] { "/all" } : [], "/norestart", "/quiet"],
                TimeSpan.FromMinutes(20));
            var ok = result is { TimedOut: false, ExitCode: 0 or 3010 };
            log.Record(change, ok, ok ? $"turned {(on ? "on" : "off")}; applies after a restart" : $"dism failed: {AreaFile.Failure(result)}");
        }
    }
}

internal sealed record SavedApp(string Name, string? Version, string Kind, string? Folder);

/// <summary>
/// Installed programs and the Store apps registered for you. Rollback can register a Store app again while its
/// files are still on disk; it can't reinstall anything else, and doesn't uninstall what was installed since.
/// </summary>
internal sealed class AppsArea : ICheckpointArea
{
    public string Name => "apps";

    private const string FileName = "apps.json";
    private const string Repository = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    /// <summary>Store apps installed for all users (provisioned), by full package name. Readable without administrator rights.</summary>
    private const string ProvisionedFile = "provisioned.json";
    private const string Provisioned = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications";

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        AreaFile.Write(folder, FileName, Read());
        if (ReadProvisioned() is { } provisioned)
            AreaFile.Write(folder, ProvisionedFile, provisioned);
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        if (AreaFile.Read<List<SavedApp>>(folder, FileName) is not { } old)
            return [];
        return Compare(old, Read(), AreaFile.Read<List<string>>(folder, ProvisionedFile), ReadProvisioned(), notes);
    }

    /// <summary>
    /// Store apps installed for all users are registered for each account by Windows itself, in a new account's
    /// first minutes and after Store updates: one registered since whose package was already installed for all
    /// users isn't listed. A package removed for all users that the user never had is. A checkpoint saved before
    /// JumpBag read the provisioned packages has none, and is compared as before.
    /// </summary>
    internal static List<Change> Compare(List<SavedApp> old, List<SavedApp> now, IReadOnlyList<string>? provisionedThen, IReadOnlyList<string>? provisionedNow, List<string> notes)
    {
        static string Id(SavedApp app) => app.Kind + "|" + app.Name;
        static string PackageName(string fullName) => fullName.Split('_')[0];
        var before = old.Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var after = now.Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var provisioned = (provisionedThen ?? []).Select(PackageName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changes = new List<Change>();

        if (provisionedThen is not null && provisionedNow is not null)
        {
            var stillProvisioned = provisionedNow.Select(PackageName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var fullName in provisionedThen.Where(p => !stillProvisioned.Contains(PackageName(p))).Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = PackageName(fullName);
                var id = "store|" + name;
                if (before.Contains(id) && !after.Contains(id))
                    continue; // removed for the user too: listed below, once
                var parts = fullName.Split('_');
                changes.Add(new Change
                {
                    Area = "apps",
                    Item = $"Store app {name} (installed for all users)",
                    What = "removed",
                    Before = parts.Length > 1 ? parts[1] : null,
                    // Removed only for new accounts ("remove for new users"): this user still has it, files and all.
                    CantPutBack = after.Contains(id)
                        ? "removed for all users (new accounts won't get it); reinstall it for all users from the Microsoft Store or with winget if you want it back"
                        : "its files are gone; reinstall it from the Microsoft Store or with winget",
                    Key = new SavedApp(name, parts.Length > 1 ? parts[1] : null, "provisioned", null),
                });
            }
        }

        foreach (var app in old.Where(a => !after.Contains(Id(a))))
        {
            var store = app.Kind == "store";
            var manifest = app.Folder is null ? null : Path.Combine(app.Folder, "AppxManifest.xml");
            changes.Add(new Change
            {
                Area = "apps",
                Item = store ? $"Store app {app.Name}" : app.Name,
                What = "removed",
                Before = app.Version,
                CantPutBack = store
                    ? manifest is not null && File.Exists(manifest) ? null : "its files are gone; reinstall it from the Microsoft Store or with winget"
                    : "rollback can't reinstall programs; reinstall it with winget or its installer",
                Key = app,
            });
        }

        var setUp = 0;
        foreach (var app in now.Where(a => !before.Contains(Id(a))))
        {
            if (app.Kind == "store" && provisioned.Contains(app.Name))
            {
                setUp++;
                continue;
            }

            changes.Add(new Change
            {
                Area = "apps",
                Item = app.Kind == "store" ? $"Store app {app.Name}" : app.Name,
                What = "added",
                After = app.Version,
                CantPutBack = "rollback doesn't uninstall what was installed since; uninstall it if you don't want it",
                Key = app,
            });
        }

        if (setUp > 0)
            notes.Add($"apps: {setUp} Store app(s) already installed for all users were registered for this user since the checkpoint; they aren't listed, and rollback leaves them alone.");
        return changes;
    }

    /// <summary>The provisioned packages' full names, or null when they couldn't be read.</summary>
    private static List<string>? ReadProvisioned()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(Provisioned);
            return key?.GetSubKeyNames().Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        foreach (var change in changes)
        {
            var app = (SavedApp)change.Key!;
            var result = AreaFile.PowerShell($"Add-AppxPackage -Register -DisableDevelopmentMode -Path {AreaFile.Quote(Path.Combine(app.Folder!, "AppxManifest.xml"))}");
            log.Record(change, result is { Succeeded: true }, result is { Succeeded: true } ? "registered again" : $"Add-AppxPackage failed: {AreaFile.Failure(result)}");
        }
    }

    internal static List<SavedApp> Read()
    {
        var apps = AppsCollector.Uninstall().Where(e => !e.SystemComponent).Select(e => new SavedApp(e.Name, e.Version, "program", null)).ToList();

        using (var repository = Registry.CurrentUser.OpenSubKey(Repository))
        {
            foreach (var fullName in repository?.GetSubKeyNames() ?? [])
            {
                using var package = repository!.OpenSubKey(fullName);
                var parts = fullName.Split('_');
                apps.Add(new SavedApp(parts[0], parts.Length > 1 ? parts[1] : null, "store", package?.GetValue("PackageRootFolder") as string));
            }
        }

        return apps.DistinctBy(a => a.Kind + "|" + a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>One item of a list that Defender keeps: an exclusion, or a rule and its action as "id=action".</summary>
internal sealed record DefenderExclusion(string Kind, string Value);

/// <summary>A Defender setting with one value, as the checkpoint saved it. Null when it had none.</summary>
internal sealed record DefenderSetting(string Name, string? Value);

/// <summary>
/// Microsoft Defender's exclusions and settings, read and written through Defender itself: administrators can only read
/// its registry key. Reading the exclusions needs administrator rights.
/// </summary>
internal sealed class DefenderArea : ICheckpointArea
{
    public string Name => "defender";

    private const string FileName = "defender.json";
    private const string SettingsFile = "defender-settings.json";
    private static readonly string[] Kinds = ["ExclusionPath", "ExclusionExtension", "ExclusionProcess", "ExclusionIpAddress"];

    /// <summary>Two lists that belong together: the ids, and what to do for each.</summary>
    private static readonly Dictionary<string, string> Actions = new(StringComparer.Ordinal)
    {
        ["AttackSurfaceReductionRules_Ids"] = "AttackSurfaceReductionRules_Actions",
        ["ThreatIDDefaultAction_Ids"] = "ThreatIDDefaultAction_Actions",
    };

    /// <summary>Left out: Tamper Protection (the registry area shows it), lists that can only be replaced whole, and a switch of the command itself.</summary>
    private static readonly string[] LeftOut =
        ["DisableTamperProtection", "ProxyBypass", "AttackSurfaceReductionRules_RuleSpecificExclusions", "AttackSurfaceReductionRules_RuleSpecificExclusions_Id", "Force", .. Kinds, .. Actions.Values];

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        if (Read(notes) is { } exclusions)
            AreaFile.Write(folder, FileName, exclusions);
        if (ReadSettings(notes) is { } settings)
            AreaFile.Write(folder, SettingsFile, settings);
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        var changes = new List<Change>();
        if (AreaFile.Read<List<DefenderExclusion>>(folder, FileName) is { } old && Read(notes) is { } now)
            changes.AddRange(Compare(old, now));

        // Checkpoints from before 0.1.0 have no settings.
        if (AreaFile.Read<DefenderSettings>(folder, SettingsFile) is { } then && ReadSettings(notes) is { } current)
            changes.AddRange(Compare(then, current));
        return changes;
    }

    internal static List<Change> Compare(List<DefenderExclusion> old, List<DefenderExclusion> now)
    {
        var changes = new List<Change>();
        foreach (var gone in old.Except(now))
            changes.Add(Make("removed", gone));
        foreach (var added in now.Except(old))
            changes.Add(Make("added", added));
        return changes;
    }

    /// <summary>What differs, for the settings that both have: an update of Defender adds and drops some.</summary>
    internal static List<Change> Compare(DefenderSettings old, DefenderSettings now)
    {
        var changes = new List<Change>();
        foreach (var (name, value) in old.Values)
        {
            if (now.Values.TryGetValue(name, out var current) && current != value)
            {
                changes.Add(new Change
                {
                    Area = "defender",
                    Item = name,
                    What = "changed",
                    Before = value ?? "(not set)",
                    After = current ?? "(not set)",
                    NeedsAdmin = true,
                    Hazard = Lowers("changed", new DefenderSetting(name, value)),
                    Key = new DefenderSetting(name, value),
                });
            }
        }

        foreach (var (kind, items) in old.Lists)
        {
            if (now.Lists.TryGetValue(kind, out var current))
                changes.AddRange(Compare(items.ConvertAll(i => new DefenderExclusion(kind, i)), current.ConvertAll(i => new DefenderExclusion(kind, i))));
        }

        return changes;
    }

    /// <summary>
    /// The hazard of putting a change back: any setting can take a protection away, except where it's plain that this
    /// one doesn't (a protection turned on again, an exclusion dropped, a rule that blocks or a protected folder back).
    /// </summary>
    private static Hazard? Lowers(string what, object key)
    {
        var raises = key switch
        {
            DefenderSetting { Value: "False" } setting => setting.Name.StartsWith("Disable", StringComparison.Ordinal),
            DefenderExclusion { Kind: "AttackSurfaceReductionRules_Ids" } rule => what == "added" ? rule.Value.EndsWith("=0", StringComparison.Ordinal) : rule.Value.EndsWith("=1", StringComparison.Ordinal),
            DefenderExclusion { Kind: "ControlledFolderAccessProtectedFolders" } => what == "removed",
            DefenderExclusion { Kind: "ControlledFolderAccessAllowedApplications" or "AttackSurfaceReductionOnlyExclusions" } => what == "added",
            DefenderExclusion exclusion => what == "added" && Kinds.Contains(exclusion.Kind),
            _ => false,
        };
        return raises ? null : Hazards.Registry(@"HKLM\SOFTWARE\Microsoft\Windows Defender", null, null);
    }

    private static Change Make(string what, DefenderExclusion exclusion) => new()
    {
        Area = "defender",
        Item = $"{exclusion.Kind}: {exclusion.Value}",
        What = what,
        NeedsAdmin = true,
        Hazard = Lowers(what, exclusion),
        Key = exclusion,
    };

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        // What was added goes first: a rule whose action changed is one of each, and has to end with its old action.
        var done = new List<(Change Change, string Command)>();
        foreach (var change in changes.OrderBy(c => c.What != "added"))
        {
            var command = change.Key is DefenderSetting setting ? PutBack(setting) : PutBack((DefenderExclusion)change.Key!, change.What == "added");
            var result = AreaFile.PowerShell(command);
            if (result is { Succeeded: true })
                done.Add((change, command));
            else
                log.Record(change, false, $"{command} failed: {AreaFile.Failure(result)}");
        }

        // Defender can accept a change and then ignore it, without an error: Tamper Protection does that.
        var unread = new List<string>();
        var left = done.Count > 0 ? Diff(info, folder, unread) : [];
        foreach (var (change, command) in done)
        {
            var ignored = left.Any(l => l.Item == change.Item && l.What == change.What);
            log.Record(change, !ignored && unread.Count == 0, ignored
                ? $"Defender ignored it. Most often Tamper Protection or a policy keeps {change.Item}: turn Tamper Protection off in Windows Security, then roll back again"
                : unread.Count > 0 ? $"{command} ran, but Defender's settings couldn't be read back ({unread[0]})" : command);
        }
    }

    internal static string PutBack(DefenderSetting setting) => setting.Value switch
    {
        null => $"Remove-MpPreference -{setting.Name}",
        "0" when setting.Name.EndsWith("ThreatDefaultAction", StringComparison.Ordinal) => $"Remove-MpPreference -{setting.Name}", // 0 is "none set", and Set-MpPreference refuses it

        // Some versions of Defender read back the opposite of the number they were given.
        _ when setting.Name == "PerformanceModeStatus" =>
            $"Set-MpPreference -{setting.Name} {AreaFile.Quote(setting.Value)}; if ((Get-MpPreference).{setting.Name} -ne {AreaFile.Quote(setting.Value)}) {{ Set-MpPreference -{setting.Name} {(setting.Value == "0" ? "1" : "0")} }}",
        "True" or "False" => $"Set-MpPreference -{setting.Name} ${setting.Value.ToLowerInvariant()}",
        _ => $"Set-MpPreference -{setting.Name} {AreaFile.Quote(setting.Value)}",
    };

    internal static string PutBack(DefenderExclusion item, bool remove)
    {
        var verb = remove ? "Remove-MpPreference" : "Add-MpPreference";
        if (!Actions.TryGetValue(item.Kind, out var actions))
            return $"{verb} -{item.Kind} {AreaFile.Quote(item.Value)}";
        var parts = item.Value.Split('=');
        if (remove && item.Kind == "ThreatIDDefaultAction_Ids")
            return $"{verb} -{item.Kind} {AreaFile.Quote(parts[0])} -ErrorAction SilentlyContinue; exit 0"; // Defender removes it and still answers with error 0x57. Restore reads it back.
        return $"{verb} -{item.Kind} {AreaFile.Quote(parts[0])}{(remove ? "" : $" -{actions} {AreaFile.Quote(parts[1])}")}";
    }

    private static List<DefenderExclusion>? Read(List<string> notes)
    {
        var rows = Wmi.Query(Wmi.Defender, "SELECT * FROM MSFT_MpPreference", notes, "defender");
        if (rows.Count == 0)
            return null;
        var exclusions = new List<DefenderExclusion>();
        var known = rows[0].Properties.Cast<PropertyData>().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var kind in Kinds.Where(known.Contains)) // older versions of Defender have no ExclusionIpAddress
        {
            foreach (var value in rows[0][kind] as string[] ?? [])
            {
                if (value.StartsWith("N/A", StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add("defender: reading exclusions needs administrator rights, so they aren't saved.");
                    return null;
                }

                exclusions.Add(new DefenderExclusion(kind, value));
            }
        }

        return exclusions;
    }

    /// <summary>Every setting that Set-MpPreference takes, so a new version of Defender needs no change here. Null when they can't be read.</summary>
    private static DefenderSettings? ReadSettings(List<string> notes)
    {
        var problems = new List<string>();
        var row = Wmi.Query(Wmi.Defender, "SELECT * FROM MSFT_MpPreference", problems, "defender").FirstOrDefault();
        notes.AddRange(problems.Except(notes)); // reading the exclusions can say the same
        if (row is null)
            return null;
        try
        {
            using var definition = new ManagementClass(Wmi.Defender, "MSFT_MpPreference", null);
            using var parameters = definition.GetMethodParameters("Set");
            var settable = parameters.Properties.Cast<PropertyData>().Select(p => p.Name).Except(LeftOut).ToHashSet(StringComparer.Ordinal);
            var settings = new DefenderSettings();
            foreach (var property in row.Properties.Cast<PropertyData>().Where(p => settable.Contains(p.Name)))
            {
                if (!property.IsArray)
                {
                    settings.Values[property.Name] = property.Value switch
                    {
                        null => null,
                        string time when property.Type == CimType.DateTime => ManagementDateTimeConverter.ToTimeSpan(time).ToString("c", CultureInfo.InvariantCulture),
                        var value => Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text ? text : null,
                    };
                    continue;
                }

                // Without administrator rights, Defender shows some lists as empty instead of saying that it hides them.
                if (!Elevation.IsElevated())
                    continue;
                var items = Texts(property.Value);
                if (items.Any(i => i.StartsWith("N/A", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (Actions.TryGetValue(property.Name, out var actions))
                    items = items.Zip(Texts(row[actions]), (id, action) => $"{id}={action}").ToList();
                settings.Lists[property.Name] = items;
            }

            return settings;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            notes.Add($"defender: its settings couldn't be read ({ex.Message.Trim()}).");
            return null;
        }
    }

    private static List<string> Texts(object? array) =>
        (array as Array)?.Cast<object>().Select(i => Convert.ToString(i, CultureInfo.InvariantCulture)!).ToList() ?? [];
}

/// <summary>Defender's settings by the name Set-MpPreference gives them: those with one value, and the lists.</summary>
internal sealed class DefenderSettings
{
    public Dictionary<string, string?> Values { get; set; } = [];
    public Dictionary<string, List<string>> Lists { get; set; } = [];
}
