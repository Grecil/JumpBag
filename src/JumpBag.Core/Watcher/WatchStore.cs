using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JumpBag.Core.Watcher;

/// <summary>One event a rule matched, with only the fields rules and explanations use.</summary>
public sealed record WatchEvent
{
    public DateTime Time { get; init; }
    public string Log { get; init; } = "";
    public string Provider { get; init; } = "";
    public int Id { get; init; }
    public long RecordId { get; init; }
    public Dictionary<string, string> Data { get; init; } = [];

    /// <summary>The first line of the event's message, shortened.</summary>
    public string? Message { get; init; }
}

/// <summary>Something a rule noticed, explained in plain words.</summary>
public sealed record Finding
{
    public string Key { get; init; } = "";
    public string Rule { get; init; } = "";
    public string Pack { get; init; } = "";
    public string Title { get; init; } = "";
    public string Severity { get; init; } = "warning";

    /// <summary>When it happened (the event that completed the rule).</summary>
    public DateTime Time { get; init; }

    public string Explanation { get; init; } = "";
    public List<string> Evidence { get; init; } = [];
    public string? Next { get; init; }
}

/// <summary>
/// The watcher's memory: matched events (a month, as JSON lines), findings, and where each log was read
/// up to. Kept small on purpose; it holds what rules need, not copies of the event logs.
/// </summary>
public sealed class WatchStore
{
    public const int KeepDays = 35;
    public const int KeepFindings = 200;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object gate = new();
    private readonly List<WatchEvent> events = [];
    private readonly List<Finding> findings = [];
    private readonly Dictionary<string, long> bookmarks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTime> now;
    private DateTime trimmed;

    public WatchStore(string folder)
        : this(folder, () => DateTime.UtcNow)
    {
    }

    /// <summary>For tests: another clock (UTC).</summary>
    internal WatchStore(string folder, Func<DateTime> now)
    {
        this.now = now;
        trimmed = now();
        Folder = folder;
        Directory.CreateDirectory(folder);
        Load();
    }

    /// <summary>The service's folder: readable by everyone on the PC, written by the service.</summary>
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "JumpBag", "watcher");

    public string Folder { get; }

    private string EventsFile => Path.Combine(Folder, "events.jsonl");

    private string FindingsFile => Path.Combine(Folder, "findings.json");

    private string BookmarksFile => Path.Combine(Folder, "bookmarks.json");

    public IReadOnlyList<WatchEvent> Events
    {
        get
        {
            lock (gate)
                return events.ToList();
        }
    }

    public IReadOnlyList<Finding> Findings
    {
        get
        {
            lock (gate)
                return findings.OrderByDescending(f => f.Time).ToList();
        }
    }

    public long Bookmark(string log)
    {
        lock (gate)
            return bookmarks.GetValueOrDefault(log);
    }

    /// <summary>Adds an event unless it is already stored (by log and record id). Returns false for a repeat.</summary>
    public bool Add(WatchEvent e)
    {
        lock (gate)
        {
            if (e.RecordId > 0 && events.Find(x => x.RecordId == e.RecordId && x.Log.Equals(e.Log, StringComparison.OrdinalIgnoreCase)) is { } stored)
            {
                if (stored.Time == e.Time)
                    return false;

                // Same record id at another time: the log was cleared; drop only the old events that can still collide.
                events.RemoveAll(x => x.RecordId >= e.RecordId && x.Time < e.Time && x.Log.Equals(e.Log, StringComparison.OrdinalIgnoreCase));
                events.Add(e);
                bookmarks[e.Log] = e.RecordId;
                AtomicFile.Write(EventsFile, string.Concat(events.Select(x => JsonSerializer.Serialize(x, Json) + "\n")), Encoding.UTF8);
                AtomicFile.Write(BookmarksFile, JsonSerializer.Serialize(bookmarks, Json), Encoding.UTF8);
                return true;
            }

            if (now() - trimmed >= TimeSpan.FromDays(1))
                Trim(); // the service can run for months
            events.Add(e);
            File.AppendAllText(EventsFile, JsonSerializer.Serialize(e, Json) + "\n", Encoding.UTF8);
            if (e.RecordId > bookmarks.GetValueOrDefault(e.Log))
                bookmarks[e.Log] = e.RecordId;
            AtomicFile.Write(BookmarksFile, JsonSerializer.Serialize(bookmarks, Json), Encoding.UTF8);
            return true;
        }
    }

    /// <summary>Forgets a log's events and bookmark, after the log was cleared and its record ids started over.</summary>
    public void ResetLog(string log)
    {
        lock (gate)
        {
            events.RemoveAll(e => e.Log.Equals(log, StringComparison.OrdinalIgnoreCase));
            bookmarks.Remove(log);
            AtomicFile.Write(EventsFile, string.Concat(events.Select(e => JsonSerializer.Serialize(e, Json) + "\n")), Encoding.UTF8);
            AtomicFile.Write(BookmarksFile, JsonSerializer.Serialize(bookmarks, Json), Encoding.UTF8);
        }
    }

    /// <summary>Adds a finding, or replaces the one with the same key (an explanation that grew).</summary>
    public void Put(Finding finding)
    {
        lock (gate)
        {
            findings.RemoveAll(f => f.Key == finding.Key);
            findings.Add(finding);
            var keep = findings.OrderByDescending(f => f.Time).Take(KeepFindings).ToList();
            findings.Clear();
            findings.AddRange(keep);
            AtomicFile.Write(FindingsFile, JsonSerializer.Serialize(findings.OrderByDescending(f => f.Time), Json), Encoding.UTF8);
        }
    }

    /// <summary>Reads the findings a running service wrote, without loading its events.</summary>
    public static List<Finding> ReadFindings(string folder)
    {
        var file = Path.Combine(folder, "findings.json");
        if (!File.Exists(file))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<Finding>>(AtomicFile.Read(file), Json) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    /// <summary>Forgets what's older than a rule can ask about, in memory and in the file.</summary>
    private void Trim()
    {
        trimmed = now();
        var cutoff = trimmed.AddDays(-KeepDays);
        events.RemoveAll(e => e.Time < cutoff);
        AtomicFile.Write(EventsFile, string.Concat(events.Select(e => JsonSerializer.Serialize(e, Json) + "\n")), Encoding.UTF8);
    }

    private void Load()
    {
        if (File.Exists(EventsFile))
        {
            foreach (var line in File.ReadLines(EventsFile))
            {
                try
                {
                    if (JsonSerializer.Deserialize<WatchEvent>(line, Json) is { } e)
                        events.Add(e);
                }
                catch (JsonException)
                {
                    // A torn last line after a power cut; the event is read again from the log.
                }
            }

            Trim();
        }

        findings.AddRange(ReadFindings(Folder));
        if (File.Exists(BookmarksFile))
        {
            try
            {
                foreach (var (log, id) in JsonSerializer.Deserialize<Dictionary<string, long>>(AtomicFile.Read(BookmarksFile), Json) ?? [])
                    bookmarks[log] = id;
            }
            catch (JsonException)
            {
            }
        }
    }
}
