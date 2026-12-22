using System.Globalization;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record InstalledApp(string Name, string? Version, string? Publisher, DateOnly? InstallDate, long? SizeBytes, string Scope);

/// <summary>One program registered for uninstall, as its registry key has it (only the name is trimmed). IsUpdate: an update or patch of another program.</summary>
public sealed record UninstallEntry(string Name, string? Version, string? Publisher, string? InstallLocation, string? InstallDate, int? EstimatedSizeKb, bool SystemComponent, bool IsUpdate, string Scope);

public sealed record AppsReport
{
    public int Count { get; init; }
    public List<InstalledApp> Apps { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public static class AppsCollector
{
    private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Desktop apps registered for uninstall, and the Store (MSIX) apps registered for this user that have a Start entry.</summary>
    public static AppsReport Collect(string? filter = null)
    {
        // Components, updates and patches are not apps a person installed.
        var apps = Uninstall(skipUnreadable: true).Where(e => !e.SystemComponent && !e.IsUpdate).Select(e => new InstalledApp(
            e.Name,
            e.Version?.Trim(),
            e.Publisher?.Trim(),
            DateOnly.TryParseExact(e.InstallDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var installed) ? installed : null,
            e.EstimatedSizeKb is > 0 and var kilobytes ? kilobytes * 1024L : null,
            e.Scope)).ToList();

        var notes = new List<string>();
        // Store apps: the ones with a Start entry; frameworks and Windows' own system components are left out.
        apps.AddRange(StorePackages.Read(notes).Where(p => p.IsApp && !p.IsSystem).Select(p => new InstalledApp(p.DisplayName, p.Version, p.Publisher, null, null, "store")));

        var unique = apps
            .GroupBy(app => (app.Name.ToUpperInvariant(), app.Version))
            .Select(group => group.First())
            .Where(app => filter is null
                || app.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (app.Publisher?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new AppsReport
        {
            Count = unique.Count,
            Apps = unique,
            Notes = notes,
        };
    }

    /// <summary>
    /// Every program registered for uninstall that has a display name: this PC's 64-bit and 32-bit ones, then this
    /// user's. Updates and system components are included, so each caller leaves out what it doesn't want. A list
    /// that can't be read throws, because a checkpoint must not save a short one. With skipUnreadable it's left out.
    /// </summary>
    public static List<UninstallEntry> Uninstall(bool skipUnreadable = false) =>
    [
        .. Read(RegistryHive.LocalMachine, RegistryView.Registry64, UninstallPath, "machine", skipUnreadable),
        .. Read(RegistryHive.LocalMachine, RegistryView.Registry32, UninstallPath, "machine", skipUnreadable),
        .. Read(RegistryHive.CurrentUser, RegistryView.Registry64, UninstallPath, "user", skipUnreadable),
    ];

    internal static List<UninstallEntry> Read(RegistryHive hive, RegistryView view, string path, string scope, bool skipUnreadable)
    {
        var entries = new List<UninstallEntry>();
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var uninstall = skipUnreadable ? Reg.Open(hive, path, view) : root.OpenSubKey(path, writable: false);
        foreach (var subkey in uninstall?.GetSubKeyNames() ?? [])
        {
            using var key = uninstall!.OpenSubKey(subkey, writable: false);
            if (key?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name))
                continue;

            entries.Add(new UninstallEntry(
                name.Trim(),
                key.GetValue("DisplayVersion") as string,
                key.GetValue("Publisher") as string,
                key.GetValue("InstallLocation") as string,
                key.GetValue("InstallDate") as string,
                key.GetValue("EstimatedSize") as int?,
                key.GetValue("SystemComponent") is 1,
                key.GetValue("ParentKeyName") is not null || key.GetValue("ReleaseType") is "Update" or "Hotfix" or "Security Update",
                scope));
        }

        return entries;
    }
}
