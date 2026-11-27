using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text;

namespace JumpBag.Core.Insight;

public sealed record EventGroup(string Provider, int Id, string Level, int Count, DateTime First, DateTime Last, string? Message);

public sealed record EventEntry(DateTime Time, string Provider, int Id, string Level, string? Message);

public sealed record EventLogReport
{
    public string Log { get; init; } = "";
    public string Filter { get; init; } = "";
    public int Matched { get; init; }

    /// <summary>True when more events matched than were read; narrow the filter or the days.</summary>
    public bool Truncated { get; init; }

    /// <summary>Repeats folded together, most frequent first (when grouping).</summary>
    public List<EventGroup> Groups { get; init; } = [];

    /// <summary>Newest first (when not grouping).</summary>
    public List<EventEntry> Events { get; init; } = [];

    public List<string> Notes { get; init; } = [];
}

/// <summary>Reads any Windows event log with filters, the Security log included (it needs administrator rights). Read-only.</summary>
public static class EventLogCollector
{
    public const int MaxRead = 2000;

    /// <summary>Records looked at per query, so a broad search over a busy log stays quick.</summary>
    public const int MaxScan = 20000;

    /// <summary>Characters kept of each event's message.</summary>
    public const int MaxMessage = 2000;

    private static readonly string[] LevelNames = ["critical", "error", "warning", "information", "verbose"];

    public static EventLogReport Query(
        string log = "System",
        string[]? levels = null,
        string? provider = null,
        int[]? ids = null,
        int days = 3,
        string? contains = null,
        int max = 50,
        bool group = true)
    {
        var notes = new List<string>();
        var resolved = ResolveLog(log) ?? throw new ArgumentException($"There's no event log named '{log}'. Common ones: System, Application, Security, Setup, Microsoft-Windows-WLAN-AutoConfig/Operational.");
        days = Math.Clamp(days, 1, 365);
        max = Math.Clamp(max, 1, 1000);
        var xpath = XPath(levels ?? ["critical", "error"], provider, ids, days);

        var read = new List<EventEntry>();
        var matched = 0;
        var scanned = 0;
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(resolved, PathType.LogName, xpath) { ReverseDirection = true });
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    if (++scanned > MaxScan)
                    {
                        notes.Add($"Stopped after the newest {MaxScan} events; narrow the level, source, IDs or days for older ones.");
                        matched++; // marks the result as truncated
                        break;
                    }

                    var message = Message(record);
                    if (contains is not null && (message is null || !message.Contains(contains, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    matched++;
                    if (read.Count < MaxRead)
                        read.Add(new EventEntry(record.TimeCreated ?? DateTime.MinValue, record.ProviderName ?? "", record.Id, LevelName(record.Level), message));
                }
            }
        }
        catch (EventLogException ex)
        {
            notes.Add($"Couldn't read {resolved}: {ex.Message}");
        }
        catch (UnauthorizedAccessException)
        {
            notes.Add($"Reading {resolved} needs administrator rights. Run elevated.");
        }

        var report = new EventLogReport
        {
            Log = resolved,
            Filter = xpath,
            Matched = matched,
            Truncated = matched > read.Count,
            Notes = notes,
        };

        return group
            ? report with { Groups = Group(read).Take(max).ToList() }
            : report with { Events = read.Take(max).ToList() };
    }

    /// <summary>The log's real name, matched without regard to case; null when it doesn't exist.</summary>
    internal static string? ResolveLog(string log)
    {
        try
        {
            return EventLogSession.GlobalSession.GetLogNames().FirstOrDefault(n => n.Equals(log, StringComparison.OrdinalIgnoreCase));
        }
        catch (EventLogException)
        {
            return null;
        }
    }

    /// <summary>Builds the XPath filter. Provider names are quoted safely; levels and IDs are numbers.</summary>
    internal static string XPath(string[] levels, string? provider, int[]? ids, int days)
    {
        var parts = new List<string>();
        var levelNumbers = levels.Select(l => l.Trim().ToLowerInvariant()).Distinct()
            .Select(l => l == "info" ? "information" : l)
            .Select(l => Array.IndexOf(LevelNames, l) + 1)
            .Where(n => n > 0)
            .ToList();
        if (levels.Any(l => l.Equals("all", StringComparison.OrdinalIgnoreCase)))
            levelNumbers.Clear();
        else if (levelNumbers.Count == 0)
            throw new ArgumentException("level takes critical, error, warning, information, verbose or all.");

        if (levelNumbers.Contains(4))
            levelNumbers.Add(0); // some providers log information as level 0
        if (levelNumbers.Count > 0)
            parts.Add("(" + string.Join(" or ", levelNumbers.Distinct().Order().Select(n => $"Level={n}")) + ")");
        if (!string.IsNullOrWhiteSpace(provider))
        {
            if (provider.Contains('\'', StringComparison.Ordinal) && provider.Contains('"', StringComparison.Ordinal))
                throw new ArgumentException("A provider name can't contain both kinds of quote.");
            var quoted = provider.Contains('\'', StringComparison.Ordinal) ? $"\"{provider}\"" : $"'{provider}'";
            parts.Add($"Provider[@Name={quoted}]");
        }

        if (ids is { Length: > 0 })
            parts.Add("(" + string.Join(" or ", ids.Distinct().Select(i => $"EventID={i.ToString(CultureInfo.InvariantCulture)}")) + ")");
        parts.Add($"TimeCreated[timediff(@SystemTime) <= {((long)days * 86_400_000).ToString(CultureInfo.InvariantCulture)}]");
        return $"*[System[{string.Join(" and ", parts)}]]";
    }

    internal static string LevelName(byte? level) => level switch
    {
        1 => "critical",
        2 => "error",
        3 => "warning",
        0 or 4 => "information",
        5 => "verbose",
        _ => "unknown",
    };

    private static string? Message(EventRecord record)
    {
        string? text;
        try
        {
            text = record.FormatDescription();
        }
        catch (EventLogException)
        {
            text = null;
        }

        return Describe(text, string.IsNullOrWhiteSpace(text) ? EventData(record) ?? [] : []);
    }

    /// <summary>The event's named data fields (unnamed ones get their position); null when they can't be read.</summary>
    private static List<(string Name, string Value)>? EventData(EventRecord record)
    {
        try
        {
            return [.. System.Xml.Linq.XDocument.Parse(record.ToXml()).Descendants()
                .Where(e => e.Name.LocalName == "Data")
                .Select((e, i) => ((string?)e.Attribute("Name") ?? $"Value{i + 1}", e.Value))];
        }
        catch (Exception ex) when (ex is EventLogException or System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// What an event says: its formatted message, or, when the provider's message file is missing, its data fields
    /// as name=value pairs. Shortened to <see cref="MaxMessage"/> characters with whitespace folded.
    /// </summary>
    internal static string? Describe(string? formatted, IReadOnlyList<(string Name, string Value)> data)
    {
        string? text;
        if (!string.IsNullOrWhiteSpace(formatted))
        {
            text = formatted;
        }
        else
        {
            var fields = data.Where(d => !string.IsNullOrWhiteSpace(d.Value)).Select(d => $"{d.Name}={d.Value.Trim()}").ToList();
            text = fields.Count == 0 ? null : "(no message text) " + string.Join("; ", fields);
        }

        return text is null ? null : Shorten(text, MaxMessage);
    }

    internal static string Shorten(string text, int length)
    {
        var flat = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = flat.Length > 0;
                continue;
            }

            if (space)
                flat.Append(' ');
            flat.Append(c);
            space = false;
        }

        return flat.Length <= length ? flat.ToString() : flat.ToString(0, length - 1) + "…";
    }

    /// <summary>Folds repeats (same source and event ID) together, most frequent first, keeping the latest message.</summary>
    internal static IEnumerable<EventGroup> Group(IEnumerable<EventEntry> events) =>
        events.GroupBy(e => (e.Provider, e.Id))
            .Select(g => new EventGroup(g.Key.Provider, g.Key.Id, g.First().Level, g.Count(), g.Min(e => e.Time), g.Max(e => e.Time), g.OrderByDescending(e => e.Time).First().Message))
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.Last);
}
