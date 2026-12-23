using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text.Json;

namespace JumpBag.Engine.Checkpoints;

internal sealed record SavedFile(string Path, string Sha256, long Size, string? Blob);

internal sealed class FilesSnapshot
{
    /// <summary>The files and folders asked for, and whether each existed.</summary>
    public List<SavedRoot> Roots { get; set; } = [];
    public List<SavedFile> Files { get; set; } = [];

    /// <summary>Folders that couldn't be listed: nothing is known about what they hold, so diff and rollback leave it out.</summary>
    public List<string> Unreadable { get; set; } = [];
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
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // the paths asked for can overlap
        foreach (var path in info.Files.Where(r => r.Length > 0).Select(Path.GetFullPath).Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (root, files) = List(path, snapshot.Unreadable);
            snapshot.Roots.Add(root);
            if (info.Kind == CheckpointKinds.Capture && !root.Exists && !snapshot.Unreadable.Contains(path))
                notes.Add($"files: {path} isn't there now. If it appears later, rollback moves it into the checkpoint's folder.");
            foreach (var file in files.Where(seen.Add))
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
                        notes.Add($"files: {file} couldn't be copied ({ex.Message}). It's listed, so rollback leaves it alone.");
                    }
                }

                snapshot.Files.Add(new SavedFile(file, "", Math.Max(size, 0), null));
                uncopied++;
            }
        }

        if (uncopied > 0)
            notes.Add($"files: {uncopied} file(s) past the limit ({MaxFiles} files, {MaxBytes / 1024 / 1024} MB) or locked are listed without a copy. Rollback can't put their content back, and leaves them alone.");
        NoteUnreadable(snapshot.Unreadable, notes);
        File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(snapshot, CheckpointStore.Json));
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        if (Load(folder) is not { } old)
            return [];
        // Grouped, because an earlier JumpBag listed a file twice when the paths asked for overlapped.
        var before = old.Files.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.MaxBy(f => f.Blob is not null)!, StringComparer.OrdinalIgnoreCase);
        var unreadable = old.Unreadable.ToList();
        var changes = new List<Change>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in old.Roots)
        {
            foreach (var file in List(root.Path, unreadable).Files.Where(seen.Add))
            {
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

        foreach (var saved in before.Values.Where(f => !seen.Contains(f.Path)))
            changes.Add(Make("removed", saved.Path, Size(saved), null, new FileChange(saved.Path, saved, null)));
        changes.RemoveAll(c => unreadable.Any(dir => (c.Item + '\\').StartsWith(Path.TrimEndingDirectorySeparator(dir) + '\\', StringComparison.OrdinalIgnoreCase)));
        NoteUnreadable(unreadable, notes);
        return changes;
    }

    private static void NoteUnreadable(List<string> folders, List<string> notes)
    {
        if (folders.Count > 0)
            notes.Add($"files: {folders.Count} folder(s) couldn't be listed, so what they hold is left out: {string.Join(", ", folders.Distinct(StringComparer.OrdinalIgnoreCase).Take(3))}{(folders.Count > 3 ? " and others" : "")}.");
    }

    private static FilesSnapshot? Load(string folder)
    {
        var path = Path.Combine(folder, FileName);
        return File.Exists(path) ? JsonSerializer.Deserialize<FilesSnapshot>(File.ReadAllText(path), CheckpointStore.Json) : null;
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

    /// <summary>
    /// Where rollback moves what it takes away and has no copy of: a file added since, or a newer version. It's in the
    /// checkpoint's own folder, never deleted.
    /// </summary>
    internal const string SetAsideFolder = "set-aside";

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        // Of the files as they are now. There's none of a locked file or one past the limits, and one saved since doesn't match.
        var copies = (log.Before is { } before ? Load(before) : null)?.Files.Where(f => f.Blob is not null).Select(f => (f.Path.ToUpperInvariant(), f.Sha256)).ToHashSet() ?? [];
        var moved = 0;
        foreach (var change in changes)
        {
            var file = (FileChange)change.Key!;
            FileAttributes? attributes = null;
            string? aside = null;
            try
            {
                if (File.Exists(file.Path))
                {
                    attributes = File.GetAttributes(file.Path);
                    File.SetAttributes(file.Path, FileAttributes.Normal); // a read-only or hidden file can't be overwritten
                    // Moved, not deleted or overwritten, unless there's a copy of it: it may be someone's work. A link always
                    // is: writing to it would overwrite the file that it leads to.
                    if (file.Old is null || new FileInfo(file.Path).LinkTarget is not null || !copies.Contains((file.Path.ToUpperInvariant(), HashOf(file.Path))))
                        aside = MoveAside(folder, file.Path);
                }

                if (file.Old is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
                    File.Copy(Path.Combine(folder, BlobFolder, file.Old.Blob!), file.Path, overwrite: true);
                    if (attributes is { } kept)
                        File.SetAttributes(file.Path, kept); // Group Policy's files are hidden
                }

                if (aside is not null && RemoveLink(aside, file.Path) is { } target)
                {
                    log.Record(change, true, $"{(file.Old is null ? "" : "content put back; ")}the link to {target} was removed. What it leads to wasn't touched");
                    continue;
                }

                if (aside is not null)
                {
                    moved++;
                    TakeFolderPermissions(aside, log);
                }

                log.Record(change, true, file.Old is null ? $"moved to {aside}" : $"content put back{(aside is null ? "" : $"; the newer version is now {aside}")}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Record(change, false, PutNewerBack(file.Path, aside, attributes) ? ex.Message : $"{ex.Message} The newer version is now {aside}.");
            }
        }

        if (moved > 0)
            log.Notes.Add($"files: {moved} file(s) that were added or changed since the checkpoint were moved, not deleted, to {Path.Combine(folder, SetAsideFolder)}.");
    }

    private static string MoveAside(string folder, string path)
    {
        var aside = Path.Combine(folder, SetAsideFolder, $"{Guid.NewGuid():N}-{Path.GetFileName(path)}");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        File.Move(path, aside);
        return aside;
    }

    /// <summary>
    /// Deletes a link that was set aside, and returns where it led from <paramref name="original"/>. Null when it isn't a
    /// link, or can't be deleted. It holds no content of its own, and one left in the checkpoints folder is followed when
    /// JumpBag checks who else can change that folder: a target someone else can change, or none, stops every elevated command.
    /// </summary>
    private static string? RemoveLink(string aside, string original)
    {
        try
        {
            if (new FileInfo(aside).LinkTarget is not { } link)
                return null;
            var target = Path.GetFullPath(link, Path.GetDirectoryName(original)!);
            File.Delete(aside);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces a file that was set aside with a copy of itself. A moved file keeps its own permissions and owner, and one
    /// that another account can change makes JumpBag refuse every later elevated command. A new file gets the folder's.
    /// When that fails, the file stays as it is: it's the only copy of the newer version.
    /// </summary>
    private static void TakeFolderPermissions(string aside, RestoreLog log)
    {
        var copy = aside + ".copy";
        try
        {
            File.Copy(aside, copy);
            File.Move(copy, aside, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Notes.Add($"files: {aside} keeps the permissions it had ({ex.Message.TrimEnd('.')}). If another account can change it, JumpBag won't run with administrator rights until you move the file.");
            try
            {
                File.Delete(copy);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
                // A second copy of the newer version, beside the first.
            }
        }
    }

    /// <summary>After a failure: the file as it was before rollback touched it. False when it stays where it was moved to.</summary>
    private static bool PutNewerBack(string path, string? aside, FileAttributes? attributes)
    {
        try
        {
            if (aside is not null)
                File.Move(aside, path, overwrite: true); // over a half-written old version
            if (attributes is { } kept)
                File.SetAttributes(path, kept);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return aside is null;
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

    /// <summary>A file, or every file under a folder. Adds each folder that couldn't be listed to <paramref name="unreadable"/>.</summary>
    private static (SavedRoot Root, List<string> Files) List(string path, List<string> unreadable)
    {
        try
        {
            if (!File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                return (new SavedRoot(path, true, false), [path]);
            var files = new List<string>();
            using var lister = new Lister(path, unreadable);
            while (lister.MoveNext())
                files.Add(lister.Current);
            return (new SavedRoot(path, true, true), files);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (new SavedRoot(path, false, false), []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            unreadable.Add(path);
            return (new SavedRoot(path, true, false), []);
        }
    }

    /// <summary>Every file under a folder, as Directory.EnumerateFiles lists them, but it says which folders it couldn't open.</summary>
    private sealed class Lister(string root, List<string> unreadable)
        : FileSystemEnumerator<string>(root, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
    {
        private string opening = root;

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry) => !entry.IsDirectory;

        protected override string TransformEntry(ref FileSystemEntry entry) => entry.ToFullPath();

        // Asked right before the subfolder is opened.
        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            opening = entry.ToFullPath();
            return true;
        }

        protected override bool ContinueOnError(int error)
        {
            unreadable.Add(opening);
            return true;
        }
    }

    private static string HashOf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
