using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace JumpBag.Core.Insight;

/// <summary>A driver found on the crashing thread's stack, with who made it (from the file on disk).</summary>
public sealed record StackDriver(string Name, string? Company);

/// <summary>What a small dump says about the crash, without a debugger or symbols.</summary>
public sealed record DumpAnalysis(List<StackDriver> StackDrivers, string? ProbableCause, string? Why);

/// <summary>
/// Reads small (triage) kernel dumps, the kind a blue screen leaves in C:\Windows\Minidump and Windows keeps
/// with its live kernel event reports. Such a dump holds the loaded drivers' address ranges and the crashing
/// thread's raw stack; return addresses on that stack, matched to driver ranges, name the drivers that were
/// running, as BlueScreenView does. No symbols, no network, nothing written.
/// </summary>
public static class TriageDump
{
    private const int TriageOffset = 0x2000;
    private const int DriverEntrySize = 0x90; // DUMP_DRIVER_ENTRY64: name offset (4), padding (4), KLDR_DATA_TABLE_ENTRY64 (0x88)
    private const int MaxRead = 16 * 1024 * 1024;

    internal sealed record Driver(string Name, ulong Base, uint Size)
    {
        public bool Contains(ulong address) => address >= Base && address < Base + Size;
    }

    /// <summary>Null when the file isn't a 64-bit small dump.</summary>
    public static DumpAnalysis? Analyse(string path, Func<string, string?>? company = null)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaxRead)
            return null;
        return Analyse(File.ReadAllBytes(path), company ?? CompanyOf);
    }

    internal static DumpAnalysis? Analyse(byte[] dump, Func<string, string?> company)
    {
        var span = dump.AsSpan();
        if (span.Length < TriageOffset + 0x50 || !span[..8].SequenceEqual("PAGEDU64"u8) || U32(span, 0xF98) != 4)
            return null;

        var drivers = Drivers(span);
        if (drivers is null || drivers.Count == 0)
            return null;

        var parameters = new List<ulong>(4);
        for (var i = 0; i < 4; i++)
            parameters.Add(BinaryPrimitives.ReadUInt64LittleEndian(span[(0x40 + (8 * i))..]));
        var stack = StackDriverNames(span, drivers);
        var withCompany = stack.Select(n => new StackDriver(n, company(n))).ToList();
        var (cause, why) = ProbableCause(parameters, drivers, withCompany);
        return new DumpAnalysis(withCompany, cause, why);
    }

    private static List<Driver>? Drivers(ReadOnlySpan<byte> span)
    {
        var listOffset = (int)U32(span, TriageOffset + 0x30);
        var count = (int)U32(span, TriageOffset + 0x34);
        if (count is <= 0 or > 4096 || listOffset <= 0 || listOffset + ((long)count * DriverEntrySize) > span.Length)
            return null;

        var drivers = new List<Driver>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = listOffset + (i * DriverEntrySize);
            var nameOffset = (int)U32(span, entry);
            if (nameOffset <= 0 || nameOffset + 4 > span.Length)
                continue;
            var length = (int)U32(span, nameOffset);
            if (length is <= 0 or > 260 || nameOffset + 4 + (2 * length) > span.Length)
                continue;

            // Some dumps store "\SystemRoot\System32\Drivers\x.sys" rather than "x.sys".
            var name = Path.GetFileName(Encoding.Unicode.GetString(span.Slice(nameOffset + 4, 2 * length)).TrimEnd('\0'));
            var dllBase = BinaryPrimitives.ReadUInt64LittleEndian(span[(entry + 8 + 0x30)..]);
            var size = U32(span, entry + 8 + 0x40);
            if (dllBase != 0 && size != 0)
                drivers.Add(new Driver(name, dllBase, size));
        }

        return drivers;
    }

    /// <summary>Drivers whose code addresses appear on the stack, nearest the crash first, each once.</summary>
    private static List<string> StackDriverNames(ReadOnlySpan<byte> span, List<Driver> drivers)
    {
        var offset = (int)U32(span, TriageOffset + 0x28);
        var size = (int)U32(span, TriageOffset + 0x2C);
        var names = new List<string>();
        if (offset <= 0 || size <= 0 || offset + (long)size > span.Length)
            return names;

        for (var o = offset; o + 8 <= offset + size; o += 8)
        {
            var value = BinaryPrimitives.ReadUInt64LittleEndian(span[o..]);
            if (value < 0xFFFF800000000000) // only kernel addresses can be driver code
                continue;
            if (drivers.FirstOrDefault(d => d.Contains(value)) is { } hit && !names.Contains(hit.Name, StringComparer.OrdinalIgnoreCase))
                names.Add(hit.Name);
        }

        return names;
    }

    /// <summary>Windows' kernel itself is on every stack; it's never the answer.</summary>
    internal static bool IsKernel(string name) =>
        name.Equals("ntoskrnl.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("hal.dll", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ntkrnlmp.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsMicrosoft(StackDriver d) => d.Company?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true;

    internal static (string? Cause, string? Why) ProbableCause(List<ulong> parameters, List<Driver> drivers, List<StackDriver> stack)
    {
        // A stop code parameter pointing into a driver is the most direct evidence (0xD1, 0x7E, 0x3B, 0x50 carry addresses).
        foreach (var p in parameters)
        {
            if (drivers.FirstOrDefault(d => d.Contains(p)) is { } named && !IsKernel(named.Name))
                return (named.Name, "a stop code parameter points into it");
        }

        if (stack.FirstOrDefault(d => !IsKernel(d.Name) && d.Company is not null && !IsMicrosoft(d)) is { } thirdParty)
            return (thirdParty.Name, $"the first driver on the crashing stack not made by Microsoft ({thirdParty.Company})");

        if (stack.FirstOrDefault(d => !IsKernel(d.Name)) is { } windows && Area(windows.Name) is { } area)
            return (null, $"only Windows' own drivers are on the stack ({string.Join(", ", stack.Where(d => !IsKernel(d.Name)).Take(4).Select(d => d.Name))}): {area}");
        return (null, null);
    }

    /// <summary>What a Windows driver on the stack points at, when no other company's driver is there.</summary>
    internal static string? Area(string driver)
    {
        var d = Path.GetFileNameWithoutExtension(driver).ToLowerInvariant();
        return d switch
        {
            _ when d.StartsWith("dxg", StringComparison.Ordinal) || d == "watchdog" || d.StartsWith("win32k", StringComparison.Ordinal) || d == "basicdisplay" => "the graphics stack; the GPU driver underneath is the usual cause, so update or reinstall it",
            "storport" or "stornvme" or "storahci" or "disk" or "classpnp" or "partmgr" or "volmgr" => "storage; check the disk's health and update the SSD's firmware and the storage driver",
            "ndis" or "tcpip" or "netio" or "wfplwfs" or "afd" or "netadaptercx" => "networking; update the network and Wi-Fi drivers, and suspect VPN or firewall software",
            _ when d.StartsWith("usb", StringComparison.Ordinal) || d.StartsWith("ucx", StringComparison.Ordinal) || d.StartsWith("ucm", StringComparison.Ordinal) => "USB; a USB device, hub or dock, or the chipset and USB-C firmware",
            "acpi" or "intelppm" or "amdppm" or "pci" => "firmware and power management; a BIOS or chipset driver update is the usual fix",
            "ntfs" or "fltmgr" => "the file system or a filter driver (antivirus, backup or sync tools hook in here)",
            "wdf01000" => "a driver built on Windows' driver framework; the device that driver serves is the place to look",
            _ => null,
        };
    }

    private static readonly Dictionary<string, string?> Companies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The company in a driver file's version information, from System32\drivers or System32.</summary>
    internal static string? CompanyOf(string name)
    {
        lock (Companies)
        {
            if (Companies.TryGetValue(name, out var cached))
                return cached;
        }

        string? company = null;
        var system = Environment.SystemDirectory;
        foreach (var candidate in new[] { Path.Combine(system, "drivers", name), Path.Combine(system, name) })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    company = FileVersionInfo.GetVersionInfo(candidate).CompanyName?.Trim();
                    break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unknown maker: left null.
            }
        }

        lock (Companies)
            Companies[name] = company;
        return company;
    }

    private static uint U32(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(span[offset..]);
}
