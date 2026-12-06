using System.Security.Cryptography;

namespace JumpBag.Engine.Checkpoints;

internal sealed record SavedFile(string Path, string Sha256, long Size, string? Blob);

internal sealed class FilesSnapshot
{
    /// <summary>The files and folders asked for, and whether each existed.</summary>
    public List<SavedRoot> Roots { get; set; } = [];
    public List<SavedFile> Files { get; set; } = [];
}

internal sealed record SavedRoot(string Path, bool Exists, bool IsFolder);

internal sealed record FileChange(string Path, SavedFile? Old, SavedFile? New);

/// <summary>
/// Files tinkering edits: the hosts file, .wslconfig, the Startup folders and local Group Policy
/// (System32\GroupPolicy) by default, and any file or folder passed to capture. Group Policy's Registry.pol files
/// are there because tools that write them (LGPO.exe) would otherwise get their policies re-applied by Windows at
/// the next policy refresh, after rollback put the registry back. Each file's content is copied, so rollback can
/// write it back or set aside one added since.
/// </summary>
internal sealed class FilesArea : ICheckpointArea
{
    public string Name => "files";

    private const string FileName = "files.json";
    private const string BlobFolder = "files";
    private const int MaxFiles = 2000;
    private const long MaxBytes = 200L * 1024 * 1024;

    public static IReadOnlyList<string> DefaultFiles =>
    [
        Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig"),
        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
        Path.Combine(Environment.SystemDirectory, "GroupPolicy"),
    ];

    /// <summary>
    /// Every file under each root is listed, whatever happens: a file past the size limit, or one that couldn't be
    /// copied, is still recorded (without a copy), so diff never mistakes it for one added since and rollback never
    /// removes it. Only files with a copy are compared by content.
    /// </summary>
    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        var snapshot = new FilesSnapshot();
        var blobs = Path.Combine(folder, BlobFolder);
        long total = 0;
        var copied = 0;
        var uncopied = 0;
        foreach (var root in info.Files.Where(r => r.Length > 0))
        {
            var isFolder = Directory.Exists(root);
            snapshot.Roots.Add(new SavedRoot(root, isFolder || File.Exists(root), isFolder));
            foreach (var file in Enumerate(root, notes))
            {
                long size;
                try
                {
                    size = new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    size = -1;
                }

                if (copied < MaxFiles && size >= 0 && total + size <= MaxBytes)
                {
                    try
                    {
                        Directory.CreateDirectory(blobs);
                        var blob = $"{snapshot.Files.Count:D6}";
                        var hash = CopyAndHash(file, Path.Combine(blobs, blob));
                        snapshot.Files.Add(new SavedFile(file, hash, size, blob));
                        total += size;
                        copied++;
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        notes.Add($"files: {file} couldn't be copied ({ex.Message}); it's listed, so rollback leaves it alone.");
                    }
                }

                snapshot.Files.Add(new SavedFile(file, "", Math.Max(size, 0), null));
                uncopied++;
            }
        }

        if (uncopied > 0)
            notes.Add($"files: {uncopied} file(s) past the limit ({MaxFiles} files, {MaxBytes / 1024 / 1024} MB) or locked are listed without a copy: rollback can't put their content back, and leaves them alone.");
        File.WriteAllText(Path.Combine(folder, FileName), System.Text.Json.JsonSerializer.Serialize(snapshot, CheckpointStore.Json));
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        var path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
            return [];
        var old = System.Text.Json.JsonSerializer.Deserialize<FilesSnapshot>(File.ReadAllText(path), CheckpointStore.Json)!;
        var before = old.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var changes = new List<Change>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in old.Roots)
        {
            foreach (var file in Enumerate(root.Path, notes))
            {
                seen.Add(file);
                before.TryGetValue(file, out var saved);
                if (saved is { Blob: null })
                    continue; // listed without a copy: there's nothing to compare it with
                string hash;
                try
                {
                    hash = HashOf(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var current = new SavedFile(file, hash, new FileInfo(file).Length, null);
                if (saved is null)
                    changes.Add(Make("added", file, null, Size(current), new FileChange(file, null, current)));
                else if (saved.Sha256 != hash)
                    changes.Add(Make("changed", file, Size(saved), Size(current), new FileChange(file, saved, current)));
            }
        }

        foreach (var saved in old.Files.Where(f => !seen.Contains(f.Path)))
            changes.Add(Make("removed", saved.Path, Size(saved), null, new FileChange(saved.Path, saved, null)));
        return changes;
    }

    private static Change Make(string what, string path, string? before, string? after, FileChange key) => new()
    {
        Area = "files",
        Item = path,
        What = what,
        Before = before,
        After = after,
        NeedsAdmin = !path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\", StringComparison.OrdinalIgnoreCase),
        CantPutBack = what != "added" && key.Old?.Blob is null ? "its content wasn't saved (past the size limit, or locked)" : null,
        Key = key,
    };

    private static string Size(SavedFile file) => file.Sha256.Length == 0 ? $"{file.Size:N0} bytes" : $"{file.Size:N0} bytes, sha256 {file.Sha256[..12]}";

    /// <summary>Where rollback moves a file added since: into the checkpoint's own folder, never deleted.</summary>
    internal const string SetAsideFolder = "set-aside";

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        foreach (var change in changes)
        {
            var file = (FileChange)change.Key!;
            try
            {
                if (file.Old is null)
                {
                    // Moved, not deleted: a file added since may be someone's work, and the before-rollback copy can
                    // be missing (a locked or large file). It stays in the checkpoint's folder until that's pruned.
                    var aside = Path.Combine(folder, SetAsideFolder, $"{Guid.NewGuid():N}-{Path.GetFileName(file.Path)}");
                    Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                    File.SetAttributes(file.Path, FileAttributes.Normal);
                    File.Move(file.Path, aside);
                    log.Record(change, true, $"moved to {aside}");
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
                    // Cleared so a read-only or hidden file can be overwritten, then set again (Group Policy's are hidden).
                    var attributes = File.Exists(file.Path) ? File.GetAttributes(file.Path) : (FileAttributes?)null;
                    if (attributes is not null)
                        File.SetAttributes(file.Path, FileAttributes.Normal);
                    File.Copy(Path.Combine(folder, BlobFolder, file.Old.Blob!), file.Path, overwrite: true);
                    if (attributes is { } kept)
                        File.SetAttributes(file.Path, kept);
                    log.Record(change, true, "content put back");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Record(change, false, ex.Message);
            }
        }
    }

    /// <summary>Copies a file another program may have open for writing, and returns the copy's SHA-256.</summary>
    private static string CopyAndHash(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using (var output = File.Create(target))
            input.CopyTo(output);
        return HashOf(target);
    }

    /// <summary>A file, or every file under a folder.</summary>
    private static IEnumerable<string> Enumerate(string root, List<string> notes)
    {
        if (File.Exists(root))
            return [Path.GetFullPath(root)];
        if (!Directory.Exists(root))
            return [];
        try
        {
            return Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"files: {root} couldn't be listed ({ex.Message}).");
            return [];
        }
    }

    private static string HashOf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
