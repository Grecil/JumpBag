using System.Diagnostics;
using System.Text.RegularExpressions;
using Agent.Core.Insight;
using Microsoft.Win32;

namespace Agent.Core.Developer;

public sealed record PathEntry(string Scope, string Entry, bool Exists)
{
    /// <summary>The earlier entry this one repeats ("user" or "machine" scope), or null.</summary>
    public string? DuplicateOf { get; init; }
}

public sealed record ToolInfo(string Name, string Path, string? Version, string? InstalledBy)
{
    /// <summary>Other copies further down PATH, which this one hides.</summary>
    public List<string> Hidden { get; init; } = [];

    /// <summary>The Microsoft Store's placeholder, which opens the Store instead of running anything.</summary>
    public bool StoreStub { get; init; }
}

public sealed record GpuInfo
{
    public string? Name { get; init; }
    public string? Driver { get; init; }

    /// <summary>The newest CUDA version the driver supports (from nvidia-smi).</summary>
    public string? CudaSupported { get; init; }

    /// <summary>CUDA toolkits installed on Windows (nvcc). PyTorch and most Python packages don't need one.</summary>
    public List<string> CudaToolkits { get; init; } = [];

    public string? CudaPath { get; init; }

    /// <summary>The driver's CUDA library for WSL (System32\lxss\lib\libcuda.so), which WSL distros use.</summary>
    public bool? WslCudaLibrary { get; init; }
}

public sealed record DevEnvironmentReport
{
    public List<PathEntry> Path { get; init; } = [];
    public int UserPathLength { get; init; }
    public int MachinePathLength { get; init; }
    public List<ToolInfo> Tools { get; init; } = [];
    public List<string> PackageManagers { get; init; } = [];
    public GpuInfo? Gpu { get; init; }
    public bool? LongPathsEnabled { get; init; }
    public bool? DeveloperMode { get; init; }
    public bool? DevDrivesEnabled { get; init; }
    public List<string> DevDrives { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Developer setup: PATH, which copy of each tool runs, package managers, NVIDIA GPU and CUDA, long paths, Dev Drive. Read-only.</summary>
public static class DevEnvironmentCollector
{
    internal static readonly string[] ToolNames =
    [
        "python", "python3", "py", "pip", "uv", "conda", "node", "npm", "pnpm", "yarn", "java", "javac", "dotnet",
        "git", "go", "rustc", "cargo", "gcc", "clang", "cmake", "make", "nvcc", "docker", "code", "gh",
    ];

    public static DevEnvironmentReport Collect()
    {
        var notes = new List<string>();
        var machineRaw = PathVariable.Raw("machine");
        var userRaw = PathVariable.Raw("user");
        var path = Entries(PathVariable.Split(machineRaw), PathVariable.Split(userRaw));
        var tools = Tools(path);
        var gpu = Gpu(notes);
        var longPaths = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled");
        var devMode = Reg.Int(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock", "AllowDevelopmentWithoutDevLicense");

        var managers = new List<string>();
        if (File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe")))
            managers.Add("winget");
        if (Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop")) || Environment.GetEnvironmentVariable("SCOOP") is not null)
            managers.Add("scoop");
        if (Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey")))
            managers.Add("chocolatey");

        var (devDrivesOn, devDrives) = DevDrives(notes);
        var report = new DevEnvironmentReport
        {
            Path = path,
            UserPathLength = userRaw.Length,
            MachinePathLength = machineRaw.Length,
            Tools = tools,
            PackageManagers = managers,
            Gpu = gpu,
            LongPathsEnabled = longPaths is null ? false : longPaths == 1,
            DeveloperMode = devMode == 1,
            DevDrivesEnabled = devDrivesOn,
            DevDrives = devDrives,
            Notes = notes,
        };
        return report with { Findings = Findings(report) };
    }

    internal static List<PathEntry> Entries(List<string> machine, List<string> user)
    {
        var entries = new List<PathEntry>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (scope, list) in new[] { ("machine", machine), ("user", user) })
        {
            foreach (var entry in list)
            {
                var key = PathVariable.Normalize(entry);
                bool exists;
                try
                {
                    exists = Directory.Exists(Environment.ExpandEnvironmentVariables(entry.Trim('"')));
                }
                catch (ArgumentException)
                {
                    exists = false;
                }

                entries.Add(new PathEntry(scope, entry, exists) { DuplicateOf = seen.TryGetValue(key, out var first) ? first : null });
                seen.TryAdd(key, scope);
            }
        }

        return entries;
    }

    private static readonly string[] Extensions = [".exe", ".cmd", ".bat"];

    /// <summary>Each tool as Windows would find it: the first match along PATH (machine, then user), and the copies it hides.</summary>
    internal static List<ToolInfo> Tools(List<PathEntry> path)
    {
        var tools = new List<ToolInfo>();
        var folders = path.Where(p => p.Exists && p.DuplicateOf is null).Select(p => Environment.ExpandEnvironmentVariables(p.Entry.Trim('"'))).ToList();
        foreach (var name in ToolNames)
        {
            var matches = new List<string>();
            foreach (var folder in folders)
            {
                foreach (var ext in Extensions)
                {
                    var candidate = Path.Combine(folder, name + ext);
                    if (File.Exists(candidate))
                    {
                        matches.Add(candidate);
                        break;
                    }
                }
            }

            if (matches.Count == 0)
                continue;
            var first = matches[0];
            tools.Add(new ToolInfo(name, first, Version(first), InstalledBy(first))
            {
                Hidden = matches.Skip(1).ToList(),
                StoreStub = IsStoreStub(first),
            });
        }

        return tools;
    }

    /// <summary>A zero-byte app execution alias in WindowsApps with no Store app behind it (python.exe opens the Store).</summary>
    internal static bool IsStoreStub(string path)
    {
        if (!path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            return false;
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        if (!name.StartsWith("python", StringComparison.OrdinalIgnoreCase))
            return false;
        var folder = System.IO.Path.GetDirectoryName(path)!;
        return !Directory.EnumerateDirectories(folder, "PythonSoftwareFoundation.Python.*").Any();
    }

    private static string? Version(string path)
    {
        try
        {
            if (new FileInfo(path).Length == 0)
                return null;
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = info.ProductVersion ?? info.FileVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version.Split(' ', '+')[0];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            return null;
        }
    }

    internal static string? InstalledBy(string path) => path switch
    {
        _ when path.Contains(@"\WinGet\", StringComparison.OrdinalIgnoreCase) => "winget",
        _ when path.Contains(@"\scoop\", StringComparison.OrdinalIgnoreCase) => "scoop",
        _ when path.Contains(@"\chocolatey\", StringComparison.OrdinalIgnoreCase) => "chocolatey",
        _ when path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) => "Microsoft Store",
        _ when path.Contains(@"\anaconda", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\miniconda", StringComparison.OrdinalIgnoreCase) => "conda",
        _ when path.Contains(@"\.pyenv\", StringComparison.OrdinalIgnoreCase) => "pyenv",
        _ when path.Contains(@"\nvm", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\fnm", StringComparison.OrdinalIgnoreCase) => "a Node version manager",
        _ => null,
    };

    private static GpuInfo? Gpu(List<string> notes)
    {
        var smi = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(smi))
            return null;

        var output = Run(smi, "", notes);
        var query = Run(smi, "--query-gpu=name,driver_version --format=csv,noheader", notes);
        var parts = query?.Split('\n')[0].Split(',').Select(p => p.Trim()).ToArray() ?? [];
        var cuda = output is null ? null : Regex.Match(output, @"CUDA (UMD )?Version:\s*(?<v>\d+\.\d+)") is { Success: true } m ? m.Groups["v"].Value : null;

        var toolkitRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA GPU Computing Toolkit", "CUDA");
        var toolkits = Directory.Exists(toolkitRoot)
            ? Directory.GetDirectories(toolkitRoot, "v*").Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
            : [];

        return new GpuInfo
        {
            Name = parts.ElementAtOrDefault(0),
            Driver = parts.ElementAtOrDefault(1),
            CudaSupported = cuda,
            CudaToolkits = toolkits,
            CudaPath = Environment.GetEnvironmentVariable("CUDA_PATH", EnvironmentVariableTarget.Machine),
            WslCudaLibrary = File.Exists(Path.Combine(Environment.SystemDirectory, "lxss", "lib", "libcuda.so")),
        };
    }

    private static (bool? Enabled, List<string> Drives) DevDrives(List<string> notes)
    {
        bool? enabled = null;
        var fsutil = Run(Path.Combine(Environment.SystemDirectory, "fsutil.exe"), "devdrv query", notes);
        if (fsutil is not null)
        {
            if (fsutil.Contains("are enabled", StringComparison.OrdinalIgnoreCase))
                enabled = true;
            else if (fsutil.Contains("not enabled", StringComparison.OrdinalIgnoreCase) || fsutil.Contains("disabled", StringComparison.OrdinalIgnoreCase))
                enabled = false;
        }

        // Dev Drives are ReFS volumes; Windows doesn't use ReFS for anything else on a client PC.
        var drives = Wmi.Query(Wmi.Storage, "SELECT DriveLetter, FileSystemLabel, Size, SizeRemaining FROM MSFT_Volume WHERE FileSystem = 'ReFS'", notes, "Volumes")
            .Select(v =>
            {
                var letter = Wmi.Value(v, "DriveLetter") is char c && c != '\0' ? $"{c}:" : "(no letter)";
                return $"{letter} {Wmi.Str(v, "FileSystemLabel")} ({Bytes.Gb(Wmi.Long(v, "SizeRemaining") ?? 0)} of {Bytes.Gb(Wmi.Long(v, "Size") ?? 0)} GB free)".Replace("  ", " ", StringComparison.Ordinal);
            })
            .ToList();
        return (enabled, drives);
    }

    private static string? Run(string file, string arguments, List<string> notes)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(10000))
            {
                process.Kill();
                notes.Add($"{Path.GetFileName(file)} didn't answer within 10 seconds.");
                return null;
            }

            return output;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            notes.Add($"Couldn't run {Path.GetFileName(file)}.");
            return null;
        }
    }

    /// <summary>Folders installers add before they exist; they fill up when a tool is first installed there.</summary>
    internal static bool CreatedOnDemand(string entry)
    {
        var e = entry.Replace('/', '\\').TrimEnd('\\');
        return new[] { @"\.dotnet\tools", @"\go\bin", @"\.cargo\bin", @"\WinGet\Links", @"\.local\bin", @"\scoop\shims" }
            .Any(suffix => e.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    internal static List<string> Findings(DevEnvironmentReport r)
    {
        var findings = new List<string>();

        var duplicates = r.Path.Where(p => p.DuplicateOf is not null).ToList();
        foreach (var scope in new[] { "user", "machine" })
        {
            var mine = duplicates.Where(d => d.Scope == scope).ToList();
            if (mine.Count > 0)
            {
                findings.Add($"The {scope} PATH repeats {mine.Count} folder(s) already listed earlier ({string.Join(", ", mine.Take(4).Select(d => d.Entry))}{(mine.Count > 4 ? ", ..." : "")}). Harmless but cluttered: {(scope == "user" ? "dev.path.dedupe" : "dev.path.dedupe-machine")} removes the repeats and keeps the first of each.");
            }
        }

        var missing = r.Path.Where(p => !p.Exists && p.DuplicateOf is null && !CreatedOnDemand(p.Entry)).ToList();
        if (missing.Count > 0)
            findings.Add($"PATH lists {missing.Count} folder(s) that don't exist, usually left by uninstalled programs: {string.Join(", ", missing.Take(5).Select(m => $"{m.Entry} ({m.Scope})"))}. dev.path.remove entry=\"<folder>\" removes one from your PATH (dev.path.remove-machine for the system PATH).");

        foreach (var tool in r.Tools.Where(t => t.StoreStub))
        {
            var real = r.Tools.FirstOrDefault(t => t.Name is "python" or "py" && !t.StoreStub);
            findings.Add($"{tool.Name} runs the Microsoft Store's placeholder ({tool.Path}), which opens the Store instead of Python{(real is not null ? $"; your real Python is {real.Path}" : "")}. Turn the alias off in Settings > Apps > Advanced app settings > App execution aliases (\"App Installer python{(tool.Name == "python3" ? "3" : "")}.exe\"){(tool.Name == "python3" ? ", and use python or py; Python from python.org has no python3.exe" : "")}.");
        }

        foreach (var tool in r.Tools.Where(t => t.Hidden.Count > 0 && !t.StoreStub && t.Name is "python" or "node" or "java" or "git" or "go" or "dotnet" or "nvcc"))
        {
            var others = tool.Hidden.Where(h => !IsStoreStub(h)).ToList();
            if (others.Count > 0)
                findings.Add($"{tool.Name} runs {tool.Path}{(tool.Version is { } v ? $" ({v})" : "")}, and PATH also has {string.Join(", ", others)}, which it hides. If the wrong one runs, dev.path.add entry=\"<folder>\" position=start puts the one you want first.");
        }

        if (r.Gpu is { } gpu)
        {
            if (gpu.WslCudaLibrary == false)
                findings.Add($"The NVIDIA driver ({gpu.Driver}) doesn't provide CUDA for WSL (System32\\lxss\\lib\\libcuda.so is missing). Install a current driver from NVIDIA on Windows; never install a Linux NVIDIA driver inside WSL.");
            if (gpu.CudaToolkits.Count > 0 && gpu.CudaSupported is { } supported && System.Version.TryParse(supported, out var max))
            {
                foreach (var kit in gpu.CudaToolkits)
                {
                    if (System.Version.TryParse(kit.TrimStart('v'), out var k) && k > max)
                        findings.Add($"CUDA toolkit {kit} is newer than the driver supports (CUDA {supported}); programs built with it fail with \"driver version is insufficient\". Update the NVIDIA driver.");
                }
            }
        }

        if (r.LongPathsEnabled == false)
            findings.Add("Long paths are off, so paths over 260 characters fail in many tools (deep node_modules, Python packages): dev.long-paths.enable.");

        return findings;
    }
}
