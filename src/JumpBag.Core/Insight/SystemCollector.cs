using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record SystemOverview
{
    public OsInfo? Os { get; init; }
    public ComputerInfo? Computer { get; init; }
    public CpuInfo? Cpu { get; init; }
    public MemoryInfo? Memory { get; init; }
    public List<GpuInfo> Gpus { get; init; } = [];
    public List<PhysicalDiskInfo> Disks { get; init; } = [];
    public List<VolumeInfo> Volumes { get; init; } = [];
    public List<NetworkAdapterInfo> NetworkAdapters { get; init; } = [];
    public BatteryInfo? Battery { get; init; }
    public List<string> Notes { get; init; } = [];
}

public sealed record OsInfo(
    string? Name,
    string? DisplayVersion,
    string? Build,
    string? Architecture,
    string? FirmwareType,
    DateTime? InstallDate,
    DateTime? LastBoot,
    double? UptimeHours);

public sealed record ComputerInfo(string? Manufacturer, string? Model, string? SystemType, string? BiosVersion, DateTime? BiosDate, string? SerialNumber = null, string? Family = null);

public sealed record CpuInfo(string? Name, int? Cores, int? LogicalProcessors, int? MaxClockMhz, int? LoadPercent);

public sealed record MemoryInfo(long? TotalBytes, long? AvailableBytes, int? SlotsTotal, int SlotsUsed, List<MemoryModule> Modules);

public sealed record MemoryModule(long? CapacityBytes, int? SpeedMhz, int? ConfiguredSpeedMhz, string? Manufacturer, string? PartNumber);

public sealed record GpuInfo(string? Name, string? DriverVersion, DateTime? DriverDate, long? VramBytes, string? Resolution, int? RefreshRateHz);

public sealed record PhysicalDiskInfo(string? Name, string MediaType, string BusType, long? SizeBytes, string Health, string? OperationalStatus);

public sealed record VolumeInfo(string Drive, string? Label, string? FileSystem, string Type, long TotalBytes, long FreeBytes, double FreePercent);

public sealed record NetworkAdapterInfo(
    string Name,
    string Description,
    string Type,
    string Status,
    long? SpeedMbps,
    List<string> Ipv4Addresses,
    List<string> Gateways,
    List<string> DnsServers,
    string? MacAddress = null);

public sealed record BatteryInfo(int? ChargePercent, string? Status);

public static partial class SystemCollector
{
    private const string DisplayAdapterClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public static SystemOverview Collect()
    {
        var notes = new List<string>();
        return new SystemOverview
        {
            Os = CollectOs(notes),
            Computer = CollectComputer(notes),
            Cpu = CollectCpu(notes),
            Memory = CollectMemory(notes),
            Gpus = CollectGpus(notes),
            Disks = CollectPhysicalDisks(notes),
            Volumes = CollectVolumes(),
            NetworkAdapters = CollectNetworkAdapters(),
            Battery = CollectBattery(notes),
            Notes = notes.Distinct().ToList(),
        };
    }

    /// <summary>The Windows build and the update on it, as winver shows them: 26300.9974. Null when the registry doesn't say.</summary>
    public static string? WindowsBuild()
    {
        const string currentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        var build = Reg.Str(RegistryHive.LocalMachine, currentVersion, "CurrentBuildNumber");
        return Reg.Int(RegistryHive.LocalMachine, currentVersion, "UBR") is { } ubr && build is not null ? $"{build}.{ubr}" : build;
    }

    private static OsInfo? CollectOs(List<string> notes)
    {
        var os = Wmi.Query(Wmi.Cimv2, "SELECT Caption, BuildNumber, OSArchitecture, InstallDate, LastBootUpTime FROM Win32_OperatingSystem", notes, "Operating system").FirstOrDefault();
        if (os is null)
            return null;

        const string currentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        var build = WindowsBuild() ?? Wmi.Str(os, "BuildNumber");

        var lastBoot = Wmi.Date(os, "LastBootUpTime");
        var firmware = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control", "PEFirmwareType") switch
        {
            1 => "BIOS (legacy)",
            2 => "UEFI",
            _ => null,
        };

        return new OsInfo(
            Wmi.Str(os, "Caption"),
            Reg.Str(RegistryHive.LocalMachine, currentVersion, "DisplayVersion"),
            build,
            Wmi.Str(os, "OSArchitecture"),
            firmware,
            Wmi.Date(os, "InstallDate"),
            lastBoot,
            lastBoot is { } boot ? Math.Round((DateTime.Now - boot).TotalHours, 1) : null);
    }

    private static ComputerInfo? CollectComputer(List<string> notes)
    {
        var system = Wmi.Query(Wmi.Cimv2, "SELECT Manufacturer, Model, SystemFamily, SystemType FROM Win32_ComputerSystem", notes, "Computer").FirstOrDefault();
        var bios = Wmi.Query(Wmi.Cimv2, "SELECT SMBIOSBIOSVersion, ReleaseDate, SerialNumber FROM Win32_BIOS", notes, "BIOS").FirstOrDefault();
        if (system is null && bios is null)
            return null;

        return new ComputerInfo(
            system is null ? null : Wmi.Str(system, "Manufacturer"),
            system is null ? null : Wmi.Str(system, "Model"),
            system is null ? null : Wmi.Str(system, "SystemType"),
            bios is null ? null : Wmi.Str(bios, "SMBIOSBIOSVersion"),
            bios is null ? null : Wmi.Date(bios, "ReleaseDate"),
            bios is null ? null : Wmi.Str(bios, "SerialNumber"),
            system is null ? null : Wmi.Str(system, "SystemFamily")); // the name on the lid, where the model is a code such as 82NL
    }

    private static CpuInfo? CollectCpu(List<string> notes)
    {
        var cpu = Wmi.Query(Wmi.Cimv2, "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, LoadPercentage FROM Win32_Processor", notes, "Processor").FirstOrDefault();
        return cpu is null
            ? null
            : new CpuInfo(Wmi.Str(cpu, "Name"), Wmi.Int(cpu, "NumberOfCores"), Wmi.Int(cpu, "NumberOfLogicalProcessors"), Wmi.Int(cpu, "MaxClockSpeed"), Wmi.Int(cpu, "LoadPercentage"));
    }

    private static MemoryInfo? CollectMemory(List<string> notes)
    {
        var os = Wmi.Query(Wmi.Cimv2, "SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem", notes, "Memory").FirstOrDefault();
        var modules = Wmi.Query(Wmi.Cimv2, "SELECT Capacity, Speed, ConfiguredClockSpeed, Manufacturer, PartNumber FROM Win32_PhysicalMemory", notes, "Memory modules")
            .Select(m => new MemoryModule(Wmi.Long(m, "Capacity"), Wmi.Int(m, "Speed"), Wmi.Int(m, "ConfiguredClockSpeed"), Wmi.Str(m, "Manufacturer"), Wmi.Str(m, "PartNumber")))
            .ToList();
        var slots = Wmi.Query(Wmi.Cimv2, "SELECT MemoryDevices FROM Win32_PhysicalMemoryArray", notes, "Memory slots")
            .Sum(array => Wmi.Int(array, "MemoryDevices") ?? 0);

        return new MemoryInfo(
            os is null ? null : Wmi.Long(os, "TotalVisibleMemorySize") * 1024,
            os is null ? null : Wmi.Long(os, "FreePhysicalMemory") * 1024,
            slots > 0 ? slots : null,
            modules.Count,
            modules);
    }

    private static List<GpuInfo> CollectGpus(List<string> notes)
    {
        var vram = ReadVramByAdapterName();
        return Wmi.Query(Wmi.Cimv2, "SELECT Name, DriverVersion, DriverDate, AdapterRAM, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController", notes, "Graphics")
            .Select(gpu =>
            {
                var name = Wmi.Str(gpu, "Name");
                var width = Wmi.Int(gpu, "CurrentHorizontalResolution");
                var height = Wmi.Int(gpu, "CurrentVerticalResolution");

                // AdapterRAM is a 32-bit value that caps at 4 GB; the driver's registry value is accurate.
                var memory = name is not null && vram.TryGetValue(name, out var fromRegistry) ? fromRegistry : Wmi.Long(gpu, "AdapterRAM");

                return new GpuInfo(
                    name,
                    Wmi.Str(gpu, "DriverVersion"),
                    Wmi.Date(gpu, "DriverDate"),
                    memory,
                    width is > 0 && height is > 0 ? $"{width}x{height}" : null,
                    Wmi.Int(gpu, "CurrentRefreshRate") is > 1 and var hz ? hz : null);
            })
            .ToList();
    }

    private static Dictionary<string, long> ReadVramByAdapterName()
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 16; i++)
        {
            using var key = Reg.Open(RegistryHive.LocalMachine, $@"{DisplayAdapterClass}\{i:D4}");
            if (key?.GetValue("DriverDesc") is not string name)
                continue;

            var size = key.GetValue("HardwareInformation.qwMemorySize") switch
            {
                long qword => qword,
                int dword => (uint)dword,
                byte[] { Length: >= 4 } raw => BitConverter.ToUInt32(raw, 0),
                _ => key.GetValue("HardwareInformation.MemorySize") switch
                {
                    int dword => (uint)dword,
                    byte[] { Length: >= 4 } raw => BitConverter.ToUInt32(raw, 0),
                    _ => 0L,
                },
            };

            if (size > 0)
                result.TryAdd(name, size);
        }

        return result;
    }

    internal static List<PhysicalDiskInfo> CollectPhysicalDisks(List<string> notes) =>
        Wmi.Query(Wmi.Storage, "SELECT DeviceId, FriendlyName, MediaType, BusType, Size, HealthStatus, OperationalStatus FROM MSFT_PhysicalDisk", notes, "Physical disks")
            .Select(disk => new PhysicalDiskInfo(
                Wmi.Str(disk, "FriendlyName"),
                MediaTypeName(Wmi.Int(disk, "MediaType")),
                BusTypeName(Wmi.Int(disk, "BusType")),
                Wmi.Long(disk, "Size"),
                HealthName(Wmi.Int(disk, "HealthStatus")),
                Wmi.Value(disk, "OperationalStatus") is ushort[] states ? string.Join(", ", states.Select(OperationalStatusName)) : null))
            .ToList();

    internal static List<VolumeInfo> CollectVolumes() =>
        DriveInfo.GetDrives()
            .Where(drive => drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady)
            .Select(drive => new VolumeInfo(
                drive.Name,
                string.IsNullOrWhiteSpace(drive.VolumeLabel) ? null : drive.VolumeLabel,
                drive.DriveFormat,
                drive.DriveType.ToString(),
                drive.TotalSize,
                drive.TotalFreeSpace,
                drive.TotalSize > 0 ? Math.Round(100d * drive.TotalFreeSpace / drive.TotalSize, 1) : 0))
            .ToList();

    private static List<NetworkAdapterInfo> CollectNetworkAdapters()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Where(nic => nic.OperationalStatus != OperationalStatus.NotPresent && !IsPseudoAdapter(nic))
            .Select(nic =>
            {
                var ip = nic.GetIPProperties();
                return new NetworkAdapterInfo(
                    nic.Name,
                    nic.Description,
                    nic.NetworkInterfaceType.ToString(),
                    nic.OperationalStatus.ToString(),
                    nic.Speed > 0 ? nic.Speed / 1_000_000 : null,
                    ip.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()).ToList(),
                    ip.GatewayAddresses.Select(g => g.Address.ToString()).Where(g => g != "0.0.0.0").ToList(),
                    ip.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString()).ToList(),
                    HardwareAddress.Format(nic.GetPhysicalAddress()));
            })
            .OrderBy(nic => nic.Status == nameof(OperationalStatus.Up) ? 0 : 1)
            .ToList();
    }

    /// <summary>
    /// Filter-driver bindings ("Wi-Fi-QoS Packet Scheduler-0000"), WAN miniports and similar entries
    /// are plumbing, not adapters a person would recognize.
    /// </summary>
    internal static bool IsPseudoAdapter(NetworkInterface nic) => IsPseudoAdapter(nic.Name, nic.Description);

    internal static bool IsPseudoAdapter(string name, string description) =>
        PseudoAdapterSuffix().IsMatch(name)
        || description.StartsWith("WAN Miniport", StringComparison.OrdinalIgnoreCase)
        || description.StartsWith("Microsoft Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase)
        || description.StartsWith("Microsoft Kernel Debug", StringComparison.OrdinalIgnoreCase)
        || description.StartsWith("RAS Async Adapter", StringComparison.OrdinalIgnoreCase)
        || description.StartsWith("Hyper-V Virtual Switch Extension Adapter", StringComparison.OrdinalIgnoreCase);

    [System.Text.RegularExpressions.GeneratedRegex(@"-\d{4}$")]
    private static partial System.Text.RegularExpressions.Regex PseudoAdapterSuffix();

    private static BatteryInfo? CollectBattery(List<string> notes)
    {
        var battery = Wmi.Query(Wmi.Cimv2, "SELECT EstimatedChargeRemaining, BatteryStatus FROM Win32_Battery", notes, "Battery").FirstOrDefault();
        if (battery is null)
            return null;

        var status = Wmi.Int(battery, "BatteryStatus") switch
        {
            1 => "discharging",
            2 => "on AC power",
            3 => "fully charged",
            4 => "low",
            5 => "critical",
            6 or 7 or 8 or 9 => "charging",
            { } other => $"status {other}",
            null => null,
        };
        return new BatteryInfo(Wmi.Int(battery, "EstimatedChargeRemaining"), status);
    }

    internal static string MediaTypeName(int? code) => code switch
    {
        3 => "HDD",
        4 => "SSD",
        5 => "SCM",
        _ => "unspecified",
    };

    internal static string BusTypeName(int? code) => code switch
    {
        1 => "SCSI",
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        9 => "iSCSI",
        10 => "SAS",
        11 => "SATA",
        12 => "SD",
        13 => "MMC",
        14 or 15 => "virtual",
        16 => "Storage Spaces",
        17 => "NVMe",
        null => "unknown",
        _ => $"type {code}",
    };

    internal static string HealthName(int? code) => code switch
    {
        0 => "healthy",
        1 => "warning",
        2 => "unhealthy",
        _ => "unknown",
    };

    internal static string OperationalStatusName(ushort code) => code switch
    {
        2 => "OK",
        3 => "degraded",
        4 => "stressed",
        5 => "predictive failure",
        6 => "error",
        7 => "non-recoverable error",
        10 => "stopped",
        12 => "no contact",
        13 => "lost communication",
        _ => $"status {code}",
    };
}
