using Microsoft.Win32;

namespace JumpBag.Core.Insight;

/// <summary>One registry key as read: its values, its subkeys (named, or read further down to the depth asked).</summary>
public sealed record RegistryKeyResult
{
    public string Path { get; init; } = "";
    public Dictionary<string, object?> Values { get; init; } = [];
    public List<string> SubkeyNames { get; init; } = [];
    public List<RegistryKeyResult> Subkeys { get; init; } = [];
    public int? SubkeysNotListed { get; init; }
}

public sealed record RegistryQueryResult
{
    public string? Error { get; init; }
    public RegistryKeyResult? Key { get; init; }
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Reads any registry key for the long tail no focused tool covers, read-only. What it refuses or hides is
/// decided by <see cref="JumpBag.Core.Safety.NeverCollect"/>: the SAM and SECURITY hives, environment variables,
/// Wi-Fi names, Bluetooth pairing, lists of files and commands used, and values named like secrets or holding
/// hardware addresses or tokens. Binary values are shown by size only; everything is capped in size, and the
/// JSON layer masks personal names and paths like every other tool.
/// </summary>
public static class RegistryQuery
{
    public const int MaxDepth = 3;
    private const int MaxValuesPerKey = 100;
    private const int MaxSubkeys = 200;
    private const int MaxKeys = 150;
    private const int MaxText = 500;

    private static readonly (string Prefix, RegistryHive Hive)[] Hives =
    [
        ("HKEY_LOCAL_MACHINE", RegistryHive.LocalMachine), ("HKLM", RegistryHive.LocalMachine),
        ("HKEY_CURRENT_USER", RegistryHive.CurrentUser), ("HKCU", RegistryHive.CurrentUser),
        ("HKEY_CLASSES_ROOT", RegistryHive.ClassesRoot), ("HKCR", RegistryHive.ClassesRoot),
        ("HKEY_USERS", RegistryHive.Users), ("HKU", RegistryHive.Users),
        ("HKEY_CURRENT_CONFIG", RegistryHive.CurrentConfig), ("HKCC", RegistryHive.CurrentConfig),
    ];

    /// <summary>"HKLM\SOFTWARE\X", "HKEY_LOCAL_MACHINE\SOFTWARE\X" or "HKLM:\SOFTWARE\X"; null with an error otherwise.</summary>
    internal static (RegistryHive Hive, string SubPath)? Parse(string path, out string? error)
    {
        error = null;
        var text = path.Trim().Replace('/', '\\');
        if (text.StartsWith(@"Registry::", StringComparison.OrdinalIgnoreCase))
            text = text["Registry::".Length..];
        foreach (var (prefix, hive) in Hives)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var rest = text[prefix.Length..];
            if (rest.StartsWith(':'))
                rest = rest[1..];
            if (rest.Length > 0 && rest[0] != '\\')
                continue; // "HKLMX" isn't a hive
            return (hive, JumpBag.Core.Safety.NeverCollect.NormalizeRegistryPath(rest));
        }

        error = $"'{path}' doesn't start with a hive: use HKLM, HKCU, HKCR, HKU or HKCC (for example HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion).";
        return null;
    }

    internal static string? WhyRefused(RegistryHive hive, string subPath) => JumpBag.Core.Safety.NeverCollect.WhyRegistryKeyRefused(hive, subPath);

    public static RegistryQueryResult Read(string path, string? valueName = null, int depth = 0, bool view32 = false)
    {
        if (Parse(path, out var error) is not { } parsed)
            return new RegistryQueryResult { Error = error };
        if (WhyRefused(parsed.Hive, parsed.SubPath) is { } refused)
            return new RegistryQueryResult { Error = refused };

        var notes = new List<string>();
        depth = Math.Clamp(depth, 0, MaxDepth);
        try
        {
            using var root = RegistryKey.OpenBaseKey(parsed.Hive, view32 ? RegistryView.Registry32 : RegistryView.Registry64);
            using var key = parsed.SubPath.Length == 0 ? root : root.OpenSubKey(parsed.SubPath, writable: false);
            if (key is null)
                return new RegistryQueryResult { Error = $"{path} doesn't exist{(view32 ? " in the 32-bit view" : "")}." };

            var budget = MaxKeys;
            var result = ReadKey(key, Display(parsed.Hive, parsed.SubPath), parsed.Hive, parsed.SubPath, valueName, depth, ref budget, notes);
            if (budget <= 0)
                notes.Add($"Stopped after {MaxKeys} keys; ask for a deeper path or a smaller depth.");
            return new RegistryQueryResult { Key = result, Notes = notes };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return new RegistryQueryResult { Error = $"{path} can't be read without administrator rights (or not at all)." };
        }
        catch (IOException ex)
        {
            return new RegistryQueryResult { Error = $"{path} couldn't be read: {ex.Message}" };
        }
    }

    private static RegistryKeyResult ReadKey(RegistryKey key, string display, RegistryHive hive, string subPath, string? valueName, int depth, ref int budget, List<string> notes)
    {
        budget--;
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var names = valueName is null ? key.GetValueNames() : key.GetValueNames().Where(n => n.Equals(valueName, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var name in names.Take(MaxValuesPerKey))
        {
            // A value's name can hold an address too; names that only differed there are kept apart.
            var shown = name.Length == 0 ? "(Default)" : JumpBag.Core.Safety.NeverCollect.ScrubAddresses(name);
            for (var n = 2; values.ContainsKey(shown); n++)
                shown = $"{JumpBag.Core.Safety.NeverCollect.ScrubAddresses(name)} ({n})";
            values[shown] = JumpBag.Core.Safety.NeverCollect.IsHiddenName(name) ? JumpBag.Core.Safety.NeverCollect.HiddenValue : Describe(key, name);
        }
        if (names.Length > MaxValuesPerKey)
            notes.Add($"{display}: only the first {MaxValuesPerKey} of {names.Length} values are shown.");
        if (valueName is not null && names.Length == 0)
            notes.Add($"{display} has no value named '{valueName}'.");

        string[] subkeyNames;
        try
        {
            subkeyNames = key.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            subkeyNames = [];
        }

        var result = new RegistryKeyResult
        {
            Path = display,
            Values = values,
            SubkeysNotListed = subkeyNames.Length > MaxSubkeys ? subkeyNames.Length - MaxSubkeys : null,
        };

        if (valueName is not null)
            return result with { SubkeysNotListed = null };
        if (depth == 0)
            return result with { SubkeyNames = [.. subkeyNames.Take(MaxSubkeys).Select(SubkeyName)] };

        var children = new List<RegistryKeyResult>();
        foreach (var name in subkeyNames.Take(MaxSubkeys))
        {
            var childPath = subPath.Length == 0 ? name : subPath + "\\" + name;
            if (budget <= 0)
                break;
            if (JumpBag.Core.Safety.NeverCollect.IsHiddenText(name))
            {
                children.Add(new RegistryKeyResult { Path = Display(hive, subPath.Length == 0 ? SubkeyName(name) : subPath + "\\" + SubkeyName(name)) });
                continue;
            }

            if (WhyRefused(hive, childPath) is not null)
            {
                children.Add(new RegistryKeyResult { Path = Display(hive, childPath), Values = new() { ["(not read)"] = "refused: see the query_registry description" } });
                continue;
            }

            try
            {
                using var child = key.OpenSubKey(name, writable: false);
                if (child is not null)
                    children.Add(ReadKey(child, Display(hive, childPath), hive, childPath, null, depth - 1, ref budget, notes));
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                children.Add(new RegistryKeyResult { Path = Display(hive, childPath), Values = new() { ["(not read)"] = "needs administrator rights" } });
            }
        }

        return result with { Subkeys = children };
    }

    private static object? Describe(RegistryKey key, string name)
    {
        var kind = key.GetValueKind(name);
        var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return kind switch
        {
            // Binary data can hold hardware addresses, keys or anything else: its size is enough to diagnose with.
            RegistryValueKind.Binary => $"(binary, {(value as byte[])?.Length ?? 0} bytes)",
            RegistryValueKind.DWord => value is int i ? (long)(uint)i : value,
            RegistryValueKind.QWord => value,
            RegistryValueKind.MultiString => value is string[] lines ? lines.Take(50).Select(Text).ToArray() : value,
            RegistryValueKind.String or RegistryValueKind.ExpandString => value is string s ? Text(s) : value,
            _ => $"({kind})",
        };
    }

    /// <summary>
    /// A string value, unless it is a hardware address or looks like a token; addresses inside it (a device ID's
    /// Bluetooth address, this PC's own adapters') are replaced before it's shortened.
    /// </summary>
    internal static string Text(string s, int max = MaxText)
    {
        if (JumpBag.Core.Safety.NeverCollect.HardwareAddress().IsMatch(s.Trim()))
            return "(hardware address, not shown)";
        if (JumpBag.Core.Safety.NeverCollect.IsHiddenText(s))
            return JumpBag.Core.Safety.NeverCollect.HiddenValue;
        s = JumpBag.Core.Safety.NeverCollect.ScrubAddresses(s);
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>
    /// Subkeys named after hardware addresses (Bluetooth and network devices) are listed without the address, and so
    /// are those whose name holds one (SWD\RADIO\Bluetooth_&lt;address&gt;, a device container's GUID).
    /// </summary>
    private static string SubkeyName(string name) =>
        JumpBag.Core.Safety.NeverCollect.IsHiddenText(name) ? "(hardware address)" : JumpBag.Core.Safety.NeverCollect.ScrubAddresses(name);

    private static string Clip(string text) => text.Length <= MaxText ? text : text[..MaxText] + "…";

    private static string Display(RegistryHive hive, string subPath)
    {
        var prefix = hive switch
        {
            RegistryHive.LocalMachine => "HKLM",
            RegistryHive.CurrentUser => "HKCU",
            RegistryHive.ClassesRoot => "HKCR",
            RegistryHive.Users => "HKU",
            _ => "HKCC",
        };
        // A path is built from key names, which can hold an address.
        return subPath.Length == 0 ? prefix : prefix + "\\" + JumpBag.Core.Safety.NeverCollect.ScrubAddresses(subPath);
    }
}
