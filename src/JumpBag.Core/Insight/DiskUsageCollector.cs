using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record SizedLocation(string Name, string Path, string Category, long Bytes, string Size, bool Partial, string? Hint);

public sealed record LargeFile(string Path, long Bytes, string Size, DateTime LastWrite);

public sealed record RecycleBinInfo(long Bytes, string Size, long Items);

public sealed record DiskUsageReport
{
    public List<VolumeInfo> Volumes { get; init; } = [];
    public RecycleBinInfo? RecycleBin { get; init; }
    public List<SizedLocation> SystemFiles { get; init; } = [];
    public List<SizedLocation> KnownLocations { get; init; } = [];
    public List<SizedLocation> ProfileFolders { get; init; } = [];
    public List<SizedLocation> AppDataFolders { get; init; } = [];
    public List<LargeFile> LargestFiles { get; init; } = [];
    public double ScanSeconds { get; init; }
    public bool Partial { get; init; }
    public List<string> Notes { get; init; } = [];
}

public static class DiskUsageCollector
{
    private const long LargeFileThreshold = 100L * 1024 * 1024;

    // Cloud placeholders (OneDrive Files On-Demand) report their full size but take no disk space.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
    private const FileAttributes NotOnDisk = FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    private static readonly EnumerationOptions Recursive = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint, // don't follow junctions or count placeholders twice
        ReturnSpecialDirectories = false,
    };

    internal sealed record Known(string Name, string Category, string Path, string? Hint);

    /// <summary>Measures where disk space goes on the system drive and in the user profile, within a time budget.</summary>
    public static DiskUsageReport Collect(int budgetSeconds = 25, int largestFiles = 20)
    {
        var started = DateTime.UtcNow;
        var deadline = started.AddSeconds(Math.Clamp(budgetSeconds, 5, 300));
        var notes = new List<string>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var known = KnownLocations(profile)
            .Where(k => Directory.Exists(k.Path) || File.Exists(k.Path))
            .DistinctBy(k => k.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var insideProfile = known.Where(k => IsUnder(k.Path, profile)).ToList();
        var outsideProfile = known.Except(insideProfile).ToList();

        // One pass over the profile attributes every file to its top-level folder, its AppData folder,
        // any known location it sits in, and the largest-files list.
        var profileBuckets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var appDataBuckets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var knownBytes = known.ToDictionary(k => k, _ => 0L);
        var largest = new PriorityQueue<LargeFile, long>();

        var profileScan = Measure(profile, deadline, file =>
        {
            var relative = file.FullName.AsSpan(profile.Length).TrimStart('\\');
            var slash = relative.IndexOf('\\');
            var top = slash < 0 ? "(files in profile root)" : relative[..slash].ToString();
            profileBuckets[top] = profileBuckets.GetValueOrDefault(top) + file.Length;

            if (top.Equals("AppData", StringComparison.OrdinalIgnoreCase) && slash >= 0)
            {
                var parts = relative[(slash + 1)..].ToString().Split('\\', 3);
                if (parts.Length >= 3)
                {
                    var bucket = $@"AppData\{parts[0]}\{parts[1]}";
                    appDataBuckets[bucket] = appDataBuckets.GetValueOrDefault(bucket) + file.Length;
                }
            }

            foreach (var location in insideProfile)
            {
                if (IsUnder(file.FullName, location.Path))
                    knownBytes[location] += file.Length;
            }

            if (file.Length >= LargeFileThreshold)
            {
                largest.Enqueue(new LargeFile(file.FullName, file.Length, Bytes.Format(file.Length), file.LastWriteTime), file.Length);
                if (largest.Count > largestFiles)
                    largest.Dequeue();
            }
        });

        foreach (var location in outsideProfile)
            knownBytes[location] = Measure(location.Path, deadline).Bytes;

        var partial = profileScan.Partial || DateTime.UtcNow > deadline;
        if (partial)
            notes.Add($"The scan stopped at its {budgetSeconds}-second budget, so sizes are lower bounds. Ask again with a larger budget for full numbers.");

        notes.Add("Known locations overlap with profile folders (for example Downloads is both). Don't add them up.");
        notes.Add("WinSxS (the Windows component store) is not measured: its hard links make simple sizes misleading. DISM /AnalyzeComponentStore reports it accurately.");
        if (!Elevation.IsElevated())
            notes.Add("Some system folders can't be read without administrator rights, so their sizes may be low.");

        return new DiskUsageReport
        {
            Volumes = SystemCollector.CollectVolumes(),
            RecycleBin = QueryRecycleBin(),
            SystemFiles = SystemFiles(),
            KnownLocations = knownBytes
                .Where(pair => pair.Value > 0)
                .Select(pair => new SizedLocation(pair.Key.Name, pair.Key.Path, pair.Key.Category, pair.Value, Bytes.Format(pair.Value), partial, pair.Key.Hint))
                .OrderByDescending(location => location.Bytes)
                .ToList(),
            ProfileFolders = Ranked(profileBuckets, profile, "profile", partial, 15),
            AppDataFolders = Ranked(appDataBuckets, profile, "appdata", partial, 15),
            LargestFiles = largest.UnorderedItems.Select(item => item.Element).OrderByDescending(f => f.Bytes).ToList(),
            ScanSeconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1),
            Partial = partial,
            Notes = notes,
        };
    }

    internal static (long Bytes, bool Partial) Measure(string path, DateTime deadline, Action<FileInfo>? onFile = null)
    {
        if (File.Exists(path))
        {
            try
            {
                var single = new FileInfo(path);
                onFile?.Invoke(single);
                return (single.Length, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (0, true);
            }
        }

        long total = 0;
        var count = 0;
        try
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", Recursive))
            {
                if ((++count & 0x3FF) == 0 && DateTime.UtcNow > deadline)
                    return (total, true);

                if ((file.Attributes & NotOnDisk) != 0)
                    continue;

                total += file.Length;
                onFile?.Invoke(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return (total, true);
        }

        return (total, false);
    }

    internal static bool IsUnder(string path, string folder) =>
        path.Length > folder.Length
        && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
        && (path[folder.Length] == '\\' || folder.EndsWith('\\'));

    private static List<SizedLocation> Ranked(Dictionary<string, long> buckets, string profile, string category, bool partial, int take) =>
        buckets
            .OrderByDescending(pair => pair.Value)
            .Take(take)
            .Select(pair => new SizedLocation(pair.Key, Path.Combine(profile, pair.Key), category, pair.Value, Bytes.Format(pair.Value), partial, null))
            .ToList();

    private static List<SizedLocation> SystemFiles()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hiberfil.sys"] = "Hibernation and Fast Startup. Turning hibernation off removes it (power.hibernation.disable).",
            ["pagefile.sys"] = "Virtual memory. Managed by Windows; don't delete.",
            ["swapfile.sys"] = "Used by Store apps. Managed by Windows.",
        };

        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        try
        {
            return new DirectoryInfo(root).EnumerateFiles("*.sys", options)
                .Where(file => hints.ContainsKey(file.Name))
                .Select(file => new SizedLocation(file.Name, file.FullName, "system", file.Length, Bytes.Format(file.Length), false, hints[file.Name]))
                .OrderByDescending(file => file.Bytes)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static List<Known> KnownLocations(string profile)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemRoot = Path.GetPathRoot(windows) ?? @"C:\";
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());

        static string DevHint(string cache) => $"Developer cache, downloaded again when needed: storage.dev-cache.clear cache={cache}.";
        const string condaHint = "Conda shares these packages with its environments, so let conda clear them: conda clean --all.";
        var list = new List<Known>
        {
            new("Temp files (user)", "temp", temp, "Safe to clear: storage.temp.clear."),
            new("Temp files (Windows)", "temp", Path.Combine(windows, "Temp"), "Safe to clear: storage.disk-cleanup.run category=\"Temporary Files\"."),
            new("Thumbnail cache", "temp", Path.Combine(local, @"Microsoft\Windows\Explorer"), "Rebuilt automatically: storage.disk-cleanup.run category=\"Thumbnail Cache\"."),
            new("Crash dumps (apps)", "temp", Path.Combine(local, "CrashDumps"), "Safe to clear once crashes are investigated."),
            new("Memory dump", "temp", Path.Combine(windows, "MEMORY.DMP"), "Left by a blue screen. Analyse it first (get_crash_history), then storage.disk-cleanup.run category=\"System error memory dump files\"."),
            new("Minidumps", "temp", Path.Combine(windows, "Minidump"), "Small blue-screen dumps, useful for crash analysis. Once done: storage.disk-cleanup.run category=\"System error minidump files\"."),
            new("Windows Update downloads", "windows", Path.Combine(windows, @"SoftwareDistribution\Download"), "Downloaded updates: repair.wu-cache.reset clears them (with undo)."),
            new("Delivery Optimization cache", "windows", Path.Combine(windows, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"), "Update sharing cache. Safe to clear: storage.disk-cleanup.run category=\"Delivery Optimization Files\"."),
            new("Previous Windows installation", "windows", Path.Combine(systemRoot, "Windows.old"), "The last Windows, for going back after an upgrade. Windows.old\\Users can hold personal files, so look there first: storage.disk-cleanup.run category=\"Previous Installations\"."),
            new("Windows Installer cache", "windows", Path.Combine(windows, "Installer"), "Never delete by hand: apps need it to update and uninstall."),
            new("Package cache", "windows", Path.Combine(programData, "Package Cache"), "Installer cache. Don't delete by hand."),
            new("Downloads", "user", Path.Combine(profile, "Downloads"), "User files. Review before deleting."),
            new("npm cache", "developer", Path.Combine(local, "npm-cache"), DevHint("npm")),
            new("npm cache (roaming)", "developer", Path.Combine(roaming, "npm-cache"), "The cache of an older npm. npm 7 and later keep theirs under AppData\\Local, so nothing uses this one then: storage.files.recycle."),
            new("pip cache", "developer", Path.Combine(local, @"pip\Cache"), DevHint("pip")),
            new("NuGet packages", "developer", Path.Combine(profile, @".nuget\packages"), DevHint("nuget")),
            new("Gradle caches", "developer", Path.Combine(profile, @".gradle\caches"), DevHint("gradle")),
            new("Maven repository", "developer", Path.Combine(profile, @".m2\repository"), "Downloaded packages, and any you built yourself that are on no server: storage.maven-cache.clear asks first."),
            new("Cargo registry", "developer", Path.Combine(profile, @".cargo\registry"), DevHint("cargo")),
            new("Go module cache", "developer", Path.Combine(profile, @"go\pkg\mod"), DevHint("go")),
            new("Yarn cache", "developer", Path.Combine(local, @"Yarn\Cache"), DevHint("yarn")),
            new("pnpm store", "developer", Path.Combine(local, @"pnpm\store"), DevHint("pnpm")),
            new("Conda packages (Anaconda)", "developer", Path.Combine(profile, @"anaconda3\pkgs"), condaHint),
            new("Conda packages (Miniconda)", "developer", Path.Combine(profile, @"miniconda3\pkgs"), condaHint),
            new("Hugging Face cache", "developer", Path.Combine(profile, @".cache\huggingface"), "Downloaded AI models. Re-downloadable, but can be slow."),
            new("PyTorch cache", "developer", Path.Combine(profile, @".cache\torch"), "Downloaded models. Re-downloadable."),
        };

        // Docker's data disk wherever its disk image location points (it may have been moved off C:).
        foreach (var disk in JumpBag.Core.Virtualization.WslCollector.DockerDataDisks(JumpBag.Core.Virtualization.WslCollector.Distros(out _, out _)))
            list.Add(new("Docker Desktop data disk", "wsl", disk, "Images, containers and volumes. docker system df shows what fills it; move it in Docker Desktop (Settings > Resources > Advanced > Disk image location)."));

        list.AddRange(BrowserCaches(local));
        list.AddRange(WslDisks());
        return list;
    }

    private static IEnumerable<Known> BrowserCaches(string local)
    {
        const string hint = "Browser cache. Safe to clear from the browser's settings.";
        (string Name, string UserData)[] chromium =
        [
            ("Chrome", Path.Combine(local, @"Google\Chrome\User Data")),
            ("Edge", Path.Combine(local, @"Microsoft\Edge\User Data")),
            ("Brave", Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data")),
        ];

        foreach (var (name, userData) in chromium)
        {
            foreach (var profileDir in SafeDirectories(userData))
            {
                foreach (var cache in new[] { "Cache", "Code Cache", "GPUCache" })
                {
                    var path = Path.Combine(profileDir, cache);
                    if (Directory.Exists(path))
                        yield return new Known($"{name} cache ({Path.GetFileName(profileDir)}, {cache})", "browser", path, hint);
                }
            }
        }

        foreach (var profileDir in SafeDirectories(Path.Combine(local, @"Mozilla\Firefox\Profiles")))
            yield return new Known($"Firefox cache ({Path.GetFileName(profileDir)})", "browser", Path.Combine(profileDir, "cache2"), hint);
    }

    private static IEnumerable<Known> WslDisks()
    {
        using var lxss = Reg.Open(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Lxss");
        if (lxss is null)
            yield break;

        foreach (var id in lxss.GetSubKeyNames())
        {
            using var distro = lxss.OpenSubKey(id, writable: false);
            if (distro?.GetValue("BasePath") is not string basePath)
                continue;

            var name = distro.GetValue("DistributionName") as string ?? id;
            var folder = basePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? basePath[4..] : basePath;
            yield return new Known($"WSL disk: {name}", "wsl", Path.Combine(folder, "ext4.vhdx"),
                "WSL virtual disk. It grows but never shrinks on its own; wsl.distro.move puts it on another drive.");
        }
    }

    private static IEnumerable<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int ShQueryRecycleBin(string? rootPath, ref ShQueryRbInfo info);

    private static RecycleBinInfo? QueryRecycleBin()
    {
        var info = new ShQueryRbInfo { Size = Marshal.SizeOf<ShQueryRbInfo>() };
        return ShQueryRecycleBin(null, ref info) == 0 ? new RecycleBinInfo(info.Bytes, Bytes.Format(info.Bytes), info.Items) : null;
    }
}
