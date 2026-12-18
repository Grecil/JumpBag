using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using JumpBag.Core;
using JumpBag.Core.Insight;

namespace JumpBag.Engine;

public static class Outcomes
{
    public const string Applying = "applying";               // in progress, or interrupted if found later
    public const string Committed = "committed";
    public const string RolledBack = "rolled-back";          // apply or verify failed, and the change was undone
    public const string RollbackFailed = "rollback-failed";  // the change could not be fully undone
    public const string Failed = "failed";                   // an irreversible action failed partway
    public const string Refused = "refused";                 // policy or validation stopped it; nothing changed
    public const string PreconditionFailed = "precondition-failed";
    public const string Undone = "undone";                   // an undo entry that restored the earlier state
    public const string Interrupted = "interrupted";         // the process stopped mid-change (crash, power loss, kill)
    public const string InterruptedResolved = "interrupted-resolved"; // a person reviewed it and chose to keep the state
}

public sealed record StepRecord(DateTimeOffset Time, string Phase, string Name, bool Ok, string Detail);

public sealed record CapturedState(string Provider, JsonNode? Args, JsonNode State);

/// <summary>One change (or refusal) and everything needed to explain and undo it.</summary>
public sealed class JournalEntry
{
    public string Id { get; set; } = "";
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public string ActionId { get; set; } = "";
    public string ActionVersion { get; set; } = "";
    public string Pack { get; set; } = "";
    public string Title { get; set; } = "";
    public string Tier { get; set; } = "";
    public bool Irreversible { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = [];
    public string RequestedBy { get; set; } = "";
    public string? Reason { get; set; }
    public List<CapturedState> Captured { get; set; } = [];
    public List<StepRecord> Steps { get; set; } = [];
    public string Outcome { get; set; } = Outcomes.Applying;
    public string? Error { get; set; }
    public string? UndoOf { get; set; }
    public string? UndoneBy { get; set; }

    public void Record(string phase, string name, bool ok, string detail) =>
        Steps.Add(new StepRecord(DateTimeOffset.Now, phase, name, ok, detail));
}

/// <summary>
/// Journal entries are JSON files, one per change, written before the change is applied
/// so that an interrupted change can still be found and undone.
/// </summary>
public sealed class Journal(string directory)
{
    private const string SafetyStopFile = "SAFETY-STOP";

    private static readonly JsonSerializerOptions Options = new(InsightJson.Options) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };

    public string Directory { get; } = directory;

    public static string DefaultDirectory =>
        Environment.GetEnvironmentVariable("JUMPBAG_JOURNAL") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "journal");

    public JournalEntry Create(CatalogAction action)
    {
        var now = DateTimeOffset.Now;
        return new JournalEntry
        {
            Id = string.Create(CultureInfo.InvariantCulture, $"{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}"),
            Started = now,
            ActionId = action.Id,
            ActionVersion = action.Manifest.Version,
            Pack = action.PackName,
            Title = action.Manifest.Title,
            Tier = action.Manifest.Tier,
            Irreversible = action.Manifest.Irreversible,
        };
    }

    public void Save(JournalEntry entry)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = PathOf(entry.Id);
        AtomicFile.Write(path, JsonSerializer.Serialize(entry, Options)); // a crash never leaves half an entry

        // Entries still in progress, or interrupted and not yet dealt with, carry a marker, so the check
        // for interrupted changes on every run reads only those instead of the whole journal.
        var marker = MarkerOf(entry.Id);
        if (IsOpen(entry))
        {
            System.IO.Directory.CreateDirectory(OpenDirectory);
            File.WriteAllText(marker, "");
        }
        else if (File.Exists(marker))
        {
            File.Delete(marker);
        }
    }

    // A command run with exec isn't a transaction: if it's cut short (Ctrl+C, a closed window), there's no saved
    // state to undo or keep, so it doesn't block later changes the way an interrupted action does.
    private static bool IsOpen(JournalEntry entry) =>
        entry.UndoneBy is null && entry.Outcome is Outcomes.Applying or Outcomes.Interrupted && entry.ActionId != Session.ExecRunner.ActionId;

    private string OpenDirectory => Path.Combine(Directory, "open");

    private string MarkerOf(string id) => Path.Combine(OpenDirectory, id);

    public JournalEntry? Load(string id)
    {
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        var path = PathOf(id);
        return File.Exists(path) ? JsonSerializer.Deserialize<JournalEntry>(AtomicFile.Read(path), Options) : null;
    }

    /// <summary>
    /// Newest first, by when each change started. Ids carry the local time, which jumps when the time zone
    /// changes or daylight saving ends, so they aren't used for the order.
    /// </summary>
    public List<JournalEntry> List(int max = 50)
    {
        if (!System.IO.Directory.Exists(Directory) || max <= 0)
            return [];

        // Every entry is written when it starts, so its file's last write is never earlier than its start.
        // Reading files newest-written first, once max entries are in hand, a file written before the
        // oldest of them can't belong: the rest are skipped unread.
        var best = new List<JournalEntry>();
        foreach (var file in new DirectoryInfo(Directory).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (best.Count >= max && file.LastWriteTimeUtc < best[^1].Started.UtcDateTime.AddSeconds(-2))
                break;
            if (Read(file.FullName) is not { } entry)
                continue;
            best.Add(entry);
            // Sorted only once full, so the check above sees the oldest kept entry; a whole-journal list sorts once.
            if (best.Count >= max)
                best = Newest(best, max);
        }

        return Newest(best, max);
    }

    private static List<JournalEntry> Newest(IEnumerable<JournalEntry> entries, int max) =>
        entries.OrderByDescending(e => e.Started).ThenByDescending(e => e.Id, StringComparer.Ordinal).Take(max).ToList();

    /// <summary>Entries that started after <paramref name="started"/>, read without opening older files.</summary>
    public List<JournalEntry> Since(DateTimeOffset started)
    {
        if (!System.IO.Directory.Exists(Directory))
            return [];
        return new DirectoryInfo(Directory).GetFiles("*.json")
            .Where(f => f.LastWriteTimeUtc >= started.UtcDateTime.AddSeconds(-2))
            .Select(f => Read(f.FullName))
            .OfType<JournalEntry>()
            .Where(e => e.Started > started)
            .OrderBy(e => e.Started)
            .ToList();
    }

    private static JournalEntry? Read(string path)
    {
        try
        {
            // Other files share the folder, such as BOOT-TRIAL.json; an entry is always saved under its own id.
            return JsonSerializer.Deserialize<JournalEntry>(AtomicFile.Read(path), Options) is { } entry
                && entry.Id == Path.GetFileNameWithoutExtension(path) ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Only one change runs at a time. The lock file is held open (and deleted on close) while a change runs;
    /// the operating system releases it if the process dies, so a crash never leaves it stuck.
    /// </summary>
    public IDisposable AcquireLock()
    {
        System.IO.Directory.CreateDirectory(Directory);
        try
        {
            return new FileStream(Path.Combine(Directory, "ENGINE.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new EngineException("Another change is in progress. Wait for it to finish, then try again.");
        }
    }

    /// <summary>
    /// Call while holding the lock: any entry still "applying" belongs to a process that died mid-change.
    /// Marks those as interrupted and returns every interrupted change that hasn't been undone or resolved.
    /// </summary>
    public List<JournalEntry> MarkInterrupted()
    {
        // Journals from before the markers existed are scanned once, which writes the markers.
        if (!System.IO.Directory.Exists(OpenDirectory))
        {
            System.IO.Directory.CreateDirectory(OpenDirectory);
            foreach (var old in List(int.MaxValue).Where(IsOpen))
                Save(old);
        }

        var entries = System.IO.Directory.GetFiles(OpenDirectory)
            .Select(marker => Load(Path.GetFileName(marker)))
            .OfType<JournalEntry>()
            .ToList();
        foreach (var entry in entries.Where(e => e.Outcome == Outcomes.Applying))
        {
            entry.Outcome = Outcomes.Interrupted;
            entry.Error ??= $"The process stopped before this change finished. Check it with 'jumpbag journal {entry.Id}', then undo it with 'jumpbag undo {entry.Id}', or keep it with 'jumpbag journal resolve {entry.Id}'.";
            Save(entry);
        }

        // An exec entry left from before exec stopped counting as open: its marker goes, and it blocks nothing.
        foreach (var exec in entries.Where(e => e.ActionId == Session.ExecRunner.ActionId))
            File.Delete(MarkerOf(exec.Id));

        return entries.Where(e => e.Outcome == Outcomes.Interrupted && e.UndoneBy is null && e.ActionId != Session.ExecRunner.ActionId).ToList();
    }

    /// <summary>Set after a rollback fails. Auto actions are blocked until a person clears it.</summary>
    public string? SafetyStop =>
        File.Exists(Path.Combine(Directory, SafetyStopFile)) ? File.ReadAllText(Path.Combine(Directory, SafetyStopFile)) : null;

    public void SetSafetyStop(string reason)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path.Combine(Directory, SafetyStopFile), reason);
    }

    public void ClearSafetyStop() => File.Delete(Path.Combine(Directory, SafetyStopFile));

    private string PathOf(string id) => Path.Combine(Directory, id + ".json");
}
