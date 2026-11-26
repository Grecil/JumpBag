using Microsoft.Win32;

namespace JumpBag.Core.Developer;

/// <summary>
/// The user and machine PATH as stored in the registry (unexpanded), and the pure edits the dev pack makes:
/// removing duplicates, removing or adding one entry. Writing happens in the engine's Edit-PathVariable.
/// </summary>
public static class PathVariable
{
    public const string UserKey = @"Environment";
    public const string MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    public static RegistryKey? Open(string scope, bool writable = false) => scope.ToLowerInvariant() switch
    {
        "user" => Registry.CurrentUser.OpenSubKey(UserKey, writable),
        "machine" => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(MachineKey, writable),
        _ => throw new ArgumentException($"PATH scope is user or machine, not '{scope}'."),
    };

    /// <summary>The stored value, with %variables% left as they are.</summary>
    public static string Raw(string scope)
    {
        using var key = Open(scope);
        return key?.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
    }

    public static List<string> Split(string raw) =>
        raw.Split(';').Select(e => e.Trim()).Where(e => e.Length > 0).ToList();

    /// <summary>How an entry is compared: variables expanded, quotes and trailing separators dropped, case ignored.</summary>
    public static string Normalize(string entry)
    {
        var expanded = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
        var trimmed = expanded.Replace('/', '\\').TrimEnd('\\');
        return (trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : trimmed).ToUpperInvariant();
    }

    /// <summary>
    /// Drops entries that repeat an earlier one (and, for the user PATH, ones the machine PATH already has,
    /// since Windows puts the machine PATH first). The first spelling of each entry is kept.
    /// </summary>
    public static (List<string> Kept, List<string> Removed) Dedupe(IEnumerable<string> entries, IEnumerable<string>? earlier = null)
    {
        var seen = new HashSet<string>((earlier ?? []).Select(Normalize), StringComparer.Ordinal);
        var kept = new List<string>();
        var removed = new List<string>();
        foreach (var entry in entries)
        {
            if (seen.Add(Normalize(entry)))
                kept.Add(entry);
            else
                removed.Add(entry);
        }

        return (kept, removed);
    }

    /// <summary>True for Windows' own folders, which the dev pack never removes (only their duplicates).</summary>
    public static bool IsWindowsFolder(string entry)
    {
        var windows = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var normalized = Normalize(entry);
        return normalized == windows || normalized.StartsWith(windows + "\\", StringComparison.Ordinal);
    }
}
