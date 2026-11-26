using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JumpBag.Core.Virtualization;

/// <summary>A .wslconfig setting: its section, key, kind of value, and whether the wsl pack may write it.</summary>
public sealed record WslSetting(string Section, string Key, string Kind, bool Writable, string[]? Choices = null);

/// <summary>
/// Reads and edits %UserProfile%\.wslconfig, the global WSL 2 settings file, as text: comments, order and
/// unknown lines are kept. Settings come from Microsoft's "Advanced settings configuration in WSL".
/// </summary>
public static partial class WslConfigFile
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");

    /// <summary>
    /// Known settings. Writable ones are the resource, networking and disk settings people change; kernel paths,
    /// kernel command lines and debugging switches are reported but never written.
    /// </summary>
    public static IReadOnlyList<WslSetting> Known { get; } =
    [
        new("wsl2", "memory", "size", true),
        new("wsl2", "processors", "int", true),
        new("wsl2", "swap", "size", true),
        new("wsl2", "swapFile", "path", true),
        new("wsl2", "localhostForwarding", "bool", true),
        new("wsl2", "nestedVirtualization", "bool", true),
        new("wsl2", "networkingMode", "choice", true, ["nat", "mirrored", "none", "virtioproxy", "bridged"]),
        new("wsl2", "dnsTunneling", "bool", true),
        new("wsl2", "dnsProxy", "bool", true),
        new("wsl2", "firewall", "bool", true),
        new("wsl2", "autoProxy", "bool", true),
        new("wsl2", "guiApplications", "bool", true),
        new("wsl2", "gpuSupport", "bool", true),
        new("wsl2", "vmIdleTimeout", "int", true),
        new("wsl2", "defaultVhdSize", "size", true),
        new("wsl2", "kernel", "path", false),
        new("wsl2", "kernelModules", "path", false),
        new("wsl2", "kernelCommandLine", "string", false),
        new("wsl2", "safeMode", "bool", false),
        new("wsl2", "debugConsole", "bool", false),
        new("wsl2", "maxCrashDumpCount", "int", false),
        new("wsl2", "virtiofs", "bool", false),
        new("wsl2", "kernelDebugPort", "int", false),
        new("wsl2", "systemDistro", "path", false),
        new("wsl2", "telemetry", "bool", false),
        new("wsl2", "debugConsoleLogFile", "path", false),
        new("wsl2", "kernelBootTimeout", "int", false),
        new("wsl2", "distributionStartTimeout", "int", false),
        new("wsl2", "mountDeviceTimeout", "int", false),
        new("wsl2", "crashDumpFolder", "path", false),
        new("wsl2", "loadDefaultKernelModules", "bool", false),
        new("wsl2", "loadKernelModules", "string", false),
        new("wsl2", "isolateDistroCgroup", "bool", false),
        new("experimental", "autoMemoryReclaim", "choice", true, ["disabled", "gradual", "dropCache"]),
        new("experimental", "sparseVhd", "bool", false),
        new("experimental", "bestEffortDnsParsing", "bool", true),
        new("experimental", "dnsTunnelingIpAddress", "string", false),
        new("experimental", "initialAutoProxyTimeout", "int", true),
        new("experimental", "ignoredPorts", "string", true),
        new("experimental", "hostAddressLoopback", "bool", true),
        new("general", "instanceIdleTimeout", "int", true),
        new("general", "distributionInstallPath", "path", true),
    ];

    public static WslSetting? Find(string section, string key) =>
        Known.FirstOrDefault(s => s.Section.Equals(section, StringComparison.OrdinalIgnoreCase) && s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    public sealed record Entry(string Section, string Key, string Value, int Line);

    [GeneratedRegex(@"^\s*\[\s*(?<name>[^\]]+?)\s*\]\s*$")]
    private static partial Regex SectionLine();

    [GeneratedRegex(@"^\s*(?<key>[A-Za-z0-9_.]+)\s*=\s*(?<value>.*?)\s*$")]
    private static partial Regex KeyLine();

    /// <summary>Every key = value line, with its section ("" before the first header) and 1-based line number.</summary>
    public static List<Entry> Parse(string text)
    {
        var entries = new List<Entry>();
        var section = "";
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (IsComment(line))
                continue;
            if (SectionLine().Match(line) is { Success: true } header)
            {
                section = header.Groups["name"].Value;
                continue;
            }

            if (KeyLine().Match(line) is { Success: true } kv)
                entries.Add(new Entry(section, kv.Groups["key"].Value, StripComment(kv.Groups["value"].Value), i + 1));
        }

        return entries;
    }

    private static bool IsComment(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith('#') || trimmed.StartsWith(';');
    }

    private static string StripComment(string value)
    {
        // A trailing " # note" is a comment; a # inside quotes is not.
        if (value.StartsWith('"'))
            return value;
        var hash = value.IndexOf(" #", StringComparison.Ordinal);
        return (hash >= 0 ? value[..hash] : value).Trim();
    }

    /// <summary>The value WSL would use for a setting: the last one in its section, or null when it isn't set.</summary>
    public static string? Get(string text, string section, string key) =>
        Parse(text).LastOrDefault(e => e.Section.Equals(section, StringComparison.OrdinalIgnoreCase) && e.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>
    /// Sets (or with a null value, removes) one setting and returns the new text. The first line for the key in its
    /// section is replaced and later duplicates are dropped; a missing key is added at the end of its section, and a
    /// missing section at the end of the file. Every other line is kept as it was.
    /// </summary>
    public static string Set(string text, string section, string key, string? value)
    {
        // Keep the file's own line endings; a new file gets Windows'.
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : text.Contains('\n', StringComparison.Ordinal) ? "\n" : Environment.NewLine;
        var lines = text.Length == 0 ? new List<string>() : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var endsWithNewline = lines.Count > 0 && lines[^1].Length == 0;
        if (endsWithNewline)
            lines.RemoveAt(lines.Count - 1);

        var canonicalKey = Find(section, key)?.Key ?? key;
        var written = $"{canonicalKey}={value}";

        int start = -1, end = lines.Count; // the section's body: lines (start, end)
        for (var i = 0; i < lines.Count; i++)
        {
            if (IsComment(lines[i]) || SectionLine().Match(lines[i]) is not { Success: true } header)
                continue;
            if (start >= 0)
            {
                end = i;
                break;
            }

            if (header.Groups["name"].Value.Equals(section, StringComparison.OrdinalIgnoreCase))
                start = i;
        }

        if (start < 0)
        {
            if (value is null)
                return text;
            while (lines.Count > 0 && lines[^1].Trim().Length == 0)
                lines.RemoveAt(lines.Count - 1);
            if (lines.Count > 0)
                lines.Add("");
            lines.Add($"[{section}]");
            lines.Add(written);
            return string.Join(newline, lines) + newline;
        }

        var matches = new List<int>();
        for (var i = start + 1; i < end; i++)
        {
            if (!IsComment(lines[i]) && KeyLine().Match(lines[i]) is { Success: true } kv && kv.Groups["key"].Value.Equals(key, StringComparison.OrdinalIgnoreCase))
                matches.Add(i);
        }

        if (matches.Count == 0)
        {
            if (value is null)
                return text;
            var insertAt = end;
            while (insertAt - 1 > start && lines[insertAt - 1].Trim().Length == 0)
                insertAt--;
            lines.Insert(insertAt, written);
        }
        else
        {
            foreach (var i in matches.Skip(1).Reverse())
                lines.RemoveAt(i);
            if (value is null)
                lines.RemoveAt(matches[0]);
            else
                lines[matches[0]] = written;
        }

        return string.Join(newline, lines) + (endsWithNewline || lines.Count > 0 ? newline : "");
    }

    [GeneratedRegex(@"^\d+(\.\d+)?\s*(B|KB|MB|GB|TB)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SizeValue();

    /// <summary>Why a value is wrong for a setting, or null when it's fine.</summary>
    public static string? Problem(WslSetting setting, string value)
    {
        var v = value.Trim().Trim('"');
        switch (setting.Kind)
        {
            case "bool" when !v.Equals("true", StringComparison.OrdinalIgnoreCase) && !v.Equals("false", StringComparison.OrdinalIgnoreCase):
                return $"{setting.Key} takes true or false, not '{value}'.";
            case "int" when !long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _):
                return $"{setting.Key} takes a whole number, not '{value}'.";
            case "size" when !SizeValue().IsMatch(v):
                return $"{setting.Key} takes a size such as 8GB or 512MB, not '{value}'.";
            case "choice" when !setting.Choices!.Contains(v, StringComparer.OrdinalIgnoreCase):
                return $"{setting.Key} takes {string.Join(", ", setting.Choices!)}, not '{value}'.";
            case "path" when !Regex.IsMatch(v, @"^([A-Za-z]:\\|%[A-Za-z_]+%)[^""<>|?*\r\n]*$"):
                return $"{setting.Key} takes a full folder path such as D:\\WSL, not '{value}'.";
            default:
                return v.Contains('\n', StringComparison.Ordinal) || v.Contains('\r', StringComparison.Ordinal) ? $"{setting.Key} can't span lines." : null;
        }
    }

    /// <summary>Bytes for a size value such as 8GB (a bare number is bytes), or null.</summary>
    public static long? Bytes(string value)
    {
        var m = Regex.Match(value.Trim(), @"^(?<n>\d+(\.\d+)?)\s*(?<u>B|KB|MB|GB|TB)?$", RegexOptions.IgnoreCase);
        if (!m.Success)
            return null;
        var n = double.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
        var unit = m.Groups["u"].Value.ToUpperInvariant();
        var scale = unit switch { "KB" => 1024d, "MB" => 1024d * 1024, "GB" => 1024d * 1024 * 1024, "TB" => 1024d * 1024 * 1024 * 1024, _ => 1d };
        return (long)(n * scale);
    }

    /// <summary>Problems WSL would silently ignore: unknown keys, keys in the wrong section, bad values, duplicates.</summary>
    public static List<string> Problems(string text)
    {
        var problems = new List<string>();
        foreach (var e in Parse(text))
        {
            var known = Find(e.Section, e.Key);
            if (known is not null)
            {
                if (Problem(known, e.Value) is { } bad)
                    problems.Add($"Line {e.Line}: {bad}");
                continue;
            }

            var elsewhere = Known.FirstOrDefault(s => s.Key.Equals(e.Key, StringComparison.OrdinalIgnoreCase));
            problems.Add(elsewhere is not null
                ? $"Line {e.Line}: {e.Key} belongs under [{elsewhere.Section}], not {(e.Section.Length == 0 ? "outside any section" : $"[{e.Section}]")}, so WSL ignores it."
                : $"Line {e.Line}: WSL doesn't know '{e.Key}'{(e.Section.Length > 0 ? $" in [{e.Section}]" : "")}, so it's ignored (a typo?).");
        }

        foreach (var dup in Parse(text).GroupBy(e => (e.Section.ToLowerInvariant(), e.Key.ToLowerInvariant())).Where(g => g.Count() > 1))
            problems.Add($"{dup.First().Key} is set {dup.Count()} times in [{dup.First().Section}]; the last one (line {dup.Last().Line}) wins.");

        return problems;
    }

    /// <summary>Reads the file as WSL does (UTF-8, BOM stripped); null when it doesn't exist.</summary>
    public static string? Read(string? path = null)
    {
        path ??= DefaultPath;
        return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
    }
}
