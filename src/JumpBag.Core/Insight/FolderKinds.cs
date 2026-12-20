using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

/// <summary>
/// How the disk drill-down treats a folder: Always, never broken down (the same answer for any path inside);
/// FromAbove, one total when a scan reaches it from a folder above, but broken down when asked for directly; No.
/// </summary>
public enum FolderStop { No, FromAbove, Always }

/// <summary>
/// What a folder holds. Label: windows (Windows' own), app (an app's program or data), apps (a folder of apps'
/// folders), cache (its app or Windows rebuilds it), rebuildable (a build tool recreates it), repo (a git
/// repository's history), personal (yours, and anything not recognized), other-account. Leftover: why an app
/// folder looks left by an uninstalled app, where that can be told (AppData and Store packages); null otherwise.
/// Notable: a place inside Windows worth naming in its total.
/// </summary>
public sealed record FolderKind(string Label, string Detail, FolderStop Stop = FolderStop.No, string? Leftover = null, bool Notable = false);

/// <summary>An app cache JumpBag knows, from packs/storage/actions/app-caches.json (storage.app-cache.clear clears them).</summary>
public sealed record AppCache(string Id, string Name, List<string> Processes, List<string> Paths);

/// <summary>
/// Labels folders for the disk drill-down (get_folder_usage) and for deleting (Hazards.Delete). Nothing is ever
/// labeled by guessing that it's safe: a folder no rule recognizes is the person's.
/// </summary>
public sealed class FolderKinds
{
    private readonly string windows, users, profile, packages;
    private readonly HashSet<string> containers, microsoftContainers, userAppContainers;
    private readonly Dictionary<string, FolderKind> fixedKinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<AppIndex> apps;

    public FolderKinds()
        : this(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), null, Path.GetTempPath())
    {
    }

    /// <summary>For tests: another profile folder, and the installed apps as given.</summary>
    internal FolderKinds(string profile, AppIndex? apps, string? temp = null)
    {
        this.profile = Normalize(profile);
        windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        users = Path.GetDirectoryName(this.profile) ?? this.profile;
        var local = Path.Combine(this.profile, @"AppData\Local");
        var roaming = Path.Combine(this.profile, @"AppData\Roaming");
        var localLow = Path.Combine(this.profile, @"AppData\LocalLow");
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        packages = Path.Combine(local, "Packages");
        this.apps = new Lazy<AppIndex>(() => apps ?? AppIndex.Read(), LazyThreadSafetyMode.ExecutionAndPublication);

        userAppContainers = Set(local, roaming, localLow, Path.Combine(local, "Programs"));
        microsoftContainers = Set(Path.Combine(local, "Microsoft"), Path.Combine(roaming, "Microsoft"), Path.Combine(localLow, "Microsoft"), Path.Combine(programData, "Microsoft"));
        containers = Set([.. userAppContainers, .. microsoftContainers, Path.Combine(this.profile, "AppData"), packages, programFiles, programFilesX86, programData]);

        // %TEMP% can point elsewhere; the profile's own Temp is still temporary files.
        foreach (var tempFolder in new[] { Path.Combine(local, "Temp"), Normalize(temp ?? Path.Combine(local, "Temp")) })
            fixedKinds[tempFolder] = new("cache", "Temporary files: storage.temp.clear clears those older than a day.", FolderStop.Always);
        fixedKinds[Path.Combine(local, "CrashDumps")] = new("cache", "Apps' crash dumps: safe to delete once the crashes are looked into (get_crash_history).", FolderStop.Always);
        fixedKinds[Path.Combine(programFiles, "WindowsApps")] = new("windows", "Store apps' program files: uninstall Store apps in Settings > Apps.", FolderStop.Always);
        fixedKinds[Path.Combine(programData, "Package Cache")] = new("app", "Installers' cache: apps need it to repair, update and uninstall. Don't delete by hand.", FolderStop.Always);
        fixedKinds[Path.Combine(windows, "Temp")] = new("cache", "Windows' temporary files: storage.disk-cleanup.run category=\"Temporary Files\".", FolderStop.Always);
        fixedKinds[Path.Combine(windows, "MEMORY.DMP")] = new("windows", "Left by a blue screen: look into it first (get_crash_history), then storage.disk-cleanup.run category=\"System error memory dump files\".", FolderStop.Always);

        foreach (var (relative, hint) in WindowsNotables)
            fixedKinds[Path.Combine(windows, relative)] = new("windows", hint, FolderStop.Always, Notable: true);
        fixedKinds[Path.Combine(programData, @"Microsoft\Windows\WER")] = new("windows", "Error reports: storage.disk-cleanup.run category=\"Windows Error Reporting Files\".", FolderStop.Always, Notable: true);
        fixedKinds[Path.Combine(programData, @"Microsoft\Windows Defender")] = new("windows", "Microsoft Defender's definitions and scan history: storage.disk-cleanup.run category=\"Windows Defender\" clears the history.", FolderStop.Always, Notable: true);

        foreach (var (id, relative) in DevCaches)
            fixedKinds[Path.Combine(this.profile, relative)] = new("cache", $"Package download cache: storage.dev-cache.clear cache={id}.", FolderStop.Always);
        fixedKinds[Path.Combine(this.profile, @".m2\repository")] = new("cache", "Maven's packages: downloaded ones, and any you built yourself that are on no server. storage.maven-cache.clear asks first.", FolderStop.Always);

        foreach (var cache in Catalog)
        {
            foreach (var folder in Expand(cache.Paths, this.profile))
                fixedKinds[folder] = new("cache", $"{cache.Name}: storage.app-cache.clear app={cache.Id}.", FolderStop.Always);
        }
    }

    /// <summary>The app caches JumpBag knows, as shipped in the storage pack.</summary>
    public static IReadOnlyList<AppCache> Catalog { get; } = LoadCatalog();

    private static List<AppCache> LoadCatalog()
    {
        using var stream = typeof(FolderKinds).Assembly.GetManifestResourceStream("app-caches.json")
            ?? throw new InvalidOperationException("The app cache catalog isn't built in.");
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.GetProperty("caches").EnumerateArray()
            .Select(e => new AppCache(
                e.GetProperty("id").GetString()!,
                e.GetProperty("name").GetString()!,
                e.GetProperty("processes").EnumerateArray().Select(p => p.GetString()!).ToList(),
                e.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!).ToList()))
            .ToList();
    }

    /// <summary>
    /// A cache's folders that exist: %LOCALAPPDATA%, %APPDATA% and %USERPROFILE% are the profile's, and * matches
    /// one folder name.
    /// </summary>
    internal static List<string> Expand(IEnumerable<string> patterns, string profile)
    {
        var found = new List<string>();
        foreach (var pattern in patterns)
        {
            var text = pattern
                .Replace("%LOCALAPPDATA%", Path.Combine(profile, @"AppData\Local"), StringComparison.OrdinalIgnoreCase)
                .Replace("%APPDATA%", Path.Combine(profile, @"AppData\Roaming"), StringComparison.OrdinalIgnoreCase)
                .Replace("%USERPROFILE%", profile, StringComparison.OrdinalIgnoreCase);
            IEnumerable<string> current = [Path.GetPathRoot(text)!];
            foreach (var part in text[Path.GetPathRoot(text)!.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = current.SelectMany(folder =>
                {
                    try
                    {
                        if (part.Contains('*'))
                            return Directory.Exists(folder) ? Directory.GetDirectories(folder, part) : [];
                        var next = Path.Combine(folder, part);
                        return Directory.Exists(next) ? [next] : Array.Empty<string>();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return [];
                    }
                }).ToList();
            }

            found.AddRange(current);
        }

        return found;
    }

    /// <summary>The package caches storage.dev-cache.clear clears (as its Resolve-DevCache), from the profile.</summary>
    private static readonly (string Id, string Relative)[] DevCaches =
    [
        ("npm", @"AppData\Local\npm-cache"), ("pip", @"AppData\Local\pip\Cache"), ("nuget", @".nuget\packages"), ("gradle", @".gradle\caches"),
        ("cargo", @".cargo\registry"), ("go", @"go\pkg\mod"), ("yarn", @"AppData\Local\Yarn\Cache"), ("pnpm", @"AppData\Local\pnpm\store"),
    ];

    /// <summary>Places inside Windows worth naming in its total, and what frees them.</summary>
    private static readonly (string Relative, string Hint)[] WindowsNotables =
    [
        ("WinSxS", "The component store. Its hard links make it look bigger than it is; storage.disk-cleanup.run category=\"Update Cleanup\" shrinks it."),
        (@"SoftwareDistribution\Download", "Downloaded updates: repair.wu-cache.reset clears them."),
        ("Installer", "Windows Installer's cache: apps need it to update and uninstall. Never delete by hand."),
        ("Minidump", "Blue-screen minidumps: storage.disk-cleanup.run category=\"System error minidump files\" once the crashes are looked into."),
        ("LiveKernelReports", "Dumps from hangs and driver resets: useful for diagnosis, and Disk Cleanup doesn't remove them."),
        ("Logs", "Windows' logs: storage.disk-cleanup.run categories \"Setup Log Files\" and \"Windows Upgrade Log Files\" clear some."),
        (@"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization", "Update sharing cache: storage.disk-cleanup.run category=\"Delivery Optimization Files\"."),
        (@"System32\DriverStore", "Installed drivers' packages: old ones are removed with pnputil, never by hand."),
    ];

    /// <summary>Folders and files directly under a drive's root that are Windows' own.</summary>
    private static readonly Dictionary<string, FolderKind> DriveHousekeeping = Build(
        (["System Volume Information"], "Restore points and shadow copies. System Protection manages their size (vssadmin list shadowstorage shows the limit); never delete by hand."),
        (["$Recycle.Bin"], "The Recycle Bin: storage.recycle-bin.empty empties it (get_disk_usage shows its size)."),
        (["Windows.old", "$Windows.~BT", "$Windows.~WS", "$WinREAgent", "$GetCurrent", "$SysReset"], "Left by a Windows upgrade, update or reset: storage.disk-cleanup.run category=\"Previous Installations\" or \"Temporary Setup Files\" removes it."),
        (["Recovery", "Boot", "EFI", "bootmgr", "BOOTNXT"], "Windows' recovery and boot files."),
        (["Config.Msi"], "Windows Installer's rollback files."),
        (["PerfLogs", "DumpStack.log", "DumpStack.log.tmp"], "Windows' own logs."),
        (["pagefile.sys"], "Virtual memory: Windows manages its size (System Properties > Advanced > Performance > Virtual memory)."),
        (["hiberfil.sys"], "Hibernation and Fast Startup: power.hibernation.disable removes it."),
        (["swapfile.sys"], "Used by Store apps; Windows manages it."));

    private static Dictionary<string, FolderKind> Build(params (string[] Names, string Detail)[] entries) =>
        entries.SelectMany(e => e.Names.Select(n => (n, new FolderKind("windows", e.Detail, FolderStop.Always))))
            .ToDictionary(p => p.n, p => p.Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders Windows keeps in AppData\Local for each account, which no app's name matches.</summary>
    private static readonly HashSet<string> WindowsOwned = new(
        ["ConnectedDevicesPlatform", "PlaceholderTileLogoFolder", "Comms", "Publishers", "VirtualStore", "IsolatedStorage", "PeerDistRepub", "Windows", "History", "Application Data", "Temporary Internet Files", "D3DSCache", "IconCache"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The caches Chromium-based apps (Electron apps, browsers) keep, which they rebuild.</summary>
    private static readonly HashSet<string> ChromiumCaches = new(
        ["Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "ShaderCache"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>"Cache" and "ShaderCache" are names any app uses: they're Chromium's only beside its other folders and files.</summary>
    private static bool IsChromiums(string name, string dir) =>
        !(name.Equals("Cache", StringComparison.OrdinalIgnoreCase) || name.Equals("ShaderCache", StringComparison.OrdinalIgnoreCase))
        || Directory.Exists(Path.Combine(dir, "Code Cache")) || Directory.Exists(Path.Combine(dir, "GPUCache")) || File.Exists(Path.Combine(dir, "Local State"));

    private static readonly FolderKind Drive = new("personal", "A drive: what's on it is broken down below.");

    /// <summary>What a file or folder is, from its drive's root down. A file is labeled by its folder, or by its own name at a drive's root.</summary>
    public FolderKind KindOf(string path)
    {
        var full = Normalize(path);
        var root = Path.GetPathRoot(full) ?? full;
        var kind = Drive;
        var at = root;
        foreach (var part in full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            at = Path.Combine(at, part);
            kind = Classify(at, kind);
        }

        return kind;
    }

    /// <summary>What a file is: Windows' own at a drive's root or a known dump, otherwise what its folder is.</summary>
    public FolderKind FileKind(string path, FolderKind folder)
    {
        if (fixedKinds.TryGetValue(path, out var known))
            return known;
        var dir = Path.GetDirectoryName(path);
        return dir is not null && Path.GetDirectoryName(dir) is null && DriveHousekeeping.TryGetValue(Path.GetFileName(path), out var own) ? own : folder;
    }

    /// <summary>What a folder is, given its parent's kind (null at the start of a scan: then it's read from the root down).</summary>
    public FolderKind Classify(string path, FolderKind? parent)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is null)
            return Drive;
        if (parent is null)
            return KindOf(path);

        var name = Path.GetFileName(path);
        if (fixedKinds.TryGetValue(path, out var known))
            return known;

        // Inside a folder that's never broken down, everything is what that folder is.
        if (parent.Stop == FolderStop.Always)
            return parent with { Notable = false };

        if (Path.GetDirectoryName(dir) is null && DriveHousekeeping.TryGetValue(name, out var housekeeping))
            return housekeeping;
        if (Same(path, windows))
            return new("windows", "Windows' own files. Sizes count hard links (WinSxS) more than once. storage.disk-cleanup.run frees space here (Update Cleanup, Temporary Files, Delivery Optimization Files).", FolderStop.Always);
        if (Same(path, users))
            return new("personal", "Every account's profile.");
        if (Same(dir, users))
        {
            if (Same(path, profile))
                return new("personal", "Your profile.");
            return name.ToLowerInvariant() switch
            {
                "public" => new("personal", "Files shared by everyone on this PC."),
                "default" or "default user" or "all users" => new("windows", "The template Windows copies for new accounts.", FolderStop.Always),
                _ => new("other-account", "Another account's files: that account cleans them up.", FolderStop.Always),
            };
        }

        if (containers.Contains(path))
            return new("apps", "Apps' folders: each one is a single total.");
        if (parent.Label == "apps")
            return AppFolder(path, name, dir);
        if (parent.Label == "app")
            return !ChromiumCaches.Contains(name) ? parent with { Stop = FolderStop.No, Notable = false }
                : IsChromiums(name, dir) ? new("cache", "The app's web cache, which it rebuilds: delete it while the app is closed.", FolderStop.Always)
                : parent with { Detail = $"{parent.Detail.TrimEnd('.')}. A cache by its name, but that's a guess: look for a way to clear it in the app.", Stop = FolderStop.No, Notable = false };

        // Rebuildable folders and repositories are recognized only among your files: inside an app they're the app's.
        if (Rebuildable(path, name, dir) is { } rebuilt)
            return rebuilt;
        return ReferenceEquals(parent, Drive) || parent.Detail == Unrecognized.Detail ? Unrecognized : new("personal", "Your files.");
    }

    private static readonly FolderKind Unrecognized = new("personal", "Not recognized, so treated as yours.");

    private FolderKind AppFolder(string path, string name, string dir)
    {
        var index = apps.Value;
        if (Same(dir, packages))
        {
            if (index.Families.Count == 0)
                return new("app", "A Store app's data.", FolderStop.FromAbove);
            return index.Families.Contains(name)
                ? new("app", $"Data of {name.Split('_')[0]}, an installed Store app.", FolderStop.FromAbove)
                : new("app", "Data of a Store app that isn't installed for you any more.", FolderStop.FromAbove, Leftover: "no Store app with this package name is installed for you");
        }

        if (WindowsOwned.Contains(name) && userAppContainers.Contains(dir))
            return new("app", "Windows keeps this for your account.", FolderStop.FromAbove);
        if (index.Match(path, name) is { } owner)
            return new("app", $"{owner}.", FolderStop.FromAbove);
        if (microsoftContainers.Contains(dir))
            return new("app", "Windows' or a Microsoft app's.", FolderStop.FromAbove);
        return userAppContainers.Contains(dir)
            ? new("app", "An app's data; no installed app matches its name.", FolderStop.FromAbove, Leftover: "no installed app matches its name")
            : new("app", "An app's or Windows' folder.", FolderStop.FromAbove);
    }

    private static readonly string[] GradleOutput = ["classes", "libs", "tmp", "outputs", "intermediates"];

    private FolderKind? Rebuildable(string path, string name, string dir)
    {
        static FolderKind Rebuilt(string how) => new("rebuildable", $"Rebuildable: {how}.", FolderStop.Always);
        return name.ToLowerInvariant() switch
        {
            ".git" => new("repo", "A git repository's history: commits that aren't pushed anywhere exist only here. git gc and git lfs prune shrink it.", FolderStop.Always),
            "node_modules" when File.Exists(Path.Combine(dir, "package.json")) => Rebuilt("npm install (or yarn, pnpm) puts it back"),
            "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache" or ".tox" or ".nox" => Rebuilt("Python's caches, rebuilt when needed"),
            ".next" or ".nuxt" or ".parcel-cache" or ".turbo" or ".angular" or ".svelte-kit" => Rebuilt("the next build puts it back"),
            ".terraform" => Rebuilt("terraform init puts it back"),
            ".gradle" when !Same(dir, profile) => Rebuilt("Gradle puts it back"),
            "venv" or ".venv" or "env" when File.Exists(Path.Combine(path, "pyvenv.cfg")) => Rebuilt("a Python virtual environment; python -m venv and pip install put it back"),
            "target" when File.Exists(Path.Combine(dir, "Cargo.toml")) => Rebuilt("cargo build puts it back"),
            "bin" or "obj" when HasFile(dir, "*.csproj", "*.fsproj", "*.vbproj") => Rebuilt("dotnet build puts it back"),
            // "build" is also a common name for a project's own scripts: only what a build leaves in it tells.
            "build" when File.Exists(Path.Combine(path, "CMakeCache.txt")) => Rebuilt("CMake puts it back"),
            "build" when HasFile(dir, "build.gradle", "build.gradle.kts") && GradleOutput.Any(o => Directory.Exists(Path.Combine(path, o))) => Rebuilt("Gradle puts it back"),
            _ => null,
        };
    }

    private static bool HasFile(string dir, params string[] patterns)
    {
        try
        {
            return patterns.Any(p => Directory.EnumerateFiles(dir, p).Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The full path, with variables and short names expanded (C:\PROGRA~1 is C:\Program Files). GetFullPath expands
    /// short names too, but not in a path with a wildcard, so the part before the wildcard is expanded by itself.
    /// </summary>
    internal static string Normalize(string path)
    {
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        if (full.Contains('~') && full.AsSpan().IndexOfAny('*', '?') is > 0 and var wildcard && full.LastIndexOf('\\', wildcard) is > 2 and var end)
            full = Path.GetFullPath(full[..end]) + full[end..];
        return full.Length > (Path.GetPathRoot(full)?.Length ?? 0) ? full.TrimEnd('\\') : full;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Set(params string[] paths) => new(paths.Where(p => p.Length > 0), StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// What says an app is installed or in use: Store packages registered for this user, installed apps' names,
/// publishers and folders, and the folders on PATH, of running programs and of services.
/// </summary>
public sealed class AppIndex
{
    public required HashSet<string> Families { get; init; }
    public required List<(string Key, string Name)> Names { get; init; }
    public required List<(string Folder, string Why)> InUse { get; init; }

    /// <summary>Why the folder belongs to an installed or running app, or null when nothing says so.</summary>
    public string? Match(string path, string name)
    {
        foreach (var (folder, why) in InUse)
        {
            if (string.Equals(folder, path, StringComparison.OrdinalIgnoreCase) || DiskUsageCollector.IsUnder(folder, path))
                return why;
        }

        var key = Key(name);
        if (key.Length < 3)
            return null;
        foreach (var (appKey, app) in Names)
        {
            if (appKey.Contains(key, StringComparison.Ordinal))
                return $"{app} (installed)";
        }

        return null;
    }

    /// <summary>A name in lowercase letters and digits only: "Epic Games Launcher" and EpicGamesLauncher match.</summary>
    internal static string Key(string text) =>
        new(text.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    public static AppIndex Read()
    {
        var names = new List<(string, string)>();
        var inUse = new List<(string, string)>();
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Registry64) })
        {
            using var uninstall = Reg.Open(hive, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", view);
            foreach (var subkey in uninstall?.GetSubKeyNames() ?? [])
            {
                using var key = uninstall!.OpenSubKey(subkey);
                if (key?.GetValue("DisplayName") is not string display || display.Trim().Length == 0)
                    continue;
                names.Add((Key(display), display.Trim()));
                if (key.GetValue("Publisher") is string publisher && Key(publisher).Length >= 3)
                    names.Add((Key(publisher), $"{display.Trim()} (by {publisher.Trim()})"));
                if (key.GetValue("InstallLocation") is string location && Folder(location) is { } folder)
                    inUse.Add((folder, $"{display.Trim()}'s install folder"));
            }
        }

        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var repository = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
        {
            foreach (var full in repository?.GetSubKeyNames() ?? [])
            {
                var parts = full.Split('_');
                families.Add(parts.Length >= 5 ? $"{parts[0]}_{parts[^1]}" : full);
                names.Add((Key(parts[0]), parts[0]));
            }
        }

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            var path = hive == Registry.CurrentUser ? "Environment" : @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
            using var env = hive.OpenSubKey(path);
            foreach (var entry in (env?.GetValue("Path") as string ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Folder(entry) is { } folder)
                    inUse.Add((folder, "In use: it's on PATH"));
            }
        }

        foreach (var program in RunningPrograms())
            inUse.Add((Path.GetDirectoryName(program)!, "In use: a program in it is running"));

        using (var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
        {
            foreach (var service in services?.GetSubKeyNames() ?? [])
            {
                using var key = services!.OpenSubKey(service);
                if (ServicesCollector.ExecutablePath(key?.GetValue("ImagePath") as string) is { } exe && Path.IsPathFullyQualified(exe) && Path.GetDirectoryName(exe) is { } folder)
                    inUse.Add((folder, $"In use: service {service} runs from it"));
            }
        }

        return new AppIndex { Families = families, Names = names, InUse = inUse };
    }

    /// <summary>A folder worth matching against: a full path, not a drive's root.</summary>
    private static string? Folder(string text)
    {
        try
        {
            var full = FolderKinds.Normalize(text);
            return Path.IsPathFullyQualified(full) && Path.GetDirectoryName(full) is not null ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static IEnumerable<string> RunningPrograms()
    {
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, process.Id);
                if (handle == IntPtr.Zero)
                    continue;
                try
                {
                    var buffer = new StringBuilder(1024);
                    var size = buffer.Capacity;
                    if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                        yield return buffer.ToString();
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
