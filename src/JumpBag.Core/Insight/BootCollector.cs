using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record BootRecord(DateTime Time, double BootSeconds, double MainPathSeconds, double PostBootSeconds);

public sealed record SlowBootItem(string Kind, string Name, int Occurrences, double TotalDelaySeconds, double WorstDelaySeconds);

public sealed record BootReport
{
    public DateTime? LastBoot { get; init; }
    public double? UptimeHours { get; init; }
    public bool? FastStartupEnabled { get; init; }
    public int? BootsLast30Days { get; init; }
    public int EnabledStartupItems { get; init; }
    public double? MedianBootSeconds { get; init; }
    public List<BootRecord> RecentBoots { get; init; } = [];
    public List<SlowBootItem> SlowItems { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public static class BootCollector
{
    private const string DiagnosticsLog = "Microsoft-Windows-Diagnostics-Performance/Operational";
    private static readonly XNamespace EventNs = "http://schemas.microsoft.com/win/2004/08/events/event";

    public static BootReport Collect()
    {
        var notes = new List<string>();
        var os = Wmi.Query(Wmi.Cimv2, "SELECT LastBootUpTime FROM Win32_OperatingSystem", notes, "Last boot").FirstOrDefault();
        var lastBoot = os is null ? null : Wmi.Date(os, "LastBootUpTime");

        // Fast Startup only works when hibernation is enabled; the setting alone can be misleading.
        var fastStartupSetting = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled");
        var hibernation = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled") is { } enabled
            ? enabled == 1
            : File.Exists(Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "hiberfil.sys"));
        bool? fastStartup = fastStartupSetting is null ? null : fastStartupSetting == 1 && hibernation;
        if (fastStartupSetting == 1 && !hibernation)
            notes.Add("Fast Startup is switched on in settings but inactive, because hibernation is turned off.");

        var boots = new List<BootRecord>();
        var slow = new List<(string Kind, string Name, double Delay)>();
        var problems = notes.Count;
        ReadDiagnostics(boots, slow, notes);

        if (notes.Count == problems && Untimed(lastBoot, boots.Count > 0 ? boots[0].Time : null, DateTime.Now) is { } untimed)
            notes.Add(untimed);

        var thirtyDays = "TimeCreated[timediff(@SystemTime) <= 2592000000]";
        var bootCount = CountSystemEvents($"*[System[Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12 and {thirtyDays}]]", notes);

        if (fastStartup == true)
            notes.Add("Fast Startup is on: Shut down hibernates the kernel instead of fully restarting. Uptime keeps growing across shutdowns; only Restart resets it.");

        var sorted = boots.Select(b => b.BootSeconds).Order().ToList();
        return new BootReport
        {
            LastBoot = lastBoot,
            UptimeHours = lastBoot is { } boot ? Math.Round((DateTime.Now - boot).TotalHours, 1) : null,
            FastStartupEnabled = fastStartup,
            BootsLast30Days = bootCount,
            EnabledStartupItems = StartupCollector.Collect().EnabledCount,
            MedianBootSeconds = sorted.Count > 0 ? sorted[sorted.Count / 2] : null,
            RecentBoots = boots.Take(10).ToList(),
            SlowItems = slow
                .GroupBy(item => (item.Kind, item.Name))
                .Select(group => new SlowBootItem(
                    group.Key.Kind,
                    group.Key.Name,
                    group.Count(),
                    Math.Round(group.Sum(item => item.Delay), 1),
                    Math.Round(group.Max(item => item.Delay), 1)))
                .OrderByDescending(item => item.TotalDelaySeconds)
                .Take(20)
                .ToList(),
            Notes = notes,
        };
    }

    /// <summary>Windows doesn't time every start, so the newest timed one can be weeks old and say nothing about the last.</summary>
    internal static string? Untimed(DateTime? lastBoot, DateTime? newestTimed, DateTime now)
    {
        if (newestTimed is null)
            return "Windows timed no start in the last 90 days, so there are no times to show.";
        if (lastBoot is not { } last || last <= newestTimed)
            return null;
        var missing = now - last < TimeSpan.FromMinutes(15) ? "hasn't timed the last start yet" : "didn't time the last start";
        return $"Windows {missing} ({last:yyyy-MM-dd HH:mm}): the newest one that it timed is from {newestTimed:yyyy-MM-dd HH:mm}. The times here are from that start and earlier ones.";
    }

    private static void ReadDiagnostics(List<BootRecord> boots, List<(string Kind, string Name, double Delay)> slow, List<string> notes)
    {
        // Event 100 is a boot's timing; 101-110 name what made a boot slower than usual. Last 90 days.
        var query = new EventLogQuery(DiagnosticsLog, PathType.LogName,
            "*[System[(EventID>=100 and EventID<=110) and TimeCreated[timediff(@SystemTime) <= 7776000000]]]")
        {
            ReverseDirection = true,
        };

        try
        {
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    var data = EventData(record);
                    var time = record.TimeCreated ?? DateTime.MinValue;
                    if (record.Id == 100)
                    {
                        boots.Add(new BootRecord(time, Seconds(data, "BootTime"), Seconds(data, "MainPathBootTime"), Seconds(data, "BootPostBootTime")));
                        continue;
                    }

                    var name = data.GetValueOrDefault("FriendlyName") is { Length: > 0 } friendly ? friendly : data.GetValueOrDefault("Name") ?? KindOf(record.Id);
                    slow.Add((KindOf(record.Id), name, Seconds(data, "DegradationTime")));
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            notes.Add("Boot timing and the list of what slowed each boot need administrator rights: start a session ('jumpbag session start', one UAC prompt) and run 'jumpbag snapshot --only boot', or use an elevated terminal.");
        }
        catch (EventLogException ex)
        {
            notes.Add($"Boot timing log is not available ({ex.Message.Trim()}).");
        }
    }

    private static int? CountSystemEvents(string xpath, List<string> notes)
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath));
            var count = 0;
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                record.Dispose();
                count++;
            }

            return count;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or EventLogException)
        {
            notes.Add("The System event log could not be read.");
            return null;
        }
    }

    private static Dictionary<string, string> EventData(EventRecord record)
    {
        var xml = XDocument.Parse(record.ToXml());
        return xml.Descendants(EventNs + "Data")
            .Where(d => d.Attribute("Name") is not null)
            .GroupBy(d => d.Attribute("Name")!.Value)
            .ToDictionary(g => g.Key, g => g.First().Value);
    }

    private static double Seconds(Dictionary<string, string> data, string name) =>
        data.TryGetValue(name, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
            ? Math.Round(ms / 1000, 1)
            : 0;

    internal static string KindOf(int eventId) => eventId switch
    {
        101 => "app",
        102 => "driver",
        103 => "service",
        104 => "core system",
        105 => "foreground optimization",
        106 => "background optimization",
        107 => "machine policy",
        108 => "user policy",
        109 => "device",
        110 => "session manager",
        _ => $"event {eventId}",
    };
}
