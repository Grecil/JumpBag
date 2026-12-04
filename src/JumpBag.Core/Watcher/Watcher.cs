using System.Diagnostics.Eventing.Reader;
using System.Xml.Linq;

namespace JumpBag.Core.Watcher;

/// <summary>
/// The watcher: loads the packs' rules, catches up on what the event logs recorded while it wasn't
/// running, then subscribes to the same events. Subscriptions are push notifications from the event log
/// service, so between events nothing runs: no polling, no timers.
/// </summary>
public sealed class Watcher : IDisposable
{
    public const int HistoryDays = 30;

    private static readonly XNamespace EventNs = "http://schemas.microsoft.com/win/2004/08/events/event";
    private readonly List<EventLogWatcher> subscriptions = [];
    private readonly object gate = new();

    public Watcher(string packsRoot, string storeFolder)
    {
        Rules = WatchRule.LoadAll(packsRoot, Problems);
        Store = new WatchStore(storeFolder);
        Engine = new RulesEngine(Rules, Store);
    }

    public List<WatchRule> Rules { get; }

    /// <summary>Rules that were skipped, and logs that couldn't be read or watched.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>A copy of Problems, taken under its lock: once subscribed, event handlers add to it from other threads.</summary>
    public List<string> ProblemsSnapshot()
    {
        lock (Problems)
            return [.. Problems];
    }

    public WatchStore Store { get; }

    public RulesEngine Engine { get; }

    /// <summary>Reads the last month of each rule's events that the store hasn't seen, oldest first, and evaluates them.</summary>
    public List<Finding> CatchUp(int days = HistoryDays)
    {
        // A log whose newest record id is below the bookmark was cleared; its ids started over.
        foreach (var log in Rules.Select(r => r.Events.Log).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var newest = new EventLogReader(new EventLogQuery(log, PathType.LogName) { ReverseDirection = true });
                using var record = newest.ReadEvent();
                if ((record?.RecordId ?? 0) < Store.Bookmark(log))
                    Store.ResetLog(log);
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
            {
                // The loop below reads the same log and reports it.
            }
        }

        var events = new List<WatchEvent>();
        foreach (var rule in Rules)
        {
            var log = rule.Events.Log;
            var after = Store.Bookmark(log);
            try
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, rule.XPath(days)));
                for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
                {
                    using (record)
                    {
                        if ((record.RecordId ?? 0) > after)
                            events.Add(ToWatchEvent(record, log));
                    }
                }
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
            {
                lock (Problems)
                    Problems.Add($"{rule.Id}: the {log} log couldn't be read ({ex.Message.Trim()}).");
            }
        }

        var findings = new List<Finding>();
        lock (gate)
        {
            foreach (var e in events.DistinctBy(e => (e.Log.ToUpperInvariant(), e.RecordId)).OrderBy(e => e.Time).ThenBy(e => e.RecordId))
                findings.AddRange(Engine.Process(e));
        }

        return findings;
    }

    /// <summary>Subscribes to every rule's events. Each new event is stored and evaluated as it arrives.</summary>
    public void Subscribe(Action<Finding> onFinding)
    {
        foreach (var rule in Rules)
        {
            var log = rule.Events.Log;
            try
            {
                var watcher = new EventLogWatcher(new EventLogQuery(log, PathType.LogName, rule.XPath()));
                watcher.EventRecordWritten += (_, args) =>
                {
                    if (args.EventRecord is not { } record)
                        return;
                    using (record)
                    {
                        try
                        {
                            List<Finding> found;
                            lock (gate)
                                found = Engine.Process(ToWatchEvent(record, log));
                            foreach (var finding in found)
                                onFinding(finding);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // An exception here would end the service; one failed save shouldn't.
                            lock (Problems)
                                Problems.Add($"{rule.Id}: an event from the {log} log couldn't be saved ({ex.Message.Trim()}).");
                        }
                    }
                };
                watcher.Enabled = true;
                subscriptions.Add(watcher);
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
            {
                lock (Problems)
                    Problems.Add($"{rule.Id}: the {log} log can't be watched ({ex.Message.Trim()}).");
            }
        }
    }

    public void Dispose()
    {
        foreach (var watcher in subscriptions)
        {
            watcher.Enabled = false;
            watcher.Dispose();
        }

        subscriptions.Clear();
    }

    /// <summary>Keeps the named data fields (short) and the message's first line; nothing else of the event.</summary>
    internal static WatchEvent ToWatchEvent(EventRecord record, string log)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var field in XDocument.Parse(record.ToXml()).Descendants(EventNs + "Data"))
            {
                if (field.Attribute("Name")?.Value is { Length: > 0 } name && data.Count < 48 && !data.ContainsKey(name))
                    data[name] = field.Value.Length > 200 ? field.Value[..200] : field.Value;
            }
        }
        catch (System.Xml.XmlException)
        {
        }

        string? message = null;
        try
        {
            message = record.FormatDescription()?.Split('\n', 2)[0].Trim();
            if (message is { Length: > 160 })
                message = message[..160] + "...";
        }
        catch (EventLogException)
        {
        }

        return new WatchEvent
        {
            Time = (record.TimeCreated ?? DateTime.Now).ToUniversalTime(),
            Log = log,
            Provider = record.ProviderName ?? "",
            Id = record.Id,
            RecordId = record.RecordId ?? 0,
            Data = data,
            Message = message,
        };
    }
}
