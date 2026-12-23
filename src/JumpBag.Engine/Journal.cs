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

    /// <summary>Whether the change may have left something to put back. A rollback that failed can be tried again.</summary>
    internal static bool CanUndo(string outcome) => outcome is Committed or Interrupted or InterruptedResolved or RollbackFailed;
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
    public List<CapturedState?>? After { get; set; }
    public List<CapturedState>? Replaced { get; set; }
    public List<StepRecord> Steps { get; set; } = [];
    public string Outcome { get; set; } = Outcomes.Applying;
    public string? Error { get; set; }
    public string? UndoOf { get; set; }
    public string? UndoneBy { get; set; }

    /// <summary>Stands in for a change whose record can't be read, so it still blocks others. Never saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Damaged { get; init; }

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

    /// <summary>How long a change waits for the one before it: agents start several at once, and most take seconds.</summary>
    public TimeSpan ChangeWait { get; set; } = TimeSpan.FromSeconds(90);

    public static string DefaultDirectory => JumpBag.Core.Setup.InstallLayout.Journal;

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
        // Entries still in progress, or interrupted and not yet dealt with, carry a marker, so the check
        // for interrupted changes on every run reads only those instead of the whole journal. It's on the disk before
        // the entry, and goes after it: losing power in between never leaves an unfinished change without one.
        System.IO.Directory.CreateDirectory(Directory);
        var marker = MarkerOf(entry.Id);
        var open = IsOpen(entry);
        var made = false;
        if (open && !File.Exists(marker))
        {
            System.IO.Directory.CreateDirectory(OpenDirectory);
            using (var stream = new FileStream(marker, FileMode.Create))
                stream.Flush(flushToDisk: true);
            made = true;
        }

        try
        {
            AtomicFile.Write(PathOf(entry.Id), JsonSerializer.Serialize(entry, Options)); // a crash never leaves half an entry
        }
        catch when (made)
        {
            // The entry never reached the disk (a full disk), so nothing can have changed under it yet.
            // A marker from an earlier save stays: then the change may have happened.
            try
            {
                File.Delete(marker);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The marker blocks changes until someone resolves it. Why the entry wasn't written matters more.
            }

            throw;
        }

        if (!open && File.Exists(marker))
            File.Delete(marker);
    }

    // A command run with exec isn't a transaction: if it's cut short (Ctrl+C, a closed window), there's no saved
    // state to undo or keep, so it doesn't block later changes the way an interrupted action does.
    private static bool IsOpen(JournalEntry entry) =>
        entry.UndoneBy is null && entry.Outcome is Outcomes.Applying or Outcomes.Interrupted && entry.ActionId != Session.ExecRunner.ActionId;

    private string OpenDirectory => Path.Combine(Directory, "open");

    private string MarkerOf(string id) => Path.Combine(OpenDirectory, id);

    /// <summary>The entry, or null when there's none by that id. Throws when there was one and its record can't be read.</summary>
    public JournalEntry? Load(string id)
    {
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        try
        {
            if (File.Exists(PathOf(id)))
                return Parse(PathOf(id));
        }
        catch (JsonException)
        {
            throw Unreadable(); // power lost while it was written, by a version that didn't flush it
        }

        return File.Exists(MarkerOf(id)) ? throw Unreadable() : null;

        EngineException Unreadable() => new(
            $"The record for {id} is damaged or missing, so JumpBag can't tell what it changed or undo it. Check the PC, then run 'jumpbag journal resolve {id}'.");
    }

    /// <summary>
    /// Takes away the marker of a change whose record can't be read, so it blocks nothing any more, and keeps the
    /// damaged file beside the journal. Null when the record reads fine, or there's none.
    /// </summary>
    internal JournalEntry? SetAsideIfDamaged(string id)
    {
        try
        {
            Load(id);
            return null;
        }
        catch (EngineException)
        {
            var kept = "There was no record left to keep.";
            if (File.Exists(PathOf(id)))
            {
                File.Move(PathOf(id), PathOf(id) + ".damaged", overwrite: true);
                kept = $"The damaged record is kept as {id}.json.damaged.";
            }

            File.Delete(MarkerOf(id));
            return new JournalEntry { Id = id, ActionId = "(damaged record)", Outcome = Outcomes.InterruptedResolved, Damaged = true, Error = kept };
        }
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
            return Parse(path);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Other files share the folder, such as BOOT-TRIAL.json; an entry is always saved under its own id.
    private static JournalEntry? Parse(string path) =>
        JsonSerializer.Deserialize<JournalEntry>(AtomicFile.Read(path), Options) is { } entry
            && entry.Id.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase) ? entry : null;

    /// <summary>
    /// Only one change runs at a time. The lock file is held open (and deleted on close) while a change runs;
    /// the operating system releases it if the process dies, so a crash never leaves it stuck.
    /// </summary>
    /// <param name="wait">How long to wait for another holder before giving up. Not at all by default.</param>
    public IDisposable AcquireLock(TimeSpan wait = default)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, "ENGINE.lock");
        var waited = System.Diagnostics.Stopwatch.StartNew();
        System.Diagnostics.Stopwatch? refused = null;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (waited.Elapsed < wait)
            {
                refused = null;
                Thread.Sleep(25);
            }
            catch (IOException)
            {
                throw new EngineException("Another change is in progress. Wait for it to finish, then try again.");
            }
            catch (UnauthorizedAccessException) when ((refused ??= System.Diagnostics.Stopwatch.StartNew()).Elapsed < TimeSpan.FromSeconds(1))
            {
                Thread.Sleep(25); // Windows refuses access for the moment in which it deletes the last holder's file
            }
            catch (UnauthorizedAccessException)
            {
                throw new EngineException($"Windows refuses access to {path}, which JumpBag needs before it changes anything. Check the permissions of that folder.");
            }
        }
    }

    /// <summary>
    /// Call while holding the lock: any entry still "applying" belongs to a process that died mid-change.
    /// Marks those as interrupted and returns every interrupted change that hasn't been undone or resolved.
    /// </summary>
    public List<JournalEntry> MarkInterrupted()
    {
        System.IO.Directory.CreateDirectory(OpenDirectory);
        var entries = System.IO.Directory.GetFiles(OpenDirectory)
            .Select(marker => LoadMarked(Path.GetFileName(marker)))
            .ToList();
        foreach (var entry in entries.Where(e => e.Outcome == Outcomes.Applying))
        {
            entry.Outcome = Outcomes.Interrupted;
            entry.Error ??= $"The process stopped before this change finished. {HowToSettle(entry)}";
            Save(entry);
        }

        // A marker left on a finished entry (power lost before it was deleted, or an exec from before exec stopped
        // counting as open) goes, and blocks nothing.
        foreach (var closed in entries.Where(e => !IsOpen(e)))
            File.Delete(MarkerOf(closed.Id));

        return entries.Where(IsOpen).ToList();
    }

    private JournalEntry LoadMarked(string id)
    {
        try
        {
            return Load(id)!; // never null: its marker is there, so a missing record throws as a damaged one does
        }
        catch (EngineException ex)
        {
            return new JournalEntry { Id = id, ActionId = "(damaged record)", Outcome = Outcomes.Interrupted, Damaged = true, Error = ex.Message };
        }
    }

    /// <summary>What a person can do about an interrupted change. Only ways that work for that kind of entry.</summary>
    public static string HowToSettle(JournalEntry entry)
    {
        if (entry.Damaged)
            return entry.Error!;
        if (entry.Irreversible)
            return $"Check it with 'jumpbag journal {entry.Id}'. It can't be undone, so keep the PC as it is with 'jumpbag journal resolve {entry.Id}'. A checkpoint from before it ('jumpbag checkpoint list') can then put back what that checkpoint covers.";
        var undo = entry switch
        {
            { UndoOf: { } original } => $"run 'jumpbag undo {original}' again to finish it",
            { ActionId: Checkpoints.TimeMachine.RollbackActionId } => $"run 'jumpbag rollback {entry.Parameters.GetValueOrDefault("checkpoint")}' again to finish it, or 'jumpbag rollback {entry.Parameters.GetValueOrDefault("before")}' to go back to how it was before",
            _ => $"undo it with 'jumpbag undo {entry.Id}'",
        };
        return $"Check it with 'jumpbag journal {entry.Id}', then {undo}, or keep the PC as it is with 'jumpbag journal resolve {entry.Id}'.";
    }

    /// <summary>Why nothing else may change while these wait for a person.</summary>
    public static string WhyBlocked(IReadOnlyCollection<JournalEntry> interrupted) =>
        $"{interrupted.Count} earlier change(s) were interrupted, and the user decides about each first. {string.Join(" ", interrupted.Select(e => $"{e.Id} {e.ActionId}: {HowToSettle(e)}"))}";

    /// <summary>Set after a rollback fails. Every new change is blocked until a person clears it; undo still works.</summary>
    public string? SafetyStop =>
        File.Exists(Path.Combine(Directory, SafetyStopFile)) ? AtomicFile.Read(Path.Combine(Directory, SafetyStopFile)) : null;

    public void SetSafetyStop(string reason)
    {
        System.IO.Directory.CreateDirectory(Directory);
        AtomicFile.Write(Path.Combine(Directory, SafetyStopFile), reason);
    }

    public void ClearSafetyStop() => File.Delete(Path.Combine(Directory, SafetyStopFile));

    private string PathOf(string id) => Path.Combine(Directory, id + ".json");
}
