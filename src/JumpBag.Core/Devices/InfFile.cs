using System.Globalization;
using System.Runtime.InteropServices;

namespace JumpBag.Core.Devices;

/// <summary>
/// What a driver INF says about itself: class, provider, version and date (the [Version] section), and the
/// device IDs it installs on (the model sections its [Manufacturer] section names, for this PC's processor).
/// Every driver package keeps a copy of its INF in %SystemRoot%\INF, third-party ones as oemNN.inf.
/// </summary>
public sealed record InfFile(string Name, string? ClassGuid, string Provider, DateTime? Date, string Version, IReadOnlySet<string> Ids)
{
    public static InfFile? Read(string path) => Read(path, RuntimeInformation.OSArchitecture);

    internal static InfFile? Read(string path, Architecture architecture)
    {
        // NTamd64.10.0...22000 names a processor, and Windows takes only its own sections. "NT.10.0" is for any.
        string[] others = architecture == Architecture.Arm64 ? ["NTx86", "NTia64", "NTamd64"] : ["NTx86", "NTia64", "NTarm"];
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var sections = Sections(lines);
        var strings = sections.GetValueOrDefault("Strings") ?? [];
        string Resolve(string value)
        {
            var text = Unquote(value);
            return text.StartsWith('%') && text.EndsWith('%') && text.Length > 2
                && strings.FirstOrDefault(s => s.Key.Equals(text[1..^1], StringComparison.OrdinalIgnoreCase)) is { Key: not null } found
                ? Unquote(found.Value)
                : text;
        }

        var version = sections.GetValueOrDefault("Version") ?? [];
        string? Field(string name) => version.FirstOrDefault(v => v.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

        var (date, number) = DriverVer(Field("DriverVer"));
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, manufacturer) in sections.GetValueOrDefault("Manufacturer") ?? [])
        {
            var parts = manufacturer.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            var models = parts[0];
            var decorations = parts.Skip(1).Where(d => !others.Any(o => d.StartsWith(o, StringComparison.OrdinalIgnoreCase))).ToList();
            IEnumerable<string> names = decorations.Count == 0 && parts.Length == 1 ? new[] { models } : decorations.Select(d => $"{models}.{d}").Append(models);
            foreach (var name in names)
            {
                foreach (var (_, line) in sections.GetValueOrDefault(name) ?? [])
                {
                    // "%Desc% = InstallSection, HardwareId, CompatibleId..."
                    foreach (var id in line.Split(',').Skip(1).Select(i => Unquote(i.Trim())).Where(i => i.Length > 0))
                        ids.Add(id);
                }
            }
        }

        return new InfFile(Path.GetFileName(path), Field("ClassGuid") is { } guid ? Unquote(guid) : null, Field("Provider") is { } provider ? Resolve(provider) : "", date, number, ids);
    }

    /// <summary>"06/21/2006,10.0.26100.1" (the month may have one digit).</summary>
    internal static (DateTime? Date, string Version) DriverVer(string? value)
    {
        var parts = (value ?? "").Split(',', 2, StringSplitOptions.TrimEntries);
        DateTime? date = parts.Length > 0 && DateTime.TryParseExact(parts[0], ["M/d/yyyy", "MM/dd/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        return (date, parts.Length > 1 ? parts[1] : "");
    }

    /// <summary>Sections by name (case-insensitive), each a list of key = value lines (value only when there's no "=").</summary>
    internal static Dictionary<string, List<(string Key, string Value)>> Sections(IEnumerable<string> lines)
    {
        var sections = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        List<(string, string)>? current = null;
        foreach (var raw in lines)
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0)
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var name = line[1..^1].Trim();
                if (!sections.TryGetValue(name, out current))
                    sections[name] = current = [];
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            current?.Add(equals < 0 ? ("", line) : (line[..equals].Trim(), line[(equals + 1)..].Trim()));
        }

        return sections;
    }

    /// <summary>Drops a ";" comment that isn't inside quotes.</summary>
    private static string StripComment(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
                quoted = !quoted;
            else if (line[i] == ';' && !quoted)
                return line[..i];
        }

        return line;
    }

    private static string Unquote(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
}
