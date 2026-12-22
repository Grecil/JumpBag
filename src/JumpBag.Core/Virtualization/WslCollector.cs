using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Virtualization;

public sealed record WindowsFeature(string Name, string Title, string State);

public sealed record VirtualizationInfo
{
    /// <summary>Virtualization (VT-x / AMD-V) enabled in the firmware. Windows hides this flag while its own hypervisor runs.</summary>
    public bool? FirmwareEnabled { get; init; }

    public bool HypervisorRunning { get; init; }

    /// <summary>From the boot configuration (bcdedit /enum, read only), when running as administrator.</summary>
    public string? HypervisorLaunchType { get; init; }

    public List<WindowsFeature> Features { get; init; } = [];

    /// <summary>Memory Integrity and Credential Guard run on the hypervisor and keep it on.</summary>
    public bool? MemoryIntegrity { get; init; }

    public bool? CredentialGuard { get; init; }

    /// <summary>Exploit protection overrides on vmcompute.exe, the service that starts WSL 2's virtual machine.</summary>
    public string? VmComputeExploitProtection { get; init; }

    public bool RestartPending { get; init; }
}

public sealed record WslDistro(string Name, int WslVersion, bool Default, string State, string? Location, double? DiskGb, bool DiskMissing)
{
    public bool? Sparse { get; init; }

    /// <summary>The folder or disk is NTFS-compressed or encrypted, which virtual disks don't support.</summary>
    public bool? CompressedOrEncrypted { get; init; }

    public bool OnSystemDrive { get; init; }

    [JsonIgnore]
    public string? DiskPath { get; init; }
}

public sealed record WslConfigInfo(bool Exists, Dictionary<string, string> Settings, List<string> Problems);

public sealed record WslInfo
{
    /// <summary>"store" (current WSL, updated with wsl --update), "inbox" (the old WSL built into Windows), or "not installed".</summary>
    public string Kind { get; init; } = "not installed";

    public string? Version { get; init; }

    public string? Service { get; init; }

    public int? DefaultVersion { get; init; }

    public string? DefaultDistro { get; init; }

    public List<WslDistro> Distros { get; init; } = [];

    public bool VmRunning { get; init; }

    public double? VmMemoryGb { get; init; }

    public WslConfigInfo? Config { get; init; }

    /// <summary>Docker Desktop's data disk, which holds images and volumes and isn't a distro of its own.</summary>
    public double? DockerDataDiskGb { get; init; }

    public string? DockerDataDisk { get; init; }

    /// <summary>Where new distros are installed when .wslconfig sets it ([general] distributionInstallPath).</summary>
    public string? DefaultInstallPath { get; init; }
}

public sealed record VmApp(string Name, string? Version);

public sealed record WslReport
{
    public VirtualizationInfo Virtualization { get; init; } = new();
    public WslInfo Wsl { get; init; } = new();
    public List<VmApp> VmApps { get; init; } = [];
    public double? SystemDriveFreeGb { get; init; }

    /// <summary>Known errors matching the error text passed in, with what this PC shows about each.</summary>
    public List<WslError> Error { get; init; } = [];

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>WSL, its distros and settings, virtualization, and virtual machine apps. Read-only: wsl.exe is never run.</summary>
public static class WslCollector
{
    private const string LxssKey = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    internal static readonly (string Name, string Title)[] FeatureNames =
    [
        ("VirtualMachinePlatform", "Virtual Machine Platform (WSL 2 and Docker need it)"),
        ("Microsoft-Windows-Subsystem-Linux", "Windows Subsystem for Linux"),
        ("Microsoft-Hyper-V-All", "Hyper-V"),
        ("HypervisorPlatform", "Windows Hypervisor Platform (lets VirtualBox and VMware run beside Hyper-V)"),
        ("Containers-DisposableClientVM", "Windows Sandbox"),
    ];

    public static WslReport Collect(string? error = null)
    {
        var notes = new List<string>();
        var virtualization = CollectVirtualization(notes);
        var wsl = CollectWsl(notes);
        var apps = VmApps();
        var systemFree = SystemDriveFreeGb();

        var report = new WslReport
        {
            Virtualization = virtualization,
            Wsl = wsl,
            VmApps = apps,
            SystemDriveFreeGb = systemFree,
            Notes = notes,
        };

        return report with
        {
            Problems = Problems(report),
            Findings = Findings(report),
            Error = WslErrors.Match(error).Select(e => e with { OnThisPc = Relate(e, report) }).ToList(),
        };
    }

    // ----- virtualization -----

    private static VirtualizationInfo CollectVirtualization(List<string> notes)
    {
        var cpu = Wmi.Query(Wmi.Cimv2, "SELECT VirtualizationFirmwareEnabled FROM Win32_Processor", notes, "Processor").FirstOrDefault();
        var hypervisor = Wmi.Query(Wmi.Cimv2, "SELECT HypervisorPresent FROM Win32_ComputerSystem", notes, "Computer system")
            .Select(c => Wmi.Bool(c, "HypervisorPresent")).FirstOrDefault() == true;

        var filter = string.Join(" OR ", FeatureNames.Select(f => $"Name = '{f.Name}'"));
        var installed = Wmi.Query(Wmi.Cimv2, $"SELECT Name, InstallState FROM Win32_OptionalFeature WHERE {filter}", notes, "Windows features")
            .ToDictionary(f => Wmi.Str(f, "Name") ?? "", f => Wmi.Int(f, "InstallState"), StringComparer.OrdinalIgnoreCase);
        var features = FeatureNames
            .Select(f => new WindowsFeature(f.Name, f.Title, installed.TryGetValue(f.Name, out var state) ? FeatureState(state) : "not available"))
            .ToList();

        bool? memoryIntegrity = null, credentialGuard = null;
        var guard = Wmi.Query(@"root\Microsoft\Windows\DeviceGuard", "SELECT SecurityServicesRunning FROM Win32_DeviceGuard", notes, "Device Guard").FirstOrDefault();
        if (guard is not null)
        {
            var running = Wmi.Value(guard, "SecurityServicesRunning") is Array array ? array.Cast<object>().Select(Convert.ToInt32).ToList() : [];
            credentialGuard = running.Contains(1);
            memoryIntegrity = running.Contains(2);
        }

        return new VirtualizationInfo
        {
            // While Windows' hypervisor runs, the processor reports virtualization as off to Windows itself.
            FirmwareEnabled = hypervisor ? true : cpu is null ? null : Wmi.Bool(cpu, "VirtualizationFirmwareEnabled"),
            HypervisorRunning = hypervisor,
            HypervisorLaunchType = HypervisorLaunchType(notes),
            Features = features,
            MemoryIntegrity = memoryIntegrity,
            CredentialGuard = credentialGuard,
            VmComputeExploitProtection = ExploitOverrides(Reg.Get(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\vmcompute.exe", "MitigationOptions") as byte[]),
            RestartPending = RepairCollector.RestartReasons().Count > 0,
        };
    }

    internal static string FeatureState(int? installState) => installState switch
    {
        1 => "on",
        2 => "off",
        3 => "not available",
        _ => "unknown",
    };

    /// <summary>
    /// Decodes an Image File Execution Options MitigationOptions value. Control Flow Guard is bits 40-41
    /// (1 = forced on, 2 = forced off); any other set bit is another override.
    /// </summary>
    internal static string? ExploitOverrides(byte[]? options)
    {
        if (options is null || options.All(b => b == 0))
            return null;
        var cfg = options.Length > 5 ? options[5] & 0x3 : 0;
        var others = options.Select((b, i) => i == 5 ? b & ~0x3 : b).Any(b => b != 0);
        var parts = new List<string>();
        if (cfg == 1)
            parts.Add("Control Flow Guard forced on");
        else if (cfg == 2)
            parts.Add("Control Flow Guard forced off");
        if (others)
            parts.Add("other settings overridden");
        return string.Join(", ", parts);
    }

    private static string? HypervisorLaunchType(List<string> notes)
    {
        if (!Elevation.IsElevated())
            return null;
        var result = ProcessRunner.RunSystem("bcdedit.exe", ["/enum", "{current}"], TimeSpan.FromSeconds(10), notes);
        if (result is not { Succeeded: true })
        {
            notes.Add("Couldn't read the boot configuration's hypervisor setting.");
            return null;
        }

        var line = result.Output.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("hypervisorlaunchtype", StringComparison.OrdinalIgnoreCase));
        // Not listed means the default, which is Auto.
        return line is null ? "Auto" : line.Trim()["hypervisorlaunchtype".Length..].Trim();
    }

    // ----- WSL -----

    private static WslInfo CollectWsl(List<string> notes)
    {
        var storeExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wsl.exe");
        var version = File.Exists(storeExe) ? FileVersionInfo.GetVersionInfo(storeExe).ProductVersion : null;
        var inboxExe = Path.Combine(Environment.SystemDirectory, "wsl.exe");

        var service = Wmi.Query(Wmi.Cimv2, "SELECT Name, State, StartMode FROM Win32_Service WHERE Name = 'WSLService' OR Name = 'LxssManager'", notes, "WSL service")
            .Select(s => $"{Wmi.Str(s, "Name")}: {Wmi.Str(s, "State")?.ToLowerInvariant()}, start {Wmi.Str(s, "StartMode")?.ToLowerInvariant()}")
            .FirstOrDefault();

        var distros = Distros(out var defaultName, out var defaultVersion);
        var vm = Process.GetProcessesByName("vmmemWSL");
        double? vmMemory = null;
        try
        {
            if (vm.Length > 0)
                vmMemory = Bytes.Gb(vm.Sum(p => p.WorkingSet64));
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            foreach (var p in vm)
                p.Dispose();
        }

        var configPath = WslConfigFile.DefaultPath;
        var configText = WslConfigFile.Read(configPath);
        var config = new WslConfigInfo(
            configText is not null,
            configText is null ? [] : WslConfigFile.Parse(configText).GroupBy(e => $"{e.Section}.{e.Key}", StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Value),
            configText is null ? [] : WslConfigFile.Problems(configText));
        foreach (var misnamed in new[] { ".wslconfig.txt", "wslconfig", "wslconfig.txt", ".wslconfig.ini" })
        {
            if (File.Exists(Path.Combine(Path.GetDirectoryName(configPath)!, misnamed)))
                config.Problems.Add($"There's a file named {misnamed} in your user folder; WSL only reads one named exactly .wslconfig (Notepad adds .txt unless the name is quoted when saving).");
        }

        var dockerDisks = DockerDataDisks(distros);

        return new WslInfo
        {
            Kind = version is not null ? "store" : File.Exists(inboxExe) && distros.Count + (service is null ? 0 : 1) > 0 ? "inbox" : "not installed",
            Version = version,
            Service = service,
            DefaultVersion = defaultVersion,
            DefaultDistro = defaultName,
            Distros = distros,
            VmRunning = vmMemory is not null || Process.GetProcessesByName("vmmemWSL").Length > 0,
            VmMemoryGb = vmMemory,
            Config = config,
            DockerDataDiskGb = dockerDisks.Count == 0 ? null : Bytes.Gb(dockerDisks.Sum(AllocatedBytes)),
            DockerDataDisk = dockerDisks.FirstOrDefault(),
            DefaultInstallPath = configText is null ? null : WslConfigFile.Get(configText, "general", "distributionInstallPath"),
        };
    }

    /// <summary>
    /// Docker Desktop's data disk. It sits next to Docker's own distro: when its disk image location is moved
    /// in Docker Desktop, both move, so the distro's registered folder says where the data disk is now.
    /// </summary>
    internal static List<string> DockerDataDisks(List<WslDistro> distros)
    {
        var roots = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Docker", "wsl") };
        if (distros.FirstOrDefault(d => d.Name.Equals("docker-desktop", StringComparison.OrdinalIgnoreCase))?.Location is { } main && Path.GetDirectoryName(main.TrimEnd('\\')) is { } parent)
            roots.Insert(0, parent);

        return roots.Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(root => new[] { Path.Combine(root, "disk", "docker_data.vhdx"), Path.Combine(root, "data", "ext4.vhdx"), Path.Combine(root, "docker_data.vhdx") })
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Registered distros from HKCU\...\Lxss, without starting WSL.</summary>
    internal static List<WslDistro> Distros(out string? defaultName, out int? defaultVersion)
    {
        defaultName = null;
        defaultVersion = Reg.Int(RegistryHive.CurrentUser, LxssKey, "DefaultVersion");
        var defaultGuid = Reg.Str(RegistryHive.CurrentUser, LxssKey, "DefaultDistribution");
        var distros = new List<WslDistro>();

        using var root = Reg.Open(RegistryHive.CurrentUser, LxssKey);
        if (root is null)
            return distros;

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        foreach (var guid in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(guid);
            if (key?.GetValue("DistributionName") is not string name)
                continue;

            var basePath = (key.GetValue("BasePath") as string)?.Replace(@"\\?\", "", StringComparison.Ordinal);
            var flags = key.GetValue("Flags") is int f ? f : 0;
            var wslVersion = (flags & 0x8) != 0 ? 2 : 1;
            var vhdName = key.GetValue("VhdFileName") as string ?? "ext4.vhdx";
            var diskPath = basePath is null ? null : Path.Combine(basePath, vhdName);
            var exists = wslVersion == 2 && diskPath is not null && File.Exists(diskPath);
            var isDefault = guid.Equals(defaultGuid, StringComparison.OrdinalIgnoreCase);
            if (isDefault)
                defaultName = name;

            FileAttributes? attributes = exists ? File.GetAttributes(diskPath!) : basePath is not null && Directory.Exists(basePath) ? File.GetAttributes(basePath) : null;
            distros.Add(new WslDistro(
                name,
                wslVersion,
                isDefault,
                DistroState(key.GetValue("State") as int?),
                basePath,
                exists ? Bytes.Gb(AllocatedBytes(diskPath!)) : null,
                wslVersion == 2 && !exists)
            {
                Sparse = exists ? attributes!.Value.HasFlag(FileAttributes.SparseFile) : null,
                CompressedOrEncrypted = attributes is { } a ? a.HasFlag(FileAttributes.Compressed) || a.HasFlag(FileAttributes.Encrypted) : null,
                OnSystemDrive = basePath?.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase) == true,
                DiskPath = diskPath,
            });
        }

        return distros.OrderByDescending(d => d.Default).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string DistroState(int? state) => state switch
    {
        1 => "installed",
        3 => "installing",
        4 => "uninstalling",
        5 => "converting",
        6 => "exporting",
        null => "unknown",
        _ => $"state {state}",
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetCompressedFileSizeW")]
    private static extern uint GetCompressedFileSize(string fileName, out uint high);

    /// <summary>Space a file takes on the drive (less than its length when it's sparse or compressed).</summary>
    internal static long AllocatedBytes(string path)
    {
        var low = GetCompressedFileSize(path, out var high);
        if (low == uint.MaxValue && Marshal.GetLastWin32Error() != 0)
            return new FileInfo(path).Length;
        return ((long)high << 32) | low;
    }

    private static double? SystemDriveFreeGb()
    {
        try
        {
            return Bytes.Gb(new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!).AvailableFreeSpace);
        }
        catch (IOException)
        {
            return null;
        }
    }

    // ----- virtual machine apps -----

    private static readonly (string Prefix, string Name)[] VmAppNames =
    [
        ("Oracle VirtualBox", "VirtualBox"),
        ("Oracle VM VirtualBox", "VirtualBox"),
        ("VMware Workstation", "VMware Workstation"),
        ("VMware Player", "VMware Player"),
        ("Docker Desktop", "Docker Desktop"),
        ("BlueStacks", "BlueStacks"),
        ("LDPlayer", "LDPlayer"),
        ("MEmu", "MEmu"),
        ("NoxPlayer", "NoxPlayer"),
    ];

    private static List<VmApp> VmApps()
    {
        var found = new Dictionary<string, VmApp>(StringComparer.OrdinalIgnoreCase);
        var sources = new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Registry64),
        };
        foreach (var (hive, view) in sources)
        {
            using var uninstall = Reg.Open(hive, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", view);
            if (uninstall is null)
                continue;
            foreach (var sub in uninstall.GetSubKeyNames())
            {
                using var app = uninstall.OpenSubKey(sub);
                if (app?.GetValue("DisplayName") is not string display)
                    continue;
                var match = VmAppNames.FirstOrDefault(v => display.StartsWith(v.Prefix, StringComparison.OrdinalIgnoreCase));
                if (match.Name is not null)
                    found.TryAdd(match.Name, new VmApp(match.Name, app.GetValue("DisplayVersion") as string));
            }
        }

        return found.Values.OrderBy(a => a.Name, StringComparer.Ordinal).ToList();
    }

    // ----- findings -----

    private static bool On(VirtualizationInfo v, string feature) => v.Features.Any(f => f.Name == feature && f.State == "on");

    private static bool Available(VirtualizationInfo v, string feature) => v.Features.Any(f => f.Name == feature && f.State is "on" or "off");

    /// <summary>What keeps Windows' hypervisor running, in plain words.</summary>
    internal static List<string> HypervisorUsers(VirtualizationInfo v)
    {
        var users = new List<string>();
        if (On(v, "VirtualMachinePlatform"))
            users.Add("Virtual Machine Platform (WSL 2, Docker)");
        if (On(v, "Microsoft-Hyper-V-All"))
            users.Add("Hyper-V");
        if (On(v, "Containers-DisposableClientVM"))
            users.Add("Windows Sandbox");
        if (v.MemoryIntegrity == true)
            users.Add("Memory Integrity");
        if (v.CredentialGuard == true)
            users.Add("Credential Guard");
        return users;
    }

    internal static Version? ParseVersion(string? text)
    {
        if (text is null)
            return null;
        var digits = new string(text.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray()).Trim('.');
        if (!digits.Contains('.', StringComparison.Ordinal))
            digits += ".0";
        return Version.TryParse(digits, out var v) ? v : null;
    }

    private static bool UsesWsl2(WslReport r) => r.Wsl.Distros.Any(d => d.WslVersion == 2) || r.VmApps.Any(a => a.Name == "Docker Desktop");

    /// <summary>Virtual Machine Platform alone doesn't count: it can be on with nothing installed that uses it.</summary>
    private static bool NeedsVirtualization(WslReport r) =>
        UsesWsl2(r) || On(r.Virtualization, "Microsoft-Hyper-V-All") || On(r.Virtualization, "Containers-DisposableClientVM");

    private static bool FirmwareOff(VirtualizationInfo v) => v.FirmwareEnabled == false && !v.HypervisorRunning;

    private static bool HypervisorMissing(VirtualizationInfo v) =>
        !v.HypervisorRunning && v.FirmwareEnabled != false && (On(v, "VirtualMachinePlatform") || On(v, "Microsoft-Hyper-V-All"));

    private static bool TurnedOff(VirtualizationInfo v) => string.Equals(v.HypervisorLaunchType, "Off", StringComparison.OrdinalIgnoreCase);

    /// <summary>A problem only on a PC that uses virtualization. Many PCs ship with it off and never need it.</summary>
    private const string FirmwareOffText = "Virtualization is turned off in the firmware (UEFI/BIOS), so WSL 2, Docker Desktop, Windows Sandbox and Hyper-V can't start (error 0x80370102). Turn on Intel Virtualization Technology (VT-x) or AMD SVM in the firmware setup; the agent can't change firmware settings.";

    internal static List<string> Problems(WslReport r)
    {
        var problems = new List<string>();
        var v = r.Virtualization;
        if (FirmwareOff(v) && NeedsVirtualization(r))
            problems.Add(FirmwareOffText);
        if (HypervisorMissing(v) && !v.RestartPending && TurnedOff(v))
            problems.Add("The boot configuration turns the hypervisor off (hypervisorlaunchtype Off), so WSL 2 and Docker can't start. To turn it back on, run bcdedit /set hypervisorlaunchtype auto from an elevated terminal (a boot change: the agent says so and asks first) and restart.");
        if (r.Wsl.Service is { } service && service.Contains("start disabled", StringComparison.OrdinalIgnoreCase))
            problems.Add($"The WSL service is disabled ({service}), so WSL fails with 0x80070422: services.start-type.set name={service.Split(':')[0]} start_type=Automatic.");
        foreach (var d in r.Wsl.Distros.Where(d => d.DiskMissing))
            problems.Add($"{d.Name}'s virtual disk is missing ({d.DiskPath}), so starting it fails with ERROR_FILE_NOT_FOUND (MountVhd, or MountDisk on newer WSL). If the file was moved, put it back or run wsl --import-in-place; if it's gone, wsl.distro.forget name={d.Name} removes the broken entry (that can't be undone, but nothing is left to lose).");
        return problems;
    }

    internal static List<string> Findings(WslReport r)
    {
        var findings = new List<string>();
        var v = r.Virtualization;
        var w = r.Wsl;

        if (FirmwareOff(v) && !NeedsVirtualization(r))
            findings.Add(FirmwareOffText);

        if (Available(v, "VirtualMachinePlatform") && !On(v, "VirtualMachinePlatform") && (UsesWsl2(r) || w.Kind != "not installed"))
            findings.Add("Virtual Machine Platform is off, and WSL 2 and Docker Desktop need it: wsl.feature.set feature=VirtualMachinePlatform state=on, then restart.");

        if (HypervisorMissing(v))
        {
            if (v.RestartPending)
                findings.Add("Virtualization features are on but the hypervisor isn't running yet: a restart is pending, and they start after it.");
            else if (!TurnedOff(v))
                findings.Add("Virtualization features are on but no hypervisor is running. The usual cause is the boot configuration (bcdedit /enum shows hypervisorlaunchtype; run this tool as administrator to check it).");
        }

        if (v.VmComputeExploitProtection is { } overrides)
            findings.Add($"Exploit protection has its own settings for vmcompute.exe, which starts WSL 2's virtual machine ({overrides}). Changed settings there are a known cause of error 0x80370114: in Windows Security > App & browser control > Exploit protection settings > Program settings, remove vmcompute.exe or set it back to the defaults, then restart.");

        if (w.Kind == "not installed" && (On(v, "Microsoft-Windows-Subsystem-Linux") || On(v, "VirtualMachinePlatform")))
            findings.Add("WSL's features are on but WSL itself isn't installed: wsl --install (or wsl --install --no-distribution to add a distro later).");
        else if (w.Kind == "inbox")
            findings.Add("This is the old WSL built into Windows, which no longer gets fixes: wsl.update installs the current one (wsl --update).");

        foreach (var d in w.Distros)
        {
            if (d.State is not ("installed" or "unknown"))
                findings.Add($"{d.Name} is stuck {d.State}; a restart usually clears it, otherwise reinstall it.");
            if (d.CompressedOrEncrypted == true)
                findings.Add($"{d.Name}'s disk is NTFS-compressed or encrypted, which WSL 2 disks don't support (\"virtual disk system limitation\"). Clear Compress and Encrypt in the folder's Properties > Advanced.");
        }

        if (w.Distros.Count > 0 && w.DefaultDistro is { } def && def.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(w.Distros.All(d => d.Name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase))
                ? "The only distro is Docker Desktop's internal one, and it's the default, so typing wsl opens Docker's VM rather than a Linux shell. Install a distro (wsl --install -d Ubuntu); it becomes the default."
                : $"The default distro is Docker Desktop's internal one, so typing wsl opens Docker's VM: wsl.default.set name={w.Distros.First(d => !d.Name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase)).Name}.");
        }

        var wslDisks = w.Distros.Sum(d => d.DiskGb ?? 0) + (w.DockerDataDiskGb ?? 0);
        if (r.SystemDriveFreeGb is { } free && free < 20 && wslDisks >= 10)
        {
            // Name the disks worth moving; Docker's own distros and data move in Docker Desktop.
            var movable = w.Distros.Where(d => d.OnSystemDrive && d.DiskGb >= 1 && !d.Name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase)).ToList();
            var ways = new List<string>();
            if (movable.Count > 0)
                ways.Add($"move {string.Join(" or ", movable.Select(d => $"{d.Name} ({d.DiskGb:0.#} GB)"))} to another drive with wsl.distro.move");
            if (w.DockerDataDiskGb >= 1)
                ways.Add($"move Docker's {w.DockerDataDiskGb:0.#} GB data disk in Docker Desktop under Settings > Resources > Advanced > Disk image location, and docker system df shows what fills it");
            if (ways.Count > 0)
                findings.Add($"WSL disks take {wslDisks:0.#} GB and the system drive has {free:0.#} GB free. They grow but don't shrink on their own: {string.Join("; ", ways)}.");
        }

        if (w.Config is { } config)
        {
            foreach (var problem in config.Problems)
                findings.Add($".wslconfig: {problem.TrimEnd('.')}. Set what was meant with wsl.config.set key=<name> value=<value> (for example key=memory value=8GB), which writes a valid line and keeps the old file for undo.");
            if (config.Settings.TryGetValue("wsl2.memory", out var memory) && WslConfigFile.Bytes(memory) is { } bytes && TotalMemoryBytes() is { } total && bytes > total)
                findings.Add($".wslconfig sets memory={memory}, more than this PC has; WSL caps it, but a value under the PC's memory leaves room for Windows.");
        }

        var users = HypervisorUsers(v);
        foreach (var app in r.VmApps.Where(a => a.Name is "VirtualBox" or "VMware Workstation" or "VMware Player"))
        {
            var version = ParseVersion(app.Version);
            var tooOld = app.Name == "VirtualBox" ? version is not null && version.Major < 6 : version is not null && version < new Version(15, 5, 5);
            if (!v.HypervisorRunning)
                continue;
            if (tooOld)
                findings.Add($"{app.Name} {app.Version} can't run while Windows' hypervisor is on ({string.Join(", ", users)}). Update it: {(app.Name == "VirtualBox" ? "VirtualBox 6 and later" : "VMware 15.5.5 and later")} can run beside it.");
            else
                findings.Add($"{app.Name} runs on top of Windows' hypervisor here ({string.Join(", ", users)}){(On(v, "HypervisorPlatform") ? "" : ", which needs Windows Hypervisor Platform: wsl.feature.set feature=HypervisorPlatform state=on")}. That works but is slower{(app.Name == "VirtualBox" ? " (VirtualBox shows a green turtle)" : "")}. Full speed needs every one of those off, which stops WSL 2, Docker and Sandbox. Memory Integrity should stay on: turning it off for speed lowers security.");
        }

        foreach (var app in r.VmApps.Where(a => a.Name is "BlueStacks" or "LDPlayer" or "MEmu" or "NoxPlayer"))
        {
            if (v.HypervisorRunning)
                findings.Add($"{app.Name} is installed and Windows' hypervisor is on ({string.Join(", ", users)}). Android emulators need their Hyper-V-compatible edition, or the hypervisor off.");
        }

        return findings;
    }

    private static long? TotalMemoryBytes()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? (long)status.TotalPhys : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    /// <summary>What this PC shows about a matched error.</summary>
    internal static List<string> Relate(WslError error, WslReport r)
    {
        var v = r.Virtualization;
        var facts = new List<string>();
        string Feature(string name) => v.Features.FirstOrDefault(f => f.Name == name)?.State ?? "unknown";

        switch (error.Code)
        {
            case "0x80370102":
                facts.Add(v.FirmwareEnabled switch { true => "Firmware virtualization: on.", false => "Firmware virtualization: OFF.", null => "Firmware virtualization: unknown." });
                facts.Add($"Virtual Machine Platform: {Feature("VirtualMachinePlatform")}.");
                facts.Add($"Hypervisor running: {(v.HypervisorRunning ? "yes" : "no")}{(v.HypervisorLaunchType is { } t ? $" (hypervisorlaunchtype {t})" : "")}.");
                break;
            case "0x80370114":
                facts.Add($"Virtual Machine Platform: {Feature("VirtualMachinePlatform")}; Hyper-V: {Feature("Microsoft-Hyper-V-All")}.");
                facts.Add(v.VmComputeExploitProtection is { } o ? $"vmcompute.exe exploit protection: {o}. This is the likely cause." : "vmcompute.exe has no exploit protection overrides.");
                break;
            case "0x8007019e" or "0x80040154":
                facts.Add($"Windows Subsystem for Linux feature: {Feature("Microsoft-Windows-Subsystem-Linux")}.");
                break;
            case "0x800701bc":
                facts.Add($"WSL: {r.Wsl.Kind}{(r.Wsl.Version is { } ver ? $" {ver}" : "")}.");
                break;
            case "0x80070422":
                facts.Add($"Service: {r.Wsl.Service ?? "not found"}.");
                break;
            case "MountVhd/ERROR_FILE_NOT_FOUND":
                var missing = r.Wsl.Distros.Where(d => d.DiskMissing).Select(d => d.Name).ToList();
                facts.Add(missing.Count > 0 ? $"Distros with a missing disk: {string.Join(", ", missing)}." : "Every registered distro's disk is where WSL expects it.");
                break;
            case "virtual disk system limitation":
                var packed = r.Wsl.Distros.Where(d => d.CompressedOrEncrypted == true).Select(d => d.Name).ToList();
                facts.Add(packed.Count > 0 ? $"Compressed or encrypted: {string.Join(", ", packed)}." : "No distro folder is compressed or encrypted.");
                break;
        }

        if (v.RestartPending)
            facts.Add("A restart is pending; feature changes take effect after it.");
        return facts;
    }
}
