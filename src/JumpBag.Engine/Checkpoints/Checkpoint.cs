using System.Globalization;
using System.IO.Compression;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using JumpBag.Core;
using JumpBag.Core.Safety;

namespace JumpBag.Engine.Checkpoints;

public static class CheckpointKinds
{
    public const string Checkpoint = "checkpoint";          // jumpbag checkpoint: every area
    public const string Capture = "capture";                // jumpbag capture: the items named
    public const string BeforeRollback = "before-rollback"; // taken by jumpbag rollback, so a rollback can be rolled back
}

/// <summary>What a checkpoint saved, and where from. The saved state itself is in files beside it.</summary>
public sealed class CheckpointInfo
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string Kind { get; set; } = CheckpointKinds.Checkpoint;
    public DateTimeOffset Created { get; set; }
    public bool Elevated { get; set; }
    public string UserSid { get; set; } = "";
    public string Computer { get; set; } = "";

    /// <summary>The Windows build and update it was taken on (26300.9974). Null in the checkpoints of an earlier JumpBag.</summary>
    public string? WindowsBuild { get; set; }

    public List<string> Areas { get; set; } = [];

    /// <summary>Registry keys saved with everything under them.</summary>
    public List<string> RegistryRoots { get; set; } = [];

    /// <summary>Files and folders saved.</summary>
    public List<string> Files { get; set; } = [];

    /// <summary>Scheduled task paths or folders saved; empty for all of them.</summary>
    public List<string> Tasks { get; set; } = [];

    public List<string> Notes { get; set; } = [];
    public long Bytes { get; set; }
    public string? RestorePoint { get; set; }

    /// <summary>For a before-rollback checkpoint: the checkpoint the rollback went back to.</summary>
    public string? RollbackTo { get; set; }

    public string Label => Name is null ? Id : $"{Id} \"{Name}\"";
}

/// <summary>One difference between a checkpoint and now.</summary>
public sealed class Change
{
    /// <summary>What it is about, for grouping and --area: registry, services, firewall, power, environment, startup, policies, network, drivers, tasks, files, boot, features, apps, defender.</summary>
    public string Area { get; init; } = "";
    public string Item { get; init; } = "";

    /// <summary>added, removed or changed since the checkpoint.</summary>
    public string What { get; init; } = "";
    public string? Before { get; init; }
    public string? After { get; init; }

    /// <summary>The JumpBag action that made it, when the journal shows one; otherwise null (a shell, an installer, Windows).</summary>
    public string? By { get; set; }

    /// <summary>Why rollback can't, or doesn't, put this back; null when it can.</summary>
    public string? CantPutBack { get; init; }

    public bool NeedsAdmin { get; init; }
    public Hazard? Hazard { get; set; }

    /// <summary>Area-specific details rollback uses.</summary>
    [JsonIgnore]
    internal object? Key { get; init; }

    /// <summary>The saved area this came from, which puts it back.</summary>
    [JsonIgnore]
    internal string Source { get; set; } = "";

    public override string ToString() => What switch
    {
        "changed" => $"changed  {Item}: {Before} -> {After}",
        "added" => $"added    {Item}{(After is null ? "" : $": {After}")}",
        _ => $"removed  {Item}{(Before is null ? "" : $" (was {Before})")}",
    };
}

/// <summary>One saved area: what it captures, how it differs from now, and how it puts things back.</summary>
internal interface ICheckpointArea
{
    string Name { get; }

    void Capture(CheckpointInfo info, string folder, List<string> notes);

    List<Change> Diff(CheckpointInfo info, string folder, List<string> notes);

    /// <summary>Puts back the changes given (all from this area's Diff), recording each one.</summary>
    void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log);
}

/// <summary>What rollback did with each change.</summary>
public sealed class RestoreLog
{
    /// <summary>The folder of the checkpoint taken just before this rollback, with what it's about to replace.</summary>
    public string? Before { get; init; }

    public List<(Change Change, bool Ok, string Detail)> Results { get; } = [];

    public void Record(Change change, bool ok, string detail) => Results.Add((change, ok, detail));

    /// <summary>What the person should know about the rollback as a whole, shown once after it.</summary>
    public List<string> Notes { get; } = [];
}

/// <summary>Checkpoints on disk: a folder each, newest kept, oldest pruned.</summary>
public sealed class CheckpointStore(string directory)
{
    public const int Keep = 20;

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Directory { get; } = directory;

    public static string DefaultDirectory =>
        Environment.GetEnvironmentVariable("JUMPBAG_CHECKPOINTS") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "checkpoints");

    public string FolderOf(string id) => Path.Combine(Directory, id);

    internal string NewId()
    {
        var now = DateTimeOffset.Now;
        return string.Create(CultureInfo.InvariantCulture, $"{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
    }

    public void Save(CheckpointInfo info)
    {
        var folder = FolderOf(info.Id);
        System.IO.Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "checkpoint.json");
        AtomicFile.Write(path, JsonSerializer.Serialize(info, Json));
    }

    /// <summary>
    /// Newest first. A folder without checkpoint.json (one still being written, or broken) is skipped, and so is a
    /// record that names another folder: a checkpoint is always saved under its own id.
    /// </summary>
    public List<CheckpointInfo> List()
    {
        if (!System.IO.Directory.Exists(Directory))
            return [];
        return System.IO.Directory.GetDirectories(Directory)
            .Select(Read)
            .OfType<CheckpointInfo>()
            .OrderByDescending(c => c.Created)
            .ToList();
    }

    /// <summary>
    /// By id, unique id prefix or name (the newest with that name). Null for the newest full checkpoint.
    /// </summary>
    public CheckpointInfo? Find(string? reference)
    {
        var all = List();
        if (reference is null)
            return all.FirstOrDefault(c => c.Kind == CheckpointKinds.Checkpoint);

        if (all.FirstOrDefault(c => c.Id.Equals(reference, StringComparison.OrdinalIgnoreCase)) is { } exact)
            return exact;
        if (all.FirstOrDefault(c => reference.Equals(c.Name, StringComparison.OrdinalIgnoreCase)) is { } named)
            return named;
        var prefixed = all.Where(c => c.Id.StartsWith(reference, StringComparison.OrdinalIgnoreCase)).ToList();
        return prefixed.Count == 1 ? prefixed[0] : null;
    }

    /// <summary>False when the store has no such folder. An id that Windows reads as another folder ("..", "", "... ") isn't one.</summary>
    public bool Delete(string id)
    {
        var folder = FolderOf(id);
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(Path.GetFullPath(folder)) != id || !System.IO.Directory.Exists(folder))
            return false;
        System.IO.Directory.Delete(folder, recursive: true);
        return true;
    }

    /// <summary>
    /// Keeps the newest <see cref="Keep"/> full checkpoints, and separately the newest <see cref="Keep"/> captures and
    /// before-rollback ones, so a busy session of captures doesn't push out the baseline. A checkpoint holding files
    /// a rollback set aside is never deleted: those may be someone's only copy. Returns the ids deleted.
    /// </summary>
    public List<string> Prune(int keep = Keep, string? spare = null)
    {
        var deleted = new List<string>();
        var all = List();
        var old = all.Where(c => c.Kind == CheckpointKinds.Checkpoint).Skip(keep)
            .Concat(all.Where(c => c.Kind != CheckpointKinds.Checkpoint).Skip(keep))
            .Where(c => c.Id != spare && !HoldsSetAside(c.Id));
        foreach (var checkpoint in old)
        {
            try
            {
                if (Delete(checkpoint.Id))
                    deleted.Add(checkpoint.Id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return deleted;
    }

    /// <summary>Whether a rollback moved files added since into this checkpoint's folder.</summary>
    public bool HoldsSetAside(string id)
    {
        var folder = Path.Combine(FolderOf(id), FilesArea.SetAsideFolder);
        return System.IO.Directory.Exists(folder) && System.IO.Directory.EnumerateFileSystemEntries(folder).Any();
    }

    private static CheckpointInfo? Read(string folder)
    {
        var path = Path.Combine(folder, "checkpoint.json");
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<CheckpointInfo>(AtomicFile.Read(path), Json) is { } info
                && Path.GetFileName(folder).Equals(info.Id, StringComparison.OrdinalIgnoreCase) ? info : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    internal static void WriteGzip<T>(string path, T value)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        JsonSerializer.Serialize(gzip, value, Json);
    }

    internal static T? ReadGzip<T>(string path)
    {
        if (!File.Exists(path))
            return default;
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<T>(gzip, Json);
    }

    internal static string CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? "";
    }
}
