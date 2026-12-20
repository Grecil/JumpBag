using System.Management;
using System.Runtime.InteropServices;

namespace JumpBag.Core.Insight;

public sealed record DiskHealth(
    string? Name,
    string MediaType,
    string Health,
    string? OperationalStatus,
    int? TemperatureC,
    int? WearPercent,
    long? PowerOnHours,
    long? ReadErrors,
    long? WriteErrors);

public sealed record BatteryHealth(long? DesignCapacityMwh, long? FullChargeCapacityMwh, double? WearPercent, int? CycleCount);

public sealed record ReliabilityEvent(DateTime Time, string Kind, string? Product, string? Message);

public sealed record CrashCount(string Product, int Count);

public sealed record ReliabilitySummary
{
    public double? StabilityIndex { get; init; }
    public int AppCrashes { get; init; }
    public int AppHangs { get; init; }
    public int BlueScreens { get; init; }
    public int UnexpectedShutdowns { get; init; }
    /// <summary>Windows and driver updates that failed to install.</summary>
    public int FailedUpdates { get; init; }

    /// <summary>Microsoft Store app updates that failed. Usually harmless: the app was open, and Windows retries.</summary>
    public int FailedAppUpdates { get; init; }
    public List<CrashCount> MostCrashingApps { get; init; } = [];

    /// <summary>Crashes grouped by app, faulting module and exception code, with what each usually means.</summary>
    public List<AppCrashCause> CrashCauses { get; init; } = [];
    public List<ReliabilityEvent> Recent { get; init; } = [];
}

public sealed record HealthReport
{
    public List<DiskHealth> Disks { get; init; } = [];
    public BatteryHealth? Battery { get; init; }
    public ReliabilitySummary? Reliability { get; init; }
    public List<string> Notes { get; init; } = [];
}

public static partial class HealthCollector
{
    public static HealthReport Collect(int days = 30)
    {
        var notes = new List<string>();
        return new HealthReport
        {
            Disks = Disks(notes),
            Battery = Battery(notes),
            Reliability = Reliability(days, notes),
            Notes = notes.Distinct().ToList(),
        };
    }

    private static List<DiskHealth> Disks(List<string> notes)
    {
        var disks = Wmi.Query(Wmi.Storage, "SELECT * FROM MSFT_PhysicalDisk", notes, "Disk health");
        var missingCounters = 0;

        var result = disks.Select(disk =>
        {
            var counter = ReliabilityCounter(disk, notes);
            if (counter is null)
                missingCounters++;
            var temperature = counter is null ? null : Wmi.Int(counter, "Temperature");
            return new DiskHealth(
                Wmi.Str(disk, "FriendlyName"),
                SystemCollector.MediaTypeName(Wmi.Int(disk, "MediaType")),
                SystemCollector.HealthName(Wmi.Int(disk, "HealthStatus")),
                Wmi.Value(disk, "OperationalStatus") is ushort[] states ? string.Join(", ", states.Select(SystemCollector.OperationalStatusName)) : null,
                temperature is > 0 ? temperature : null,
                counter is null ? null : Wmi.Int(counter, "Wear"),
                counter is null ? null : Wmi.Long(counter, "PowerOnHours"),
                counter is null ? null : Wmi.Long(counter, "ReadErrorsTotal"),
                counter is null ? null : Wmi.Long(counter, "WriteErrorsTotal"));
        }).ToList();

        // Without admin rights Windows returns no counters rather than an access error.
        if (missingCounters > 0 && !notes.Any(n => n.StartsWith("Disk reliability", StringComparison.Ordinal)))
        {
            notes.Add(Elevation.IsElevated()
                ? "Disk reliability counters (temperature, wear, errors): not reported by this drive or its driver."
                : "Disk reliability counters (temperature, wear, errors): needs administrator rights.");
        }

        return result;
    }

    /// <summary>
    /// Reliability counters are only reachable from their disk (Get-PhysicalDisk | Get-StorageReliabilityCounter);
    /// a direct query of the class usually returns nothing.
    /// </summary>
    private static ManagementBaseObject? ReliabilityCounter(ManagementBaseObject disk, List<string> notes)
    {
        if (disk is not ManagementObject physicalDisk)
            return null;

        try
        {
            using var related = physicalDisk.GetRelated("MSFT_StorageReliabilityCounter");
            return related.Cast<ManagementBaseObject>().FirstOrDefault();
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AccessDenied)
        {
            notes.Add("Disk reliability counters (temperature, wear, errors): needs administrator rights.");
        }
        catch (UnauthorizedAccessException)
        {
            notes.Add("Disk reliability counters (temperature, wear, errors): needs administrator rights.");
        }
        catch (Exception ex) when (ex is ManagementException or COMException)
        {
            notes.Add("Disk reliability counters (temperature, wear, errors): not available on this PC.");
        }

        return null;
    }

    private static BatteryHealth? Battery(List<string> notes)
    {
        var batteryNotes = new List<string>();
        var design = Wmi.Query(Wmi.Wmi32, "SELECT DesignedCapacity FROM BatteryStaticData", batteryNotes, "Battery capacity").FirstOrDefault();
        var full = Wmi.Query(Wmi.Wmi32, "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", batteryNotes, "Battery capacity").FirstOrDefault();
        var cycles = Wmi.Query(Wmi.Wmi32, "SELECT CycleCount FROM BatteryCycleCount", batteryNotes, "Battery cycles").FirstOrDefault();

        if (design is null && full is null)
        {
            // Desktops have no battery; only report the problem on machines that do.
            if (Wmi.Query(Wmi.Cimv2, "SELECT Name FROM Win32_Battery", notes, "Battery").Count > 0)
                notes.AddRange(batteryNotes);
            return null;
        }

        var designMwh = design is null ? null : Wmi.Long(design, "DesignedCapacity");
        var fullMwh = full is null ? null : Wmi.Long(full, "FullChargedCapacity");
        return new BatteryHealth(
            designMwh,
            fullMwh,
            designMwh is > 0 && fullMwh is { } f ? Math.Round(100 - 100d * f / designMwh.Value, 1) : null,
            cycles is null ? null : Wmi.Int(cycles, "CycleCount") is > 0 and var c ? c : null);
    }

    private static ReliabilitySummary? Reliability(int days, List<string> notes)
    {
        var since = Wmi.Dmtf(DateTime.Now.AddDays(-days));
        var stability = Wmi.Query(Wmi.Cimv2, $"SELECT SystemStabilityIndex, TimeGenerated FROM Win32_ReliabilityStabilityMetrics WHERE TimeGenerated > '{Wmi.Dmtf(DateTime.Now.AddDays(-3))}'", notes, "Stability index")
            .Select(m => (Time: Wmi.Date(m, "TimeGenerated"), Index: Wmi.Value(m, "SystemStabilityIndex") is double d ? d : (double?)null))
            .Where(m => m.Time is not null && m.Index is not null)
            .OrderByDescending(m => m.Time)
            .FirstOrDefault();

        var records = Wmi.Query(Wmi.Cimv2, $"SELECT SourceName, EventIdentifier, ProductName, Message, TimeGenerated FROM Win32_ReliabilityRecords WHERE TimeGenerated > '{since}'", notes, "Reliability history")
            .Select(r => new
            {
                Time = Wmi.Date(r, "TimeGenerated") ?? DateTime.MinValue,
                Kind = Classify(Wmi.Str(r, "SourceName"), Wmi.Long(r, "EventIdentifier"), Wmi.Str(r, "ProductName")),
                Product = Wmi.Str(r, "ProductName"),
                Message = Wmi.Str(r, "Message"),
            })
            .Where(r => r.Kind is not null)
            .ToList();

        if (records.Any(r => r.Kind == "blue screen") && records.Any(r => r.Kind == "unexpected shutdown"))
            notes.Add("Windows records an unexpected shutdown after a blue screen too, so one crash can be in both counts. get_crash_history tells them apart.");

        var causes = records.Any(r => r.Kind == "app crash") ? AppCrashCauses.Collect(days, notes) : [];
        if (stability.Index is null && records.Count == 0)
            return null;

        return new ReliabilitySummary
        {
            StabilityIndex = stability.Index is { } index ? Math.Round(index, 1) : null,
            AppCrashes = records.Count(r => r.Kind == "app crash"),
            CrashCauses = causes,
            AppHangs = records.Count(r => r.Kind == "app hang"),
            BlueScreens = records.Count(r => r.Kind == "blue screen"),
            UnexpectedShutdowns = records.Count(r => r.Kind == "unexpected shutdown"),
            FailedUpdates = records.Count(r => r.Kind == "failed update"),
            FailedAppUpdates = records.Count(r => r.Kind == "failed app update"),
            MostCrashingApps = records
                .Where(r => r.Kind is "app crash" or "app hang" && r.Product is not null)
                .GroupBy(r => r.Product!)
                .Select(g => new CrashCount(g.Key, g.Count()))
                .OrderByDescending(g => g.Count)
                .Take(5)
                .ToList(),
            Recent = records
                .OrderByDescending(r => r.Time)
                .Take(15)
                .Select(r => new ReliabilityEvent(r.Time, r.Kind!, r.Product, Truncate(r.Message, 300)))
                .ToList(),
        };
    }

    internal static string? Classify(string? source, long? eventId, string? product = null) => (source, eventId) switch
    {
        ("Application Error", 1000) => "app crash",
        ("Application Hang", 1002) => "app hang",
        ("Microsoft-Windows-WER-SystemErrorReporting", 1001) => "blue screen",
        ("EventLog", 6008) => "unexpected shutdown",
        ("Microsoft-Windows-WindowsUpdateClient", 20) => IsStoreApp(product) ? "failed app update" : "failed update",
        _ => null,
    };

    /// <summary>Store app updates are named by their 12-character Store ID, such as "9NMPJ99VJBWV-Microsoft.YourPhone".</summary>
    internal static bool IsStoreApp(string? product) => product is not null && StoreProductPattern().IsMatch(product);

    [System.Text.RegularExpressions.GeneratedRegex(@"^9[A-Z0-9]{11}-")]
    private static partial System.Text.RegularExpressions.Regex StoreProductPattern();

    private static string? Truncate(string? text, int max) =>
        text is null || text.Length <= max ? text : text[..max] + "...";
}
