using System.Globalization;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record InstalledApp(string Name, string? Version, string? Publisher, DateOnly? InstallDate, long? SizeBytes, string Scope);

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
        var apps = new List<InstalledApp>();
        Read(RegistryHive.LocalMachine, RegistryView.Registry64, "machine", apps);
        Read(RegistryHive.LocalMachine, RegistryView.Registry32, "machine", apps);
        Read(RegistryHive.CurrentUser, RegistryView.Registry64, "user", apps);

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

    private static void Read(RegistryHive hive, RegistryView view, string scope, List<InstalledApp> apps)
    {
        using var uninstall = Reg.Open(hive, UninstallPath, view);
        if (uninstall is null)
            return;

        foreach (var subkeyName in uninstall.GetSubKeyNames())
        {
            using var key = uninstall.OpenSubKey(subkeyName, writable: false);
            if (key?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name))
                continue;

            // Skip components, updates and patches; they are not apps a person installed.
            if (key.GetValue("SystemComponent") is 1
                || key.GetValue("ParentKeyName") is not null
                || key.GetValue("ReleaseType") is "Update" or "Hotfix" or "Security Update")
            {
                continue;
            }

            DateOnly? installed = key.GetValue("InstallDate") is string date
                && DateOnly.TryParseExact(date, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    ? parsed
                    : null;

            long? size = key.GetValue("EstimatedSize") is int kilobytes && kilobytes > 0 ? kilobytes * 1024L : null;

            apps.Add(new InstalledApp(
                name.Trim(),
                (key.GetValue("DisplayVersion") as string)?.Trim(),
                (key.GetValue("Publisher") as string)?.Trim(),
                installed,
                size,
                scope));
        }
    }
}
