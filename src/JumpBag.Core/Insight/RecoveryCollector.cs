using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record RecoveryVolume(
    string Drive,
    string? Label,
    string? FileSystem,
    string MediaType,
    long FreeBytes,
    string Free,
    bool IsSystemDrive,
    int? ShadowCopies,
    DateTime? NewestShadowCopy)
{
    /// <summary>What restore points and other shadow copies of this drive use, and the most they may use. Null without administrator rights, or when the drive keeps none.</summary>
    public string? ShadowStorageUsed { get; init; }
    public string? ShadowStorageLimit { get; init; }
}

/// <summary>A System Restore point: Windows' settings and system files at that time, not personal files.</summary>
public sealed record RestorePoint(int Number, string Description, DateTime? Created);

public sealed record RecoveryReport
{
    /// <summary>TRIM tells SSDs to erase deleted blocks, which usually makes deleted files on SSDs unrecoverable within minutes.</summary>
    public bool? TrimEnabled { get; init; }
    public List<RecoveryVolume> Volumes { get; init; } = [];

    /// <summary>Newest first. Null without administrator rights.</summary>
    public List<RestorePoint>? RestorePoints { get; init; }
    public long RecycleBinItems { get; init; }
    public string RecycleBinSize { get; init; } = "";
    public bool FileHistoryConfigured { get; init; }
    public bool OneDrivePresent { get; init; }
    public bool WinfrInstalled { get; init; }
    public string? WinfrPath { get; init; }
    public List<string> Notes { get; init; } = [];
}

/// <summary>Read-only facts that decide how (and whether) deleted files can be recovered.</summary>
public static class RecoveryCollector
{
    public static RecoveryReport Collect()
    {
        var notes = new List<string>();
        var mediaByDrive = MediaTypeByDrive(notes);
        var shadows = ShadowCopiesByDrive(notes);
        var storage = ShadowStorageByDrive(notes);
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        var volumes = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
            .Select(d =>
            {
                var letter = d.Name[..1].ToUpperInvariant();
                shadows.TryGetValue(letter, out var shadow);
                var space = storage.TryGetValue(letter, out var found) ? found : ((long Used, long Limit)?)null;
                return new RecoveryVolume(
                    d.Name,
                    string.IsNullOrWhiteSpace(d.VolumeLabel) ? null : d.VolumeLabel,
                    d.DriveFormat,
                    mediaByDrive.GetValueOrDefault(letter, d.DriveType == DriveType.Removable ? "removable" : "unknown"),
                    d.TotalFreeSpace,
                    Bytes.Format(d.TotalFreeSpace),
                    string.Equals(d.Name, systemDrive, StringComparison.OrdinalIgnoreCase),
                    shadow.Count,
                    shadow.Newest)
                {
                    ShadowStorageUsed = space is { } s ? Bytes.Format(s.Used) : null,
                    // "No limit" is stored as the largest number there is.
                    ShadowStorageLimit = space is { } t ? t.Limit is < 0 or > 1L << 60 ? "none" : Bytes.Format(t.Limit) : null,
                };
            })
            .ToList();

        // DisableDeleteNotification = 0 means TRIM is on (the Windows default for SSDs).
        var disableDelete = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "DisableDeleteNotification");
        bool? trim = disableDelete is null ? null : disableDelete == 0;

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var winfr = Path.Combine(local, @"Microsoft\WindowsApps\winfr.exe");
        var recycle = QueryRecycleBin();

        if (volumes.Any(v => v.MediaType == "SSD") && trim == true)
            notes.Add("TRIM is on, so deleted files on SSDs are usually erased by the drive soon after deletion. Recovery from an SSD often fails; backups and cloud copies are the best hope there.");
        if (volumes.Count(v => v.FreeBytes > 1024L * 1024 * 1024) < 2)
            notes.Add("Recovered files must go to a different drive than the one being recovered, and no second drive has much free space. Connect a USB drive.");
        notes.Add("Every write to the affected drive can overwrite deleted files. Avoid installing, downloading or saving to it until recovery is done.");

        return new RecoveryReport
        {
            TrimEnabled = trim,
            Volumes = volumes,
            RestorePoints = RestorePoints(notes),
            RecycleBinItems = recycle.Items,
            RecycleBinSize = Bytes.Format(recycle.Bytes),
            FileHistoryConfigured = File.Exists(Path.Combine(local, @"Microsoft\Windows\FileHistory\Configuration\Config1.xml")),
            OneDrivePresent = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OneDrive")),
            WinfrInstalled = File.Exists(winfr),
            WinfrPath = File.Exists(winfr) ? winfr : null,
            Notes = notes.Distinct().ToList(),
        };
    }

    private static Dictionary<string, string> MediaTypeByDrive(List<string> notes)
    {
        var disks = Wmi.Query(Wmi.Storage, "SELECT DeviceId, MediaType, BusType FROM MSFT_PhysicalDisk", notes, "Disk types")
            .Where(d => Wmi.Str(d, "DeviceId") is not null)
            .GroupBy(d => Wmi.Str(d, "DeviceId")!)
            .ToDictionary(g => g.Key, g => g.First());

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var partition in Wmi.Query(Wmi.Storage, "SELECT DriveLetter, DiskNumber FROM MSFT_Partition", notes, "Partitions"))
        {
            var letter = Wmi.Value(partition, "DriveLetter") switch
            {
                char c when c != '\0' => c.ToString(),
                ushort code when code != 0 => ((char)code).ToString(),
                _ => null,
            };
            if (letter is null || Wmi.Str(partition, "DiskNumber") is not { } disk || !disks.TryGetValue(disk, out var physical))
                continue;

            var media = SystemCollector.MediaTypeName(Wmi.Int(physical, "MediaType"));
            result[letter.ToUpperInvariant()] = Wmi.Int(physical, "BusType") == 7 ? $"{media} (USB)" : media;
        }

        return result;
    }

    private static Dictionary<string, (int? Count, DateTime? Newest)> ShadowCopiesByDrive(List<string> notes)
    {
        var shadowNotes = new List<string>();
        var copies = Wmi.Query(Wmi.Cimv2, "SELECT VolumeName, InstallDate FROM Win32_ShadowCopy", shadowNotes, "Shadow copies (previous versions)");
        if (shadowNotes.Count > 0)
        {
            notes.AddRange(shadowNotes);
            return [];
        }

        var letters = VolumeLetters(notes);

        var result = letters.Values.Distinct().ToDictionary(l => l, _ => ((int?)0, (DateTime?)null));
        foreach (var copy in copies)
        {
            if (Wmi.Str(copy, "VolumeName") is not { } volume || !letters.TryGetValue(volume, out var letter))
                continue;

            var (count, newest) = result[letter];
            var date = Wmi.Date(copy, "InstallDate");
            result[letter] = ((count ?? 0) + 1, date > newest || newest is null ? date : newest);
        }

        return result;
    }

    private static Dictionary<string, string> VolumeLetters(List<string> notes) =>
        Wmi.Query(Wmi.Cimv2, "SELECT DeviceID, DriveLetter FROM Win32_Volume", notes, "Volumes")
            .Where(v => Wmi.Str(v, "DriveLetter") is not null && Wmi.Str(v, "DeviceID") is not null)
            .ToDictionary(v => Wmi.Str(v, "DeviceID")!, v => Wmi.Str(v, "DriveLetter")![..1].ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);

    /// <summary>By the drive that the copies are of. Volume is a WMI path: Win32_Volume.DeviceID="\\\\?\\Volume{...}\\".</summary>
    private static Dictionary<string, (long Used, long Limit)> ShadowStorageByDrive(List<string> notes)
    {
        var result = new Dictionary<string, (long, long)>();
        var rows = Wmi.Query(Wmi.Cimv2, "SELECT Volume, UsedSpace, MaxSpace FROM Win32_ShadowStorage", notes, "Space used by restore points");
        var letters = rows.Count == 0 ? [] : VolumeLetters(notes);
        foreach (var row in rows)
        {
            if (VolumeIn(Wmi.Str(row, "Volume")) is { } volume && letters.TryGetValue(volume, out var letter))
                result[letter] = (Wmi.Long(row, "UsedSpace") ?? 0, Limit(Wmi.Value(row, "MaxSpace")));
        }

        return result;
    }

    internal static string? VolumeIn(string? path) =>
        path?.IndexOf("Volume{", StringComparison.OrdinalIgnoreCase) is >= 0 and var start && path.IndexOf('}', start) is > 0 and var end
            ? $@"\\?\{path[start..(end + 1)]}\"
            : null;

    /// <summary>An unsigned 64-bit number, and "no limit" is all ones, which doesn't fit a long.</summary>
    private static long Limit(object? value) => value is ulong size ? size > long.MaxValue ? long.MaxValue : (long)size : -1;

    private static List<RestorePoint>? RestorePoints(List<string> notes)
    {
        var problems = new List<string>();
        var points = Wmi.Query(@"root\default", "SELECT SequenceNumber, Description, CreationTime FROM SystemRestore", problems, "Restore points");
        notes.AddRange(problems);
        return problems.Count > 0 ? null : [.. points
            .Select(p => new RestorePoint(Wmi.Int(p, "SequenceNumber") ?? 0, Wmi.Str(p, "Description") ?? "", Wmi.Date(p, "CreationTime")))
            .OrderByDescending(p => p.Number)];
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

    private static (long Bytes, long Items) QueryRecycleBin()
    {
        var info = new ShQueryRbInfo { Size = Marshal.SizeOf<ShQueryRbInfo>() };
        return ShQueryRecycleBin(null, ref info) == 0 ? (info.Bytes, info.Items) : (0, 0);
    }
}
