using System.Management;
using System.Text;
using System.Text.Json;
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

    /// <summary>Runs a Windows PowerShell command line (for modules PowerShell 7 lacks: Defender, Appx).</summary>
    public static ProcessResult? PowerShell(string script) =>
        ProcessRunner.Run(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes("$ErrorActionPreference = 'Stop'; " + script))],
            TimeSpan.FromMinutes(5));

    public static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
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
        var apps = new List<SavedApp>();
        foreach (var (hive, path) in new[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        })
        {
            using var uninstall = hive.OpenSubKey(path);
            foreach (var name in uninstall?.GetSubKeyNames() ?? [])
            {
                using var app = uninstall!.OpenSubKey(name);
                if (app?.GetValue("DisplayName") is string display && display.Trim().Length > 0 && app.GetValue("SystemComponent") is not 1)
                    apps.Add(new SavedApp(display.Trim(), app.GetValue("DisplayVersion") as string, "program", null));
            }
        }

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

internal sealed record DefenderExclusion(string Kind, string Value);

/// <summary>Microsoft Defender's exclusions (paths, extensions, processes, addresses). Reading them needs administrator rights.</summary>
internal sealed class DefenderArea : ICheckpointArea
{
    public string Name => "defender";

    private const string FileName = "defender.json";
    private static readonly string[] Kinds = ["ExclusionPath", "ExclusionExtension", "ExclusionProcess", "ExclusionIpAddress"];

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        if (Read(notes) is { } exclusions)
            AreaFile.Write(folder, FileName, exclusions);
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        if (AreaFile.Read<List<DefenderExclusion>>(folder, FileName) is not { } old || Read(notes) is not { } now)
            return [];
        return Compare(old, now);
    }

    internal static List<Change> Compare(List<DefenderExclusion> old, List<DefenderExclusion> now)
    {
        var changes = new List<Change>();
        foreach (var gone in old.Except(now))
            changes.Add(Make("removed", gone, gone.Value, null));
        foreach (var added in now.Except(old))
            changes.Add(Make("added", added, null, added.Value));
        return changes;
    }

    private static Change Make(string what, DefenderExclusion exclusion, string? before, string? after) => new()
    {
        Area = "defender",
        Item = $"{exclusion.Kind}: {exclusion.Value}",
        What = what,
        Before = before,
        After = after,
        NeedsAdmin = true,
        Hazard = what == "removed" ? Hazards.Script($"Add-MpPreference -{exclusion.Kind}").FirstOrDefault() : null,
        Key = exclusion,
    };

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        foreach (var change in changes)
        {
            var exclusion = (DefenderExclusion)change.Key!;
            var verb = change.What == "added" ? "Remove-MpPreference" : "Add-MpPreference";
            var result = AreaFile.PowerShell($"{verb} -{exclusion.Kind} {AreaFile.Quote(exclusion.Value)}");
            log.Record(change, result is { Succeeded: true }, result is { Succeeded: true } ? $"{verb} -{exclusion.Kind}" : $"{verb} failed: {AreaFile.Failure(result)}");
        }
    }

    private static List<DefenderExclusion>? Read(List<string> notes)
    {
        var rows = Wmi.Query(@"root\Microsoft\Windows\Defender", "SELECT " + string.Join(", ", Kinds) + " FROM MSFT_MpPreference", notes, "defender");
        if (rows.Count == 0)
            return null;
        var exclusions = new List<DefenderExclusion>();
        foreach (var kind in Kinds)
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
}
