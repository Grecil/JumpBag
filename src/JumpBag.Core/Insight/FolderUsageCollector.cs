using System.Runtime.InteropServices;
using System.Security;

namespace JumpBag.Core.Insight;

/// <summary>A folder or file in a hotspot, by size.</summary>
public sealed record FolderEntry(string Name, long Bytes, string Size, bool Folder);

/// <summary>
/// Where space sits: a folder holding at least 1% of what was scanned with no subfolder that does, or a folder that
/// isn't broken down. Breakdown: files (its own files hold most of it), folders (smaller subfolders do; ask for its
/// path to see them), or none (not broken down; Detail says why). Rest: only what's left besides the hotspots
/// inside it. Leftover: why it looks left by an uninstalled app. Inside: caches and Windows' notable places in it.
/// </summary>
public sealed record Hotspot(
    string Path, string Label, string Detail, long Bytes, string Size, long Files, DateTime? LastChange,
    string Breakdown, bool Rest, string? Leftover, List<FolderEntry> Largest, List<SizedLocation>? Inside);

/// <summary>A large file, labeled by its folder, with its hidden, system, compressed or sparse attributes.</summary>
public sealed record FoundFile(string Path, long Bytes, string Size, DateTime LastWrite, string Label, List<string>? Flags, string? Hint);

public sealed record FolderUsageReport
{
    public required string Path { get; init; }
    public string Label { get; init; } = "";
    public string Detail { get; init; } = "";
    public long Bytes { get; init; }
    public string Size { get; init; } = "";
    public long Files { get; init; }

    /// <summary>Why the folder (or the one it's in, whose total this is) isn't broken down.</summary>
    public string? NotBrokenDown { get; init; }

    public List<Hotspot> Hotspots { get; init; } = [];
    public List<FoundFile> LargestFiles { get; init; } = [];

    /// <summary>Junctions and symbolic links: listed, never followed, so nothing is counted twice.</summary>
    public List<string> Links { get; init; } = [];

    public double ScanSeconds { get; init; }
    public bool Partial { get; init; }
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// The disk drill-down: one scan of a folder (the system drive by default), every file counted, hidden and system
/// ones included, then the hotspots where the space sits. Folders that are Windows' own, caches, rebuildable or a
/// repository's history are totals, never broken down; an app's folder is a total unless asked for directly.
/// </summary>
public static class FolderUsageCollector
{
    private const int MaxHotspots = 20;
    private const int LargestPerFolder = 5;
    private const long KeepBytes = 1L << 20; // smaller folders can't be hotspots, so their structure isn't kept
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(90);

    private const FileAttributes NotOnDisk = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    private static readonly EnumerationOptions Flat = new() { AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };

    private sealed class Node(string path, FolderKind kind)
    {
        public string Path { get; } = path;
        public FolderKind Kind { get; } = kind;
        public long Bytes, Own, Files;
        public DateTime Last;
        public bool Partial;
        public List<Node> Kept { get; } = [];
        public List<FolderEntry> Largest { get; } = [];
        public List<SizedLocation>? Inside;

        public void Offer(string name, long bytes, bool folder)
        {
            Largest.Add(new FolderEntry(name, bytes, Insight.Bytes.Format(bytes), folder));
            if (Largest.Count > LargestPerFolder)
                Largest.Remove(Largest.MinBy(e => e.Bytes)!);
        }
    }

    private sealed class Scan(DateTime deadline, int largestFiles, FolderKinds kinds)
    {
        public DateTime Deadline { get; } = deadline;
        public FolderKinds Kinds { get; } = kinds;
        public int Unreadable, CloudOnly;
        public List<string> Links { get; } = [];
        private readonly PriorityQueue<FoundFile, long> files = new();
        private long smallest;

        public void OfferFile(FileInfo file, long bytes, FolderKind folder)
        {
            if (largestFiles == 0 || bytes <= Volatile.Read(ref smallest))
                return;
            var kind = Kinds.FileKind(file.FullName, folder);
            List<string> flags = [.. Flag(file, FileAttributes.Hidden, "hidden"), .. Flag(file, FileAttributes.System, "system"),
                .. Flag(file, FileAttributes.Compressed, "compressed"), .. Flag(file, FileAttributes.SparseFile, "sparse")];
            var found = new FoundFile(file.FullName, bytes, Bytes.Format(bytes), file.LastWriteTime, kind.Label, flags.Count > 0 ? flags : null,
                kind.Label == "personal" ? null : kind.Detail);
            lock (files)
            {
                files.Enqueue(found, bytes);
                if (files.Count > largestFiles)
                    files.Dequeue();
                if (files.Count == largestFiles)
                    Volatile.Write(ref smallest, files.Peek().Bytes);
            }
        }

        public List<FoundFile> Largest() => files.UnorderedItems.Select(i => i.Element).OrderByDescending(f => f.Bytes).ToList();

        public void Link(FileSystemInfo entry)
        {
            // Windows' own compatibility junctions (Application Data, My Documents ...) are hidden system ones: not worth listing.
            if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System))
                return;
            lock (Links)
            {
                if (Links.Count < 20)
                    Links.Add(entry.LinkTarget is { } target ? $"{entry.FullName} -> {target}" : entry.FullName);
            }
        }

        private static IEnumerable<string> Flag(FileInfo file, FileAttributes attribute, string name) =>
            (file.Attributes & attribute) != 0 ? [name] : [];
    }

    /// <summary>Scans a folder (the system drive by default) within a time budget; results marked partial are lower bounds.</summary>
    public static FolderUsageReport Collect(string? path = null, int budgetSeconds = 25, int largestFiles = 15) =>
        Collect(path, budgetSeconds, largestFiles, new FolderKinds());

    internal static FolderUsageReport Collect(string? path, int budgetSeconds, int largestFiles, FolderKinds kinds)
    {
        var started = DateTime.UtcNow;
        var target = FolderKinds.Normalize(string.IsNullOrWhiteSpace(path) ? Path.GetPathRoot(Environment.SystemDirectory)! : path);
        if (!Directory.Exists(target))
            return new FolderUsageReport { Path = target, Notes = [File.Exists(target) ? $"{target} is a file, not a folder." : $"{target} doesn't exist."] };

        // A path inside a folder that's never broken down gets that folder's total, as the folder itself would.
        var (rootPath, rootKind) = StopAncestor(target, kinds);
        var root = new Node(rootPath, rootKind);
        var stopped = rootKind.Stop == FolderStop.Always;
        if (stopped)
            root.Inside = [];

        var scan = new Scan(started.AddSeconds(Math.Clamp(budgetSeconds, 5, 300)), Math.Clamp(largestFiles, 0, 100), kinds);
        Walk(root, stopped ? root : null, scan, 0);

        var threshold = Math.Max(root.Bytes / 100, KeepBytes);
        List<Hotspot> hotspots = stopped ? [Spot(root, root.Bytes, rest: false)] : Select(root, threshold, isRoot: true);

        var notes = new List<string>();
        if (!Same(rootPath, target))
            notes.Add($"{target} is inside {rootPath}, which isn't broken down: this is its total.");
        if (root.Partial)
            notes.Add($"The scan stopped at its {budgetSeconds}-second budget or skipped folders it couldn't read: sizes are lower bounds. Ask again with a larger budget, or for a smaller folder.");
        if (scan.Unreadable > 0)
            notes.Add(Elevation.IsElevated()
                ? $"{scan.Unreadable} folder(s) couldn't be read even with administrator rights (Windows keeps some to itself)."
                : $"{scan.Unreadable} folder(s) couldn't be read without administrator rights (Windows' own and other accounts'), so their sizes are missing. 'jumpbag disk <path>' through an admin session reads them.");
        if (scan.CloudOnly > 0)
            notes.Add($"{scan.CloudOnly} online-only file(s) (OneDrive and the like) take no space here and aren't counted.");
        if (scan.Links.Count > 0)
            notes.Add("Junctions and links aren't followed, so nothing is counted twice: links lists them.");

        return new FolderUsageReport
        {
            Path = rootPath,
            Label = rootKind.Label,
            Detail = rootKind.Detail,
            Bytes = root.Bytes,
            Size = Bytes.Format(root.Bytes),
            Files = root.Files,
            NotBrokenDown = stopped ? rootKind.Detail : null,
            Hotspots = hotspots.OrderByDescending(h => h.Bytes).Take(MaxHotspots).ToList(),
            LargestFiles = scan.Largest(),
            Links = scan.Links,
            ScanSeconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
            Partial = root.Partial,
            Notes = notes,
        };
    }

    /// <summary>The folder itself, or the first folder above it that's never broken down, and its kind.</summary>
    private static (string Path, FolderKind Kind) StopAncestor(string target, FolderKinds kinds)
    {
        var root = Path.GetPathRoot(target)!;
        var at = root;
        var kind = kinds.KindOf(root);
        foreach (var part in target[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            at = Path.Combine(at, part);
            kind = kinds.Classify(at, kind);
            if (kind.Stop == FolderStop.Always)
                return (at, kind);
        }

        return (target, kind);
    }

    /// <summary>
    /// Counts a folder's files and walks its subfolders, the first two levels in parallel. Inside a folder that's not
    /// broken down (<paramref name="owner"/>), only totals are kept, and caches and Windows' notable places are named in the owner.
    /// </summary>
    private static void Walk(Node node, Node? owner, Scan scan, int depth)
    {
        var subfolders = new List<Node>();
        // Out of time before opening it (an empty folder counts too): not counted, so the totals are lower bounds.
        if (DateTime.UtcNow > scan.Deadline)
            node.Partial = true;
        else try
        {
            foreach (var entry in new DirectoryInfo(node.Path).EnumerateFileSystemInfos("*", Flat))
            {
                if (DateTime.UtcNow > scan.Deadline)
                {
                    node.Partial = true;
                    break;
                }

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry is DirectoryInfo)
                {
                    scan.Link(entry);
                }
                else if (entry is FileInfo file)
                {
                    if ((file.Attributes & NotOnDisk) != 0)
                    {
                        Interlocked.Increment(ref scan.CloudOnly);
                        continue;
                    }

                    var bytes = OnDisk(file);
                    node.Own += bytes;
                    node.Files++;
                    if (file.LastWriteTimeUtc > node.Last)
                        node.Last = file.LastWriteTimeUtc;
                    node.Offer(file.Name, bytes, folder: false);
                    scan.OfferFile(file, bytes, node.Kind);
                }
                else
                {
                    var child = new Node(entry.FullName, scan.Kinds.Classify(entry.FullName, node.Kind));
                    if (owner is null && child.Kind.Stop != FolderStop.No)
                        child.Inside = [];
                    subfolders.Add(child);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            node.Partial = true;
            Interlocked.Increment(ref scan.Unreadable);
        }

        void WalkChild(Node child) => Walk(child, owner ?? (child.Inside is not null ? child : null), scan, depth + 1);
        if (depth < 2 && subfolders.Count > 1)
            Parallel.ForEach(subfolders, WalkChild);
        else
            subfolders.ForEach(WalkChild);

        node.Bytes = node.Own;
        foreach (var child in subfolders)
        {
            node.Bytes += child.Bytes;
            node.Files += child.Files;
            node.Partial |= child.Partial;
            if (child.Last > node.Last)
                node.Last = child.Last;
            node.Offer(System.IO.Path.GetFileName(child.Path), child.Bytes, folder: true);

            if (owner is null)
            {
                if (child.Bytes >= KeepBytes)
                    node.Kept.Add(child);
            }
            else if (child.Bytes > 0 && (child.Kind.Notable || (child.Kind.Label == "cache" && node.Kind.Label != "cache")))
            {
                lock (owner)
                    owner.Inside!.Add(new SizedLocation(System.IO.Path.GetFileName(child.Path), child.Path, child.Kind.Label, child.Bytes, Bytes.Format(child.Bytes), child.Partial, child.Kind.Detail));
            }
        }
    }

    /// <summary>
    /// The hotspots under a folder: each subfolder holding at least <paramref name="threshold"/> is looked into until
    /// none of its own does; what's left beside them counts for the folder itself when it's that big too.
    /// </summary>
    private static List<Hotspot> Select(Node node, long threshold, bool isRoot)
    {
        if (!isRoot && node.Kind.Stop != FolderStop.No)
            return [Spot(node, node.Bytes, rest: false)];

        var big = node.Kept.Where(k => k.Bytes >= threshold).ToList();
        if (big.Count == 0)
            return [Spot(node, node.Bytes, rest: false)];

        var spots = big.SelectMany(k => Select(k, threshold, isRoot: false)).ToList();
        var rest = node.Bytes - big.Sum(k => k.Bytes);
        if (rest >= threshold)
            spots.Add(Spot(node, rest, rest: true));
        return spots;
    }

    private static Hotspot Spot(Node node, long bytes, bool rest)
    {
        var breakdown = node.Inside is not null ? "none" : node.Own * 2 >= bytes ? "files" : "folders";
        string? leftover = null;
        if (node.Kind.Leftover is { } why)
        {
            // A Store package that isn't registered is gone; a name nobody matches is a guess, so it must also be untouched.
            leftover = node.Kind.Leftover.StartsWith("no Store app", StringComparison.Ordinal) ? $"likely: {why}"
                : node.Files == 0 || DateTime.UtcNow - node.Last > LeftoverAge ? $"likely: {why}, and nothing in it changed{(node.Files == 0 ? "" : $" since {node.Last.ToLocalTime():yyyy-MM-dd}")}"
                : null;
        }

        return new Hotspot(
            node.Path, node.Kind.Label, node.Kind.Detail, bytes, Bytes.Format(bytes), node.Files,
            node.Last == default ? null : node.Last.ToLocalTime(),
            breakdown, rest, leftover,
            node.Largest.OrderByDescending(e => e.Bytes).ToList(),
            node.Inside is { Count: > 0 } inside ? inside.OrderByDescending(i => i.Bytes).Take(10).ToList() : null);
    }

    /// <summary>The space a file takes: compressed and sparse files take less than their length.</summary>
    internal static long OnDisk(FileInfo file)
    {
        if ((file.Attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) == 0)
            return file.Length;
        var low = GetCompressedFileSizeW(file.FullName, out var high);
        return low == uint.MaxValue && Marshal.GetLastWin32Error() != 0 ? file.Length : ((long)high << 32) | low;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string name, out uint high);
}
