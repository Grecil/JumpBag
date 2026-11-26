using System.Globalization;
using System.Xml.Linq;

namespace JumpBag.Core.Insight;

/// <summary>A partition Windows needs to boot or recover: the EFI system partition, System Reserved or the recovery partition.</summary>
public sealed record BootPartition(
    string Role,
    int Disk,
    int Partition,
    string Size,
    string? Free,
    long? FreeBytes,
    bool HoldsWinRe);

/// <summary>Windows RE (the recovery environment behind Startup Repair and Reset this PC) and the partitions it and booting depend on.</summary>
public sealed record RecoveryEnvironment
{
    /// <summary>Null when ReAgent.xml couldn't be read (it needs administrator rights).</summary>
    public bool? WinReEnabled { get; init; }

    /// <summary>"recovery partition", "the Windows partition" or null when unknown.</summary>
    public string? WinReOn { get; init; }

    public List<BootPartition> Partitions { get; init; } = [];
}

/// <summary>
/// Reads where Windows RE lives and how full the partitions around booting are. Too little room there is
/// behind "We couldn't update the system reserved partition" and the 0x80070643 failures of WinRE updates
/// (KB5034441). Language-independent: ReAgent.xml and the storage WMI classes, not reagentc's output.
/// </summary>
public static class BootPartitions
{
    private const string EfiGuid = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    private const string RecoveryGuid = "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}";
    private const int MbrRecoveryType = 0x27;

    /// <summary>Free space WinRE updates need on its partition (Microsoft's guidance for KB5034441 is 250 MB).</summary>
    public const long WinReUpdateBytes = 250L * 1024 * 1024;

    /// <summary>Free space feature updates need on the EFI or System Reserved partition.</summary>
    public const long BootUpdateBytes = 15L * 1024 * 1024;

    public sealed record WinReConfig(bool Enabled, string? Path, long? Offset);

    private sealed record RawPartition(int Disk, int Number, long Offset, long Size, string? GptType, int? MbrType, bool IsActive, bool IsSystem, List<string> AccessPaths);

    public static RecoveryEnvironment Collect(ICollection<string> notes)
    {
        var config = ReadConfig(notes);
        var volumes = Wmi.Query(Wmi.Storage, "SELECT Path, SizeRemaining FROM MSFT_Volume", notes, "Volumes")
            .Where(v => Wmi.Str(v, "Path") is not null)
            .GroupBy(v => Wmi.Str(v, "Path")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Convert.ToInt64(g.First()["SizeRemaining"] ?? 0L, CultureInfo.InvariantCulture), StringComparer.OrdinalIgnoreCase);

        var partitions = Wmi.Query(Wmi.Storage, "SELECT DiskNumber, PartitionNumber, Offset, Size, GptType, MbrType, IsActive, IsSystem, AccessPaths FROM MSFT_Partition", notes, "Partitions")
            .Select(p => new RawPartition(
                Convert.ToInt32(p["DiskNumber"] ?? 0, CultureInfo.InvariantCulture),
                Convert.ToInt32(p["PartitionNumber"] ?? 0, CultureInfo.InvariantCulture),
                Convert.ToInt64(p["Offset"] ?? 0L, CultureInfo.InvariantCulture),
                Convert.ToInt64(p["Size"] ?? 0L, CultureInfo.InvariantCulture),
                Wmi.Str(p, "GptType"),
                p["MbrType"] is { } mbr ? Convert.ToInt32(mbr, CultureInfo.InvariantCulture) : null,
                p["IsActive"] is true,
                p["IsSystem"] is true,
                (p["AccessPaths"] as string[] ?? []).ToList()))
            .ToList();

        return Describe(config, partitions.Select(p => (p, Free(p, volumes))).ToList());
    }

    private static long? Free(RawPartition partition, Dictionary<string, long> volumes) =>
        partition.AccessPaths.Select(path => volumes.TryGetValue(path, out var free) ? free : (long?)null).FirstOrDefault(free => free is not null);

    private static RecoveryEnvironment Describe(WinReConfig? config, List<(RawPartition Partition, long? Free)> partitions)
    {
        var boot = new List<BootPartition>();
        string? winReOn = null;
        foreach (var (p, free) in partitions)
        {
            var holdsWinRe = config?.Offset is { } offset && offset == p.Offset;
            var role = string.Equals(p.GptType, EfiGuid, StringComparison.OrdinalIgnoreCase) ? "EFI system partition"
                : string.Equals(p.GptType, RecoveryGuid, StringComparison.OrdinalIgnoreCase) || p.MbrType == MbrRecoveryType ? "recovery partition"
                : p.GptType is null && p.IsActive && p.Size < 1024L * 1024 * 1024 ? "System Reserved partition"
                : null;
            if (holdsWinRe)
                winReOn = role is "recovery partition" ? role : p.AccessPaths.Any(a => a.Length == 3 && a.EndsWith(@":\", StringComparison.Ordinal)) ? "the Windows partition" : role ?? "another partition";
            if (role is null)
                continue;

            boot.Add(new BootPartition(role, p.Disk, p.Number, Bytes.Format(p.Size), free is { } f ? Bytes.Format(f) : null, free, holdsWinRe));
        }

        return new RecoveryEnvironment { WinReEnabled = config?.Enabled, WinReOn = winReOn, Partitions = boot };
    }

    /// <summary>ReAgent.xml: InstallState 1 means WinRE is on; WinreLocation's offset is where its partition starts on the disk.</summary>
    internal static WinReConfig? ParseConfig(string xml)
    {
        var doc = XDocument.Parse(xml);
        var state = doc.Root?.Element("InstallState")?.Attribute("state")?.Value;
        var location = doc.Root?.Element("WinreLocation");
        if (state is null)
            return null;

        long? offset = long.TryParse(location?.Attribute("offset")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) && o > 0 ? o : null;
        var path = location?.Attribute("path")?.Value;
        return new WinReConfig(state == "1", string.IsNullOrEmpty(path) ? null : path, offset);
    }

    private static WinReConfig? ReadConfig(ICollection<string> notes)
    {
        var file = Path.Combine(Environment.SystemDirectory, "Recovery", "ReAgent.xml");
        try
        {
            return File.Exists(file) ? ParseConfig(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            notes.Add("Whether Windows RE is on needs administrator rights (ReAgent.xml).");
            return null;
        }
    }

    internal static RecoveryEnvironment DescribeForTests(WinReConfig? config, List<(int Disk, int Number, long Offset, long Size, string? GptType, int? MbrType, bool IsActive, string[] AccessPaths, long? Free)> partitions) =>
        Describe(config, partitions.Select(p => (new RawPartition(p.Disk, p.Number, p.Offset, p.Size, p.GptType, p.MbrType, p.IsActive, false, [.. p.AccessPaths]), p.Free)).ToList());

    public static List<string> Findings(RecoveryEnvironment recovery)
    {
        var findings = new List<string>();
        if (recovery.WinReEnabled == false)
        {
            findings.Add("Windows RE is turned off, so Startup Repair, Reset this PC from the recovery menu and other recovery tools won't start, and updates to it fail (often 0x80070643). 'reagentc /enable' in an elevated terminal turns it back on if its image is still there.");
        }

        foreach (var p in recovery.Partitions)
        {
            if (p.HoldsWinRe && p.FreeBytes < WinReUpdateBytes)
            {
                findings.Add($"The recovery partition holding Windows RE (disk {p.Disk}, partition {p.Partition}) has only {p.Free} free; WinRE updates need about 250 MB and otherwise fail with 0x80070643 (KB5034441). The fix is to shrink the Windows partition and grow this one (Microsoft KB5028997), a manual change best done with a backup.");
            }
            else if (p.Role is "EFI system partition" or "System Reserved partition" && p.FreeBytes < BootUpdateBytes)
            {
                findings.Add($"The {p.Role} (disk {p.Disk}, partition {p.Partition}) has only {p.Free} free. Feature updates need about 15 MB there and otherwise fail with \"We couldn't update the system reserved partition\" (0x800f0922 or 0xc1900104). Old fonts or vendor files there are usually what fills it.");
            }
        }

        return findings;
    }
}
