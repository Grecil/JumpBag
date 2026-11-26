using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text;
using JumpBag.Core.Safety;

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

/// <summary>Reads any Windows event log with filters. Read-only. The Security log is refused: it records sign-ins and is personal.</summary>
public static class EventLogCollector
{
    public const int MaxRead = 2000;

    /// <summary>Records looked at per query, so a broad search over a busy log stays quick.</summary>
    public const int MaxScan = 20000;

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
        if (log.Equals("Security", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The Security log isn't read: it records who signed in and from where. Use Event Viewer if you need it.");

        var resolved = ResolveLog(log) ?? throw new ArgumentException($"There's no event log named '{log}'. Common ones: System, Application, Setup, Microsoft-Windows-WLAN-AutoConfig/Operational.");
        days = Math.Clamp(days, 1, 90);
        max = Math.Clamp(max, 1, 200);
        var xpath = XPath(levels ?? ["critical", "error"], provider, ids, days);

        var read = new List<EventEntry>();
        var kinds = new Dictionary<(string?, int, byte?), bool>();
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

                    var message = Message(record, kinds);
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
            notes.Add($"Reading {resolved} needs administrator rights.");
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

    private static string? Message(EventRecord record, Dictionary<(string?, int, byte?), bool> kinds)
    {
        // Wi-Fi and network sign-in events name networks and accounts: their text is never formatted, only rebuilt
        // from the fields that don't.
        if (NeverCollect.IsNetworkEventProvider(record.ProviderName))
            return Describe(record.ProviderName, null, EventData(record) ?? []);

        string? text;
        try
        {
            text = record.FormatDescription();
        }
        catch (EventLogException)
        {
            text = null;
        }

        // The event's own data says which parts of its text are a Wi-Fi name, an address or a secret (DHCP writes
        // the network's name, its hex and the adapter's address into the sentence). Every event of a kind (provider,
        // ID, version) has the same fields, so a kind without such fields is parsed once, not for every record.
        var kind = (record.ProviderName, record.Id, record.Version);
        if (!string.IsNullOrWhiteSpace(text) && kinds.TryGetValue(kind, out var hides) && !hides)
            return Describe(record.ProviderName, text, []);

        var data = EventData(record);
        if (data is null)
            return null; // what to hide can't be known, so nothing is shown
        kinds[kind] = data.Any(d => NeverCollect.IsHiddenEventValue(d.Name));
        return Describe(record.ProviderName, text, data);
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
    /// What an event says, through the never-collect policy (see NeverCollect): a Wi-Fi or network sign-in
    /// provider's event is rebuilt from its data without the fields that name a network, a device or an account;
    /// any other message loses the values of its fields named like a Wi-Fi name, an address or a secret, wherever
    /// they appear, and then labelled Wi-Fi names, hardware addresses and tokens. The 'contains' filter sees only
    /// this text, so it can't be used to guess a hidden value.
    /// </summary>
    internal static string? Describe(string? provider, string? formatted, IReadOnlyList<(string Name, string Value)> data)
    {
        string? text;
        if (NeverCollect.IsNetworkEventProvider(provider))
        {
            var fields = data.Where(d => !string.IsNullOrWhiteSpace(d.Value) && !NeverCollect.IsHiddenEventField(d.Name)).Select(d => $"{d.Name}={d.Value.Trim()}").ToList();
            text = "(Wi-Fi network names, device addresses and sign-in accounts not shown) " + string.Join("; ", fields);
            text = NeverCollect.RemoveValues(text, data.Where(d => NeverCollect.IsHiddenEventField(d.Name)).Select(d => d.Value));
        }
        else if (!string.IsNullOrWhiteSpace(formatted))
        {
            text = NeverCollect.RemoveValues(formatted, data.Where(d => NeverCollect.IsHiddenEventValue(d.Name)).Select(d => d.Value));
        }
        else
        {
            // Without the provider's message file, show the raw values instead of nothing.
            var values = data.Where(d => !string.IsNullOrWhiteSpace(d.Value) && !NeverCollect.IsHiddenEventValue(d.Name)).Select(d => d.Value).ToList();
            text = values.Count == 0 ? null : "(no message text) " + string.Join(" | ", values);
        }

        return text is null ? null : Shorten(NeverCollect.RedactMessage(text), 400);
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
