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
/// Reads any registry key, read-only, for the long tail no focused tool covers. Every hive and key the caller's
/// rights can open is read, and values come back as they are (binary values as hex). Only the output's size is
/// capped, so one call can't flood the model's context.
/// </summary>
public static class RegistryQuery
{
    public const int MaxDepth = 5;
    private const int MaxValuesPerKey = 500;
    private const int MaxSubkeys = 500;
    private const int MaxKeys = 500;
    private const int MaxText = 4000;
    private const int MaxBinary = 512;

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
            return (hive, NormalizePath(rest));
        }

        error = $"'{path}' doesn't start with a hive: use HKLM, HKCU, HKCR, HKU or HKCC (for example HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion).";
        return null;
    }

    /// <summary>A path as the registry opens it: empty segments dropped (.NET collapses "\\"), each segment trimmed.</summary>
    internal static string NormalizePath(string subPath) =>
        string.Join('\\', subPath.Replace('/', '\\').Split('\\').Select(s => s.Trim()).Where(s => s.Length > 0));

    public static RegistryQueryResult Read(string path, string? valueName = null, int depth = 0, bool view32 = false)
    {
        if (Parse(path, out var error) is not { } parsed)
            return new RegistryQueryResult { Error = error };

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
            return new RegistryQueryResult { Error = $"{path} can't be read with this process's rights. Run elevated; the SAM and SECURITY hives open only as SYSTEM." };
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
            values[name.Length == 0 ? "(Default)" : name] = Describe(key, name);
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
            return result with { SubkeyNames = [.. subkeyNames.Take(MaxSubkeys)] };

        var children = new List<RegistryKeyResult>();
        foreach (var name in subkeyNames.Take(MaxSubkeys))
        {
            var childPath = subPath.Length == 0 ? name : subPath + "\\" + name;
            if (budget <= 0)
                break;

            try
            {
                using var child = key.OpenSubKey(name, writable: false);
                if (child is not null)
                    children.Add(ReadKey(child, Display(hive, childPath), hive, childPath, null, depth - 1, ref budget, notes));
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                children.Add(new RegistryKeyResult { Path = Display(hive, childPath), Values = new() { ["(not read)"] = "this process's rights can't open it" } });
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
            RegistryValueKind.Binary or RegistryValueKind.None or RegistryValueKind.Unknown when value is byte[] bytes => Hex(bytes),
            RegistryValueKind.DWord => value is int i ? (long)(uint)i : value,
            RegistryValueKind.QWord => value,
            RegistryValueKind.MultiString => value is string[] lines ? lines.Take(200).Select(l => Text(l)).ToArray() : value,
            RegistryValueKind.String or RegistryValueKind.ExpandString => value is string s ? Text(s) : value,
            _ => $"({kind})",
        };
    }

    /// <summary>Binary data as hex, the first <see cref="MaxBinary"/> bytes.</summary>
    internal static string Hex(byte[] bytes) =>
        bytes.Length <= MaxBinary
            ? $"hex:{Convert.ToHexString(bytes)}"
            : $"hex:{Convert.ToHexString(bytes, 0, MaxBinary)}… ({bytes.Length} bytes)";

    /// <summary>A string value, shortened past <paramref name="max"/> characters.</summary>
    internal static string Text(string s, int max = MaxText) => s.Length <= max ? s : s[..max] + "…";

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
        return subPath.Length == 0 ? prefix : prefix + "\\" + subPath;
    }
}
