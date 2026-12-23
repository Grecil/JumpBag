using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace JumpBag.Core.Insight;

public sealed record SleepStates(bool Sleep, bool ModernStandby, bool Hibernate, bool HibernateFile, bool FastStartup);

public sealed record PowerPlan(string? Name, int? ProcessorMaxPluggedIn, int? ProcessorMaxOnBattery, int? ProcessorMinPluggedIn, int? ProcessorMinOnBattery, string? WakeTimersPluggedIn, string? WakeTimersOnBattery);

public sealed record ProcessorSpeed(int? PercentOfMaximum, int? BaseMHz, int? PerformancePercent, int? LimitPercent, int? LimitFlags);

public sealed record ThermalZone(string Name, double? Celsius, int? PassiveLimitPercent, int? ThrottleReasons);

public sealed record Wake(DateTime SleptAt, DateTime WokeAt, string State, string? Source, string? TimerOwner);

public sealed record SleepBlocker(string Kind, string Type, string Name, string? Reason);

public sealed record PowerReport
{
    public bool OnBattery { get; init; }
    public int? BatteryPercent { get; init; }
    public SleepStates? SleepStates { get; init; }
    public PowerPlan? Plan { get; init; }
    public ProcessorSpeed? Processor { get; init; }
    public List<ThermalZone> ThermalZones { get; init; } = [];
    public List<Wake> RecentWakes { get; init; } = [];
    public List<string> DevicesThatCanWake { get; init; } = [];
    public List<string> TasksThatCanWake { get; init; } = [];
    public List<SleepBlocker> SleepBlockers { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Sleep, wake and processor throttling: which sleep states work, what woke the PC lately, what may wake
/// it, what keeps it awake now, how the plan limits the processor, and whether Windows is holding the
/// processor back. Read-only; nothing parses translated powercfg text except /requests, whose section
/// names are fixed.
/// </summary>
public static class PowerCollector
{
    private static readonly Guid ProcessorGroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid ProcessorMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid ProcessorMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid SleepGroup = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    private static readonly Guid WakeTimers = new("bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d");

    public static PowerReport Collect(int wakeDays = 14)
    {
        var notes = new List<string>();
        var (onBattery, percent) = Battery();
        var report = new PowerReport
        {
            OnBattery = onBattery,
            BatteryPercent = percent,
            SleepStates = States(notes),
            Plan = Plan(notes),
            Processor = Processor(notes),
            ThermalZones = Thermal(notes),
            RecentWakes = Wakes(wakeDays, notes),
            DevicesThatCanWake = WakeDevices(notes),
            TasksThatCanWake = WakeTasks(notes),
            SleepBlockers = Blockers(notes),
            Notes = notes,
        };
        return report with { Findings = Findings(report) };
    }

    // ----- battery and sleep states -----

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, IntPtr input, int inputLength, byte[] output, int outputLength);

    private static (bool OnBattery, int? Percent) Battery()
    {
        if (!GetSystemPowerStatus(out var status))
            return (false, null);
        var hasBattery = (status.BatteryFlag & 128) == 0 && status.BatteryFlag != 255;
        return (status.ACLineStatus == 0, hasBattery && status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null);
    }

    /// <summary>Whether Windows offers hibernation here (S4, or a hibernation file); null when it didn't say.</summary>
    public static bool? HibernationSupported() => States([]) is { } s ? s.Hibernate || s.HibernateFile : null;

    /// <summary>SYSTEM_POWER_CAPABILITIES, read as bytes: S3 at 5, S4 at 6, the hibernation file at 8, Fast Startup (Hiberboot) at 18, Modern Standby (AoAc) at 20.</summary>
    private static SleepStates? States(List<string> notes)
    {
        var buffer = new byte[128];
        if (CallNtPowerInformation(4 /* SystemPowerCapabilities */, IntPtr.Zero, 0, buffer, buffer.Length) != 0)
        {
            notes.Add("Windows didn't report which sleep states this PC supports.");
            return null;
        }

        return new SleepStates(Sleep: buffer[5] != 0, ModernStandby: buffer[20] != 0, Hibernate: buffer[6] != 0, HibernateFile: buffer[8] != 0, FastStartup: buffer[18] != 0);
    }

    // ----- power plan -----

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, IntPtr group, IntPtr setting, byte[]? buffer, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static PowerPlan? Plan(List<string> notes)
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var pointer) != 0)
        {
            notes.Add("The active power plan couldn't be read.");
            return null;
        }

        var scheme = Marshal.PtrToStructure<Guid>(pointer);
        LocalFree(pointer);

        uint size = 0;
        PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, null, ref size);
        string? name = null;
        if (size > 0)
        {
            var buffer = new byte[size];
            if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) == 0)
                name = System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0');
        }

        int? Read(bool ac, Guid group, Guid setting)
        {
            var g = group;
            var s = setting;
            var result = ac ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref g, ref s, out var value) : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref g, ref s, out value);
            return result == 0 ? (int)value : null;
        }

        static string? Wake(int? value) => value switch { 0 => "off", 1 => "on", 2 => "important only", _ => null };
        return new PowerPlan(name,
            Read(true, ProcessorGroup, ProcessorMax), Read(false, ProcessorGroup, ProcessorMax),
            Read(true, ProcessorGroup, ProcessorMin), Read(false, ProcessorGroup, ProcessorMin),
            Wake(Read(true, SleepGroup, WakeTimers)), Wake(Read(false, SleepGroup, WakeTimers)));
    }

    // ----- processor and temperatures (performance counters through WMI) -----

    private static ProcessorSpeed? Processor(List<string> notes)
    {
        var total = Wmi.Query(Wmi.Cimv2,
            "SELECT PercentofMaximumFrequency, ProcessorFrequency, PercentProcessorPerformance, PercentPerformanceLimit, PerformanceLimitFlags FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name = '_Total'",
            notes, "Processor speed").FirstOrDefault();
        return total is null ? null : new ProcessorSpeed(
            Wmi.Int(total, "PercentofMaximumFrequency"), Wmi.Int(total, "ProcessorFrequency"), Wmi.Int(total, "PercentProcessorPerformance"),
            Wmi.Int(total, "PercentPerformanceLimit"), Wmi.Int(total, "PerformanceLimitFlags"));
    }

    private static List<ThermalZone> Thermal(List<string> notes) =>
        Wmi.Query(Wmi.Cimv2, "SELECT Name, HighPrecisionTemperature, PercentPassiveLimit, ThrottleReasons FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation", notes, "Temperatures")
            .Select(z => new ThermalZone(
                (Wmi.Str(z, "Name") ?? "").Replace(@"\_TZ.", "", StringComparison.Ordinal),
                Wmi.Long(z, "HighPrecisionTemperature") is { } tenthsKelvin and > 0 ? Math.Round((tenthsKelvin / 10.0) - 273.15, 1) : null,
                Wmi.Int(z, "PercentPassiveLimit"),
                Wmi.Int(z, "ThrottleReasons")))
            .ToList();

    // ----- wakes -----

    private static readonly XNamespace EventNs = "http://schemas.microsoft.com/win/2004/08/events/event";

    /// <summary>Power-Troubleshooter event 1: each return from sleep or hibernation, with what woke it.</summary>
    private static List<Wake> Wakes(int days, List<string> notes)
    {
        var wakes = new List<Wake>();
        var query = new EventLogQuery("System", PathType.LogName,
            $"*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1 and TimeCreated[timediff(@SystemTime) <= {(long)days * 86_400_000}]]]")
        {
            ReverseDirection = true,
        };
        try
        {
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null && wakes.Count < 30; record = reader.ReadEvent())
            {
                using (record)
                {
                    var data = XDocument.Parse(record.ToXml()).Descendants(EventNs + "Data")
                        .Where(d => d.Attribute("Name") is not null)
                        .GroupBy(d => d.Attribute("Name")!.Value)
                        .ToDictionary(g => g.Key, g => g.First().Value);
                    DateTime When(string key) => DateTime.TryParse(data.GetValueOrDefault(key), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t) ? t : record.TimeCreated?.ToUniversalTime() ?? DateTime.MinValue;
                    var state = data.GetValueOrDefault("TargetState") switch { "5" => "hibernate", "4" or "3" or "2" => "sleep", _ => "standby" };
                    wakes.Add(new Wake(When("SleepTime"), When("WakeTime"), state,
                        data.GetValueOrDefault("WakeSourceText") is { Length: > 0 } source ? source : null,
                        data.GetValueOrDefault("WakeTimerOwner") is { Length: > 0 } owner ? owner : null));
                }
            }
        }
        catch (EventLogException ex)
        {
            notes.Add($"Wake history couldn't be read ({ex.Message.Trim()}).");
        }

        return wakes;
    }

    /// <summary>Devices allowed to wake the PC (Device Manager's "Allow this device to wake the computer").</summary>
    private static List<string> WakeDevices(List<string> notes)
    {
        var armed = Wmi.Query(Wmi.Wmi32, "SELECT InstanceName, Enable FROM MSPower_DeviceWakeEnable", notes, "Devices that can wake the PC")
            .Where(d => d["Enable"] is true)
            .Select(d => Wmi.Str(d, "InstanceName") ?? "")
            .Select(i => i.EndsWith("_0", StringComparison.Ordinal) ? i[..^2] : i)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (armed.Count == 0)
            return [];
        return Wmi.Query(Wmi.Cimv2, "SELECT Name, DeviceID FROM Win32_PnPEntity", notes, "Devices")
            .Where(d => Wmi.Str(d, "DeviceID") is { } id && armed.Contains(id))
            .Select(d => Wmi.Str(d, "Name") ?? Wmi.Str(d, "DeviceID")!)
            .Distinct()
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Enabled scheduled tasks set to "Wake the computer to run this task" (they only can when wake timers are on).</summary>
    private static List<string> WakeTasks(List<string> notes)
    {
        var found = new List<string>();
        var incomplete = false;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
                return found;
            dynamic service = Activator.CreateInstance(type)!;
            service.Connect();
            TaskFolders.Walk((object)service.GetFolder(@"\"), registered =>
            {
                dynamic task = registered;
                if (task.Enabled && task.Definition.Settings.WakeToRun)
                    found.Add((string)task.Path);
            }, (_, _) => incomplete = true);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            incomplete = true;
        }

        if (incomplete)
            notes.Add("Scheduled tasks couldn't all be read; some that wake the PC may be missing.");
        return found.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ----- what keeps it awake -----

    private static List<SleepBlocker> Blockers(List<string> notes)
    {
        var result = ProcessRunner.RunSystem("powercfg.exe", ["/requests"], TimeSpan.FromSeconds(30), notes);
        if (result is null || result.TimedOut)
            return [];
        if (result.ExitCode != 0)
        {
            notes.Add("What keeps the PC awake (powercfg /requests) needs administrator rights.");
            return [];
        }

        var output = result.Output;
        return ParseRequests(output);
    }

    private static readonly string[] RequestKinds = ["DISPLAY", "SYSTEM", "AWAYMODE", "EXECUTION", "PERFBOOST", "ACTIVELOCKSCREEN"];

    /// <summary>
    /// powercfg /requests: one section for each of RequestKinds, each listing "[PROCESS|DRIVER|SERVICE] name" with the
    /// reason on the next line. Windows translates the headings ("ANZEIGE:"), so their order tells which one it is.
    /// </summary>
    internal static List<SleepBlocker> ParseRequests(string output)
    {
        var blockers = new List<SleepBlocker>();
        string? kind = null;
        var headings = 0;
        var lines = output.Replace("\r", "", StringComparison.Ordinal).Trim().Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length > 1 && line.EndsWith(':') && !line.StartsWith('[') && (i == 0 || lines[i - 1].Trim().Length == 0))
            {
                kind = headings < RequestKinds.Length ? RequestKinds[headings] : line[..^1].Trim();
                headings++;
                continue;
            }

            if (kind is null || !line.StartsWith('['))
                continue;
            var close = line.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
                continue;
            var type = line[1..close].ToLowerInvariant();
            var name = line[(close + 1)..].Trim();
            if (type == "process" && name.Contains('\\', StringComparison.Ordinal))
                name = name[(name.LastIndexOf('\\') + 1)..];
            var reason = i + 1 < lines.Length && lines[i + 1].Trim() is { Length: > 0 } next && !next.StartsWith('[') && !next.EndsWith(':') ? next : null;
            blockers.Add(new SleepBlocker(kind, type, name, reason));
        }

        return blockers;
    }

    // ----- findings -----

    internal static List<string> Findings(PowerReport r)
    {
        var findings = new List<string>();

        foreach (var group in r.RecentWakes.Where(w => w.Source is not null).GroupBy(w => w.Source!).Where(g => g.Count() >= 3).OrderByDescending(g => g.Count()))
        {
            // The PC's own clock, as Windows names it in every language: not a key press.
            if (group.Key.Contains("ACPI Wake Alarm", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add($"The PC's own timer (ACPI Wake Alarm) woke it {group.Count()} times in the last two weeks: Windows or an app asked to be woken at a set time, often for updates or maintenance. tasksThatCanWake lists the scheduled tasks that may do it, and powercfg /waketimers (administrator rights) the timers set now. Allow wake timers in the power plan (Sleep) turns them off.");
                continue;
            }

            findings.Add($"{group.Key} woke the PC {group.Count()} times in the last two weeks. That's normal when someone pressed a key or moved the mouse. If the PC wakes when no one touched it: a USB or Bluetooth controller means a mouse or keyboard nudged it, a network adapter means wake-on-LAN, and turning off \"Allow this device to wake the computer\" for that device (Device Manager, Power Management) stops it. devicesThatCanWake lists the ones allowed.");
        }

        foreach (var owner in r.RecentWakes.Select(w => w.TimerOwner).OfType<string>().Distinct())
            findings.Add($"A wake timer set by {owner} woke the PC. Wake timers can be turned off in the power plan (Sleep, Allow wake timers), at least on battery.");

        if (r.TasksThatCanWake.Count > 0 && (r.Plan?.WakeTimersOnBattery is "on" or "important only"))
            findings.Add($"{r.TasksThatCanWake.Count} scheduled task(s) may wake the PC (such as {r.TasksThatCanWake[0]}), and wake timers are {r.Plan!.WakeTimersOnBattery} on battery. A laptop can wake in a bag this way; set Allow wake timers to off on battery.");

        var blocking = r.SleepBlockers.Where(b => b.Kind is "SYSTEM" or "DISPLAY" or "AWAYMODE").ToList();
        if (blocking.Count > 0)
            findings.Add($"Keeping the PC or the screen from sleeping now: {string.Join("; ", blocking.Select(b => $"{b.Name} ({b.Kind.ToLowerInvariant()}{(b.Reason is null ? "" : ", " + b.Reason)})"))}. Media playing, a download or a presentation app does this on purpose; anything else is worth closing.");

        if (r.SleepStates is { } states)
        {
            if (states.ModernStandby)
                findings.Add("This PC uses Modern Standby: while \"asleep\" it stays connected and apps can run, so battery drain in sleep comes from apps, devices or networking. The sleep study report (powercfg /sleepstudy, as administrator) names them.");
            else if (!states.Sleep)
                findings.Add("Sleep isn't available on this PC. Common causes are Hyper-V, Memory Integrity or a missing or basic display driver; hibernate still works if it's on.");
        }

        if (r.Plan is { } plan)
        {
            if (plan.ProcessorMaxPluggedIn is < 100)
                findings.Add($"The power plan caps the processor at {plan.ProcessorMaxPluggedIn}% when plugged in, which slows the PC on purpose.");
            if (plan.ProcessorMaxOnBattery is < 100)
                findings.Add($"The power plan caps the processor at {plan.ProcessorMaxOnBattery}% on battery.");
        }

        if (r.Processor is { LimitPercent: < 90 } cpu)
            findings.Add($"Windows is holding the processor at {cpu.LimitPercent}% of its maximum performance right now (limit flags {cpu.LimitFlags}). Heat, the power plan, being on battery or a weak charger can cause it.");

        foreach (var zone in r.ThermalZones.Where(z => z.Celsius > 90 || z.PassiveLimitPercent is < 100))
            findings.Add($"Thermal zone {zone.Name} is at {zone.Celsius?.ToString("0", CultureInfo.InvariantCulture) ?? "?"} °C{(zone.PassiveLimitPercent is < 100 ? $" and limits the processor to {zone.PassiveLimitPercent}%" : "")}: the PC is throttling to cool down. Check the vents and fans.");

        return findings;
    }
}
