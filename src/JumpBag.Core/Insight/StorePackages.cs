using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

/// <summary>A startup task a Store app declares in its manifest (windows.startupTask).</summary>
public sealed record StoreStartupTask(string TaskId, string? DisplayName, bool DefaultEnabled);

/// <summary>What a package's manifest says about it.</summary>
public sealed record PackageManifest(string? DisplayName, string? Publisher, bool Framework, bool HasStartEntry, List<StoreStartupTask> StartupTasks);

/// <summary>A Store (MSIX/AppX) package registered for this user.</summary>
public sealed record StorePackage(string FullName, string FamilyName, string Name, string DisplayName, string Version, string? Publisher, bool IsApp, bool IsSystem, List<StoreStartupTask> StartupTasks);

/// <summary>
/// Store packages registered for the current user, from the AppModel repository and each package's
/// AppxManifest.xml: no PowerShell Appx module, no WinRT. Read-only.
/// </summary>
public static class StorePackages
{
    private const string Repository = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private const string AppData = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

    public static List<StorePackage> Read(ICollection<string> notes)
    {
        var packages = new List<StorePackage>();
        using var repository = Registry.CurrentUser.OpenSubKey(Repository);
        if (repository is null)
            return packages;

        var unreadable = 0;
        foreach (var fullName in repository.GetSubKeyNames())
        {
            using var key = repository.OpenSubKey(fullName);
            var root = key?.GetValue("PackageRootFolder") as string;
            if (root is null)
                continue;

            PackageManifest? manifest = null;
            try
            {
                var file = Path.Combine(root, "AppxManifest.xml");
                if (File.Exists(file))
                    manifest = ParseManifest(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                unreadable++;
            }

            if (manifest is null || manifest.Framework)
                continue;

            var parts = fullName.Split('_');
            var name = parts[0];
            var family = parts.Length >= 5 ? $"{parts[0]}_{parts[^1]}" : fullName;
            var display = Resolve(key!.GetValue("DisplayName") as string, fullName, name) ?? Resolve(manifest.DisplayName, fullName, name) ?? name;
            packages.Add(new StorePackage(
                fullName,
                family,
                name,
                display,
                parts.Length > 1 ? parts[1] : "",
                Resolve(manifest.Publisher, fullName, name),
                manifest.HasStartEntry,
                root.StartsWith(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps"), StringComparison.OrdinalIgnoreCase),
                manifest.StartupTasks));
        }

        if (unreadable > 0)
            notes.Add($"{unreadable} Store package manifest(s) couldn't be read.");
        return packages;
    }

    /// <summary>The manifest facts that matter here; namespaces vary by Windows version, so elements are matched by local name.</summary>
    internal static PackageManifest ParseManifest(string xml)
    {
        var doc = XDocument.Parse(xml);
        IEnumerable<XElement> All(string local) => doc.Descendants().Where(e => e.Name.LocalName == local);

        var properties = All("Properties").FirstOrDefault();
        var framework = properties?.Elements().FirstOrDefault(e => e.Name.LocalName == "Framework")?.Value.Trim() == "true";
        var visible = All("Application").Any(app => app.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements")?.Attribute("AppListEntry")?.Value != "none");
        var tasks = All("StartupTask")
            .Select(t => new StoreStartupTask(
                t.Attribute("TaskId")?.Value ?? "",
                t.Attribute("DisplayName")?.Value,
                string.Equals(t.Attribute("Enabled")?.Value, "true", StringComparison.OrdinalIgnoreCase)))
            .Where(t => t.TaskId.Length > 0)
            .ToList();

        return new PackageManifest(
            properties?.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value.Trim(),
            properties?.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value.Trim(),
            framework,
            visible,
            tasks);
    }

    /// <summary>
    /// Whether a Store app's startup task runs: its State under SystemAppData (0 off, 1 turned off by the
    /// person, 2 on, 3 off by policy, 4 on by policy). Without one, the manifest's default applies.
    /// </summary>
    public static (bool Enabled, string Why) StartupState(string familyName, StoreStartupTask task)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{AppData}\{familyName}\{task.TaskId}");
        return StateMeaning(key?.GetValue("State") is int state ? state : null, task.DefaultEnabled);
    }

    internal static (bool Enabled, string Why) StateMeaning(int? state, bool defaultEnabled) => state switch
    {
        0 => (false, "off"),
        1 => (false, "turned off by the user"),
        2 => (true, "on"),
        3 => (false, "turned off by a policy"),
        4 => (true, "on by a policy"),
        _ => (defaultEnabled, defaultEnabled ? "on (app default)" : "off (app default)"),
    };

    /// <summary>Turns "@{...?ms-resource://...}" and "ms-resource:Key" into the text Windows shows.</summary>
    internal static string? Resolve(string? value, string fullName, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (!value.StartsWith('@') && !value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            return value.Trim();

        var source = value.StartsWith('@') ? value : IndirectFor(value, fullName, name);
        var buffer = new StringBuilder(512);
        return SHLoadIndirectString(source, buffer, buffer.Capacity, IntPtr.Zero) == 0 && buffer.Length > 0 && !buffer.ToString().StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
            ? buffer.ToString()
            : null;
    }

    /// <summary>A bare "ms-resource:Key" names a string in the package's Resources map unless it has a path.</summary>
    internal static string IndirectFor(string value, string fullName, string name)
    {
        var key = value["ms-resource:".Length..].TrimStart('/');
        var uri = key.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase) ? $"ms-resource://{key}"
            : key.Contains('/', StringComparison.Ordinal) ? $"ms-resource://{name}/{key}"
            : $"ms-resource://{name}/Resources/{key}";
        return $"@{{{fullName}?{uri}}}";
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string source, StringBuilder output, int capacity, IntPtr reserved);
}
