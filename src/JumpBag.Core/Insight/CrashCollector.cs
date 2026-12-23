using System.Buffers.Binary;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace JumpBag.Core.Insight;

/// <summary>A crash dump file. Driver is the driver named in a live kernel report's file name.</summary>
public sealed record DumpFile(
    string Path,
    string Kind,
    long SizeMb,
    DateTimeOffset? Written,
    string? BugCheck,
    string? BugCheckName,
    string? Meaning,
    List<string> Parameters,
    string? DumpType,
    string? Driver,
    string? Note)
{
    /// <summary>For small dumps: the drivers on the crashing stack and the probable cause.</summary>
    public DumpAnalysis? Analysis { get; init; }
}

/// <summary>A blue screen or an unexpected shutdown from the System event log.</summary>
public sealed record CrashEvent(DateTimeOffset Time, string Kind, string? BugCheck, string? BugCheckName, string? Meaning, string? Detail)
{
    /// <summary>From Windows' own crash report (WER 1001), not from the restart after it (Kernel-Power 41).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool FromReport { get; init; }
}

/// <summary>
/// The graphics driver got into trouble without a blue screen. Reset: Windows or the driver restarted it.
/// One hang writes several events within seconds, so those are one entry, and Events counts them.
/// </summary>
public sealed record GraphicsError(DateTimeOffset Time, string Driver, bool Reset, int Events, List<string> Messages);

public sealed record CrashReport
{
    public int Days { get; init; }
    public List<CrashEvent> Events { get; init; } = [];
    public List<GraphicsError> GraphicsErrors { get; init; } = [];
    public List<DumpFile> Dumps { get; init; } = [];

    /// <summary>A kernel debugger (kd.exe from WinDbg or the Windows SDK) for naming the driver behind a blue screen.</summary>
    public string? Debugger { get; init; }

    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Blue screens, unexpected shutdowns and crash dumps. Read-only: dumps are only opened to read their header.</summary>
public static partial class CrashCollector
{
    public static CrashReport Collect(int days = 90)
    {
        var notes = new List<string>();
        var (events, graphics) = Events(days, notes);
        var dumps = Dumps(notes);
        var debugger = FindDebugger();
        if (!Elevation.IsElevated() && dumps.Count == 0)
            notes.Add("Crash dumps in C:\\Windows\\Minidump can only be read with administrator rights.");

        return new CrashReport
        {
            Days = days,
            Events = events,
            GraphicsErrors = graphics,
            Dumps = dumps,
            Debugger = debugger,
            Findings = [.. Findings(events, dumps, debugger), .. GraphicsFindings(graphics)],
            Notes = notes,
        };
    }

    // ----- event log -----

    private static (List<CrashEvent> Crashes, List<GraphicsError> Graphics) Events(int days, List<string> notes)
    {
        var result = new List<(int Start, CrashEvent Event)>();
        var graphics = new List<GraphicsError>();
        var starts = 0;
        var ms = ((long)TimeSpan.FromDays(days).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        var query = new EventLogQuery("System", PathType.LogName,
            $"*[System[((Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001) or (Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12) or (Provider[@Name='Display'] and EventID=4101) or (Provider[@Name='nvlddmkm'] and (EventID=13 or EventID=14 or EventID=153))) and TimeCreated[timediff(@SystemTime) <= {ms}]]]");
        try
        {
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    // Kernel-General 12 is the first event of each start. The log is read in the order it was written.
                    if (record.Id == 12)
                    {
                        starts++;
                        continue;
                    }

                    var time = record.TimeCreated is { } t ? new DateTimeOffset(t) : DateTimeOffset.MinValue;
                    var data = XDocument.Parse(record.ToXml()).Descendants().Where(e => e.Name.LocalName == "Data")
                        .Select((e, i) => (Name: (string?)e.Attribute("Name") ?? $"param{i + 1}", e.Value))
                        .GroupBy(d => d.Name).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
                    if (record.Id is not (41 or 1001))
                    {
                        graphics.Add(FromGraphicsEvent(time, record.Id, data));
                        continue;
                    }

                    result.Add((starts, record.Id == 41 ? FromKernelPower(time, data) : FromBugCheckEvent(time, data)));
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            notes.Add("The System event log could not be read.");
        }

        if (LogStartNote(OldestEvent(), days, DateTime.Now) is { } note)
            notes.Add(note);
        return (OnePerRestart(result).OrderByDescending(e => e.Time).ToList(), OnePerHang(graphics));
    }

    /// <summary>
    /// Display 4101 (Windows restarted the driver) names the driver in its first field. NVIDIA's driver also writes
    /// its own 13, 14 and 153, often without a 4101 beside them: a device path, then the text ("Resetting TDR occurred on GPUID:100").
    /// </summary>
    internal static GraphicsError FromGraphicsEvent(DateTimeOffset time, int id, IReadOnlyDictionary<string, string> data)
    {
        if (id == 4101)
            return new GraphicsError(time, data.GetValueOrDefault("param1") is { Length: > 0 } driver ? driver : "unknown", true, 1, []);

        var text = string.Join(" ", data.Values.Select(v => v.Trim()).Where(v => v.Length > 0 && !v.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)));
        return new GraphicsError(time, "nvlddmkm", text.Contains("TDR", StringComparison.Ordinal), 1, text.Length > 0 ? [text] : []);
    }

    /// <summary>Joins a driver's events that are at most a minute apart. Newest first.</summary>
    internal static List<GraphicsError> OnePerHang(IEnumerable<GraphicsError> events)
    {
        var result = new List<GraphicsError>();
        foreach (var driver in events.GroupBy(e => e.Driver, StringComparer.OrdinalIgnoreCase))
        {
            GraphicsError? hang = null;
            var last = DateTimeOffset.MinValue;
            foreach (var e in driver.OrderBy(e => e.Time))
            {
                if (hang is not null && e.Time - last <= TimeSpan.FromMinutes(1))
                {
                    hang = hang with { Reset = hang.Reset || e.Reset, Events = hang.Events + e.Events, Messages = [.. hang.Messages.Union(e.Messages)] };
                    result[^1] = hang;
                }
                else
                {
                    result.Add(hang = e);
                }

                last = e.Time;
            }
        }

        return [.. result.OrderByDescending(e => e.Time)];
    }

    private static DateTime? OldestEvent()
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName));
            using var oldest = reader.ReadEvent();
            return oldest?.TimeCreated;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            return null; // Events already says that the log can't be read
        }
    }

    internal static string? LogStartNote(DateTime? oldest, int days, DateTime now) => oldest > now.AddDays(-days)
        ? $"The System event log starts on {oldest:yyyy-MM-dd}, so blue screens and shutdowns before that aren't listed here."
        : null;

    /// <summary>
    /// After a blue screen, Windows writes Kernel-Power 41 and WER 1001 at the same start. They're one crash, and
    /// the second names the dump, so it's the one that's kept.
    /// </summary>
    internal static List<CrashEvent> OnePerRestart(IEnumerable<(int Start, CrashEvent Event)> events) =>
        [.. events.GroupBy(e => e.Start).Select(g => g.Select(e => e.Event).ToList()).SelectMany(start =>
            start.Where(e => e.FromReport).ToList() is { Count: > 0 } reports ? reports : start)];

    /// <summary>Kernel-Power 41: Windows started again without a clean shutdown.</summary>
    internal static CrashEvent FromKernelPower(DateTimeOffset time, IReadOnlyDictionary<string, string> data)
    {
        var code = long.TryParse(data.GetValueOrDefault("BugcheckCode"), CultureInfo.InvariantCulture, out var c) ? c : 0;
        if (code != 0)
        {
            var hex = Hex(code);
            return new CrashEvent(time, "blue screen", hex, Name(code), Meaning(code), "recorded at the next start");
        }

        var sleep = data.GetValueOrDefault("SleepInProgress") is { } s && s != "0" && s != "false";
        var button = data.GetValueOrDefault("LongPowerButtonPressDetected") == "true" || data.GetValueOrDefault("PowerButtonTimestamp") is { } p && p != "0";
        var detail = button
            ? "the power button was held to force it off"
            : sleep
                ? "it was asleep or hibernating when power was lost or it stopped responding"
                : "it lost power or stopped responding (no blue screen)";
        return new CrashEvent(time, "unexpected shutdown", null, null, null, detail);
    }

    /// <summary>WER 1001 after a blue screen: "0x0000009f (0x..., 0x..., 0x..., 0x...)" and the dump's path.</summary>
    internal static CrashEvent FromBugCheckEvent(DateTimeOffset time, IReadOnlyDictionary<string, string> data)
    {
        var text = data.GetValueOrDefault("param1") ?? "";
        var match = BugCheckText().Match(text);
        if (!match.Success)
            return new CrashEvent(time, "blue screen", null, null, null, text) { FromReport = true };

        var code = long.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var dump = data.GetValueOrDefault("param2");
        return new CrashEvent(time, "blue screen", Hex(code), Name(code), Meaning(code), string.IsNullOrWhiteSpace(dump) ? "no dump was saved" : $"dump: {dump}") { FromReport = true };
    }

    [GeneratedRegex(@"0x([0-9a-fA-F]+)")]
    private static partial Regex BugCheckText();

    // ----- dump files -----

    private static List<DumpFile> Dumps(List<string> notes)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var files = new List<(string Path, string Kind)>();
        void Add(string folder, string pattern, SearchOption option, string kind)
        {
            try
            {
                if (Directory.Exists(folder))
                    files.AddRange(Directory.EnumerateFiles(folder, pattern, option).Select(f => (f, kind)));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                notes.Add($"{folder} could not be read (administrator rights are needed).");
            }
        }

        Add(Path.Combine(windows, "Minidump"), "*.dmp", SearchOption.TopDirectoryOnly, "minidump");
        if (File.Exists(Path.Combine(windows, "MEMORY.DMP")))
            files.Add((Path.Combine(windows, "MEMORY.DMP"), "full memory dump"));
        Add(Path.Combine(windows, "LiveKernelReports"), "*.dmp", SearchOption.AllDirectories, "live kernel report");

        // Windows Error Reporting keeps a small dump with each kernel report it hasn't sent (or has sent):
        // live kernel events, where Windows recovered without a blue screen.
        var wer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows", "WER");
        foreach (var queue in new[] { "ReportQueue", "ReportArchive" })
        {
            try
            {
                var folder = Path.Combine(wer, queue);
                if (!Directory.Exists(folder))
                    continue;
                foreach (var report in Directory.EnumerateDirectories(folder, "Kernel_*"))
                    files.AddRange(Directory.EnumerateFiles(report, "*.dmp").Select(f => (f, "live kernel event")));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                notes.Add("Windows Error Reporting's kernel reports can only be read with administrator rights.");
            }
        }

        return files.Select(f => ReadDump(f.Path, f.Kind)).OrderByDescending(d => d.Written).Take(30).ToList();
    }

    private static DumpFile ReadDump(string path, string kind)
    {
        var info = new FileInfo(path);
        var driver = kind == "live kernel report" ? LiveReportDriver(path) : null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var header = new byte[0x1000];
            var read = stream.Read(header, 0, header.Length);
            stream.Dispose();
            return Header(header.AsSpan(0, read)) is { } h
                ? new DumpFile(path, kind, info.Length / 1_000_000, h.Time ?? info.LastWriteTime, Hex(h.Code), Name(h.Code), Meaning(h.Code), h.Parameters, h.Type, driver, null)
                {
                    Analysis = h.Type == "small (minidump)" ? TriageDump.Analyse(path) : null,
                }
                : new DumpFile(path, kind, info.Length / 1_000_000, info.LastWriteTime, null, null, null, [], null, driver, "not a 64-bit Windows kernel dump");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new DumpFile(path, kind, info.Length / 1_000_000, info.LastWriteTime, null, null, null, [], null, driver, "can't be opened without administrator rights");
        }
    }

    internal sealed record DumpHeader(long Code, List<string> Parameters, string? Type, DateTimeOffset? Time);

    /// <summary>
    /// Reads a 64-bit kernel dump's header (DUMP_HEADER64): "PAGEDU64", the bug check code at 0x38 and its four
    /// parameters at 0x40, the dump type at 0xF98 and the crash time at 0xFA8.
    /// </summary>
    internal static DumpHeader? Header(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0xFB0 || !header[..8].SequenceEqual("PAGEDU64"u8))
            return null;

        var code = BinaryPrimitives.ReadUInt32LittleEndian(header[0x38..]);
        var parameters = new List<string>(4);
        for (var i = 0; i < 4; i++)
            parameters.Add("0x" + BinaryPrimitives.ReadUInt64LittleEndian(header[(0x40 + (8 * i))..]).ToString("X", CultureInfo.InvariantCulture));
        var type = BinaryPrimitives.ReadUInt32LittleEndian(header[0xF98..]) switch
        {
            1 => "complete memory",
            2 => "kernel memory",
            4 => "small (minidump)",
            5 => "complete memory",
            6 => "kernel memory",
            7 => "automatic",
            var other => $"type {other}",
        };
        var fileTime = BinaryPrimitives.ReadInt64LittleEndian(header[0xFA8..]);
        DateTimeOffset? time = fileTime > 0 && fileTime < DateTime.MaxValue.ToFileTimeUtc() ? DateTimeOffset.FromFileTime(fileTime) : null;
        return new DumpHeader(code, parameters, type, time);
    }

    /// <summary>Live kernel reports are named after the driver that triggered them: "UcmUcsiCx.sys-20260803-2046.dmp".</summary>
    internal static string? LiveReportDriver(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var match = DriverInName().Match(name);
        if (match.Success)
            return match.Groups[1].Value;
        var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path));
        return folder is null or "LiveKernelReports" ? null : folder;
    }

    [GeneratedRegex(@"^([A-Za-z0-9_.]+\.sys)-", RegexOptions.IgnoreCase)]
    private static partial Regex DriverInName();

    private static string? FindDebugger()
    {
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "Debuggers", "x64", "kd.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Kits", "10", "Debuggers", "x64", "kd.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    // ----- codes -----

    internal static string Hex(long code) => "0x" + code.ToString("X", CultureInfo.InvariantCulture);

    internal static string? Name(long code) => code switch
    {
        0x0A => "IRQL_NOT_LESS_OR_EQUAL",
        0x19 => "BAD_POOL_HEADER",
        0x1A => "MEMORY_MANAGEMENT",
        0x1E => "KMODE_EXCEPTION_NOT_HANDLED",
        0x3B => "SYSTEM_SERVICE_EXCEPTION",
        0x50 => "PAGE_FAULT_IN_NONPAGED_AREA",
        0x7A => "KERNEL_DATA_INPAGE_ERROR",
        0x7B => "INACCESSIBLE_BOOT_DEVICE",
        0x7E => "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED",
        0x7F => "UNEXPECTED_KERNEL_MODE_TRAP",
        0x9F => "DRIVER_POWER_STATE_FAILURE",
        0xA0 => "INTERNAL_POWER_ERROR",
        0xC2 => "BAD_POOL_CALLER",
        0xC4 => "DRIVER_VERIFIER_DETECTED_VIOLATION",
        0xC5 => "DRIVER_CORRUPTED_EXPOOL",
        0xD1 => "DRIVER_IRQL_NOT_LESS_OR_EQUAL",
        0xE2 => "MANUALLY_INITIATED_CRASH",
        0xEF => "CRITICAL_PROCESS_DIED",
        0xF4 => "CRITICAL_OBJECT_TERMINATION",
        0xFC => "ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY",
        0x101 => "CLOCK_WATCHDOG_TIMEOUT",
        0x109 => "CRITICAL_STRUCTURE_CORRUPTION",
        0x116 => "VIDEO_TDR_FAILURE",
        0x117 => "VIDEO_TDR_TIMEOUT_DETECTED",
        0x119 => "VIDEO_SCHEDULER_INTERNAL_ERROR",
        0x124 => "WHEA_UNCORRECTABLE_ERROR",
        0x133 => "DPC_WATCHDOG_VIOLATION",
        0x139 => "KERNEL_SECURITY_CHECK_FAILURE",
        0x13A => "KERNEL_MODE_HEAP_CORRUPTION",
        0x141 => "VIDEO_ENGINE_TIMEOUT_DETECTED",
        0x142 => "VIDEO_TDR_APPLICATION_BLOCKED",
        0x144 => "BUGCODE_USB3_DRIVER",
        0x154 => "UNEXPECTED_STORE_EXCEPTION",
        0x15F => "CONNECTED_STANDBY_WATCHDOG_TIMEOUT_LIVEDUMP",
        0x161 => "LIVE_SYSTEM_DUMP",
        0x193 => "VIDEO_DXGKRNL_LIVEDUMP",
        0x1D4 => "UCMUCSI_LIVEDUMP",
        _ => null,
    };

    internal static string? Meaning(long code) => code switch
    {
        0x0A or 0xD1 => "a driver touched memory it shouldn't; often network, Wi-Fi, USB or antivirus drivers",
        0x19 or 0xC2 or 0xC5 or 0x13A => "memory corruption, usually by a driver; sometimes faulty RAM",
        0x1A => "memory management failed: RAM, an unstable overclock or XMP profile, or a driver",
        0x1E or 0x7E or 0x3B or 0x50 or 0xFC => "a driver crashed; the driver named in the dump is the place to start (graphics and antivirus are common)",
        0x7A => "data couldn't be read from disk into memory: check the disk's health and its cable",
        0x7B => "Windows couldn't reach its boot disk: a storage driver or BIOS storage-mode change, or a failing disk",
        0x7F => "a CPU trap: often hardware, an overclock, or a driver",
        0x9F or 0xA0 => "a driver failed going to sleep or waking up; often Wi-Fi, graphics or USB",
        0xC4 => "Driver Verifier caught a driver breaking rules; turn Verifier off when done (verifier /reset)",
        0xE2 => "the crash was triggered on purpose",
        0xEF or 0xF4 => "a critical Windows process ended: damaged system files (run DISM and SFC) or failing storage",
        0x101 or 0x124 => "a hardware error: CPU, RAM, power or overheating, or an unstable overclock",
        0x109 => "kernel code or data was changed: a driver, faulty RAM, or malware",
        0x116 or 0x117 or 0x119 or 0x141 or 0x193 => "the graphics driver stopped responding: update or roll back the GPU driver; check temperatures and overclocks",
        0x133 => "a driver ran too long without yielding; often storage (SSD firmware) or network drivers",
        0x139 => "a driver corrupted a kernel structure",
        0x142 => "an app hung the graphics card again and again, so Windows stopped it from using the card: update that app and the GPU driver",
        0x144 => "the USB 3 driver failed: a USB device, hub or the USB controller driver",
        0x154 => "the memory compression store failed: often the disk or storage driver",
        0x15F => "a device didn't settle during Modern Standby sleep",
        0x161 => "a live dump was taken without crashing, usually on request",
        0x1D4 => "the USB-C connector manager (UCSI) stopped responding; Windows recovered. Repeats point at the USB-C or Thunderbolt firmware or the chipset driver",
        _ => null,
    };

    // ----- findings -----

    internal static List<string> Findings(List<CrashEvent> events, List<DumpFile> dumps, string? debugger)
    {
        var findings = new List<string>();
        var screens = events.Where(e => e.Kind == "blue screen" && e.BugCheck is not null)
            .GroupBy(e => e.BugCheck!).OrderByDescending(g => g.Count()).ToList();
        foreach (var group in screens)
        {
            var e = group.First();
            findings.Add($"{group.Count()} blue screen(s) with {e.BugCheck}{(e.BugCheckName is null ? "" : $" ({e.BugCheckName})")}, last on {e.Time:yyyy-MM-dd}: {e.Meaning ?? "look the code up"}.");
        }

        var shutdowns = events.Where(e => e.Kind == "unexpected shutdown").ToList();
        if (shutdowns.Count > 0)
        {
            var asleep = shutdowns.Count(e => e.Detail?.StartsWith("it was asleep", StringComparison.Ordinal) == true);
            var line = $"{shutdowns.Count} unexpected shutdown(s) without a blue screen, last on {shutdowns[0].Time:yyyy-MM-dd}: Windows started again without shutting down cleanly.";
            if (asleep > 0)
                line += $" {asleep} happened while it was asleep or hibernating, which points at Fast Startup or a driver failing to wake, or a drained battery.";
            else
                line += " That's power loss, a hard freeze, or the power button being held; overheating and failing power supplies cause it too.";
            findings.Add(line);
        }

        // What each blue screen's minidump says: the drivers on the crashing stack, and the likely culprit.
        foreach (var dump in dumps.Where(d => d.Kind == "minidump" && d.Analysis is not null))
            findings.Add($"The blue screen on {dump.Written:yyyy-MM-dd} ({dump.BugCheck}{(dump.BugCheckName is null ? "" : $" {dump.BugCheckName}")}): {Explain(dump.Analysis!)}");

        foreach (var group in dumps.Where(d => d.Kind == "live kernel report").GroupBy(d => d.Driver ?? d.BugCheckName ?? "unknown"))
        {
            var latest = group.First();
            findings.Add($"{group.Key} wrote {group.Count()} live kernel report(s), last on {latest.Written:yyyy-MM-dd}{(latest.Meaning is null ? "" : $": {latest.Meaning}")}.");
        }

        // Live kernel events: Windows caught a hang or failure and recovered without a blue screen.
        foreach (var group in dumps.Where(d => d.Kind == "live kernel event").GroupBy(d => d.BugCheck ?? "unknown"))
        {
            var latest = group.First();
            var analysed = group.FirstOrDefault(d => d.Analysis is not null)?.Analysis;
            var name = latest.BugCheckName is null ? "" : $" ({latest.BugCheckName})";
            findings.Add($"Windows recovered from {group.Count()} live kernel event(s) with code {group.Key}{name}, last on {latest.Written:yyyy-MM-dd}, without a blue screen. {(analysed is null ? latest.Meaning ?? "" : Explain(analysed))}".TrimEnd());
        }

        var big = dumps.Where(d => d.SizeMb >= 500).ToList();
        if (big.Count > 0)
            findings.Add($"{big.Count} large dump file(s) use {big.Sum(d => d.SizeMb) / 1000.0:0.#} GB. Once they've been analysed, they can be deleted to free space.");

        var unexplained = dumps.Any(d => d.Kind == "minidump" && d.Analysis?.ProbableCause is null);
        if (screens.Count > 0 && debugger is null && (unexplained || !dumps.Any(d => d.Kind == "minidump")))
            findings.Add("For a fuller analysis of a blue screen (the exact function and a debugger's verdict), install WinDbg (winget install Microsoft.WinDbg) and open the dump with !analyze -v; the bsod playbook walks through it.");
        return findings;
    }

    /// <summary>One or two driver errors without a reset stay in the list only: they often have no effect that anyone sees.</summary>
    internal static List<string> GraphicsFindings(List<GraphicsError> errors)
    {
        var findings = new List<string>();
        foreach (var driver in errors.GroupBy(e => e.Driver, StringComparer.OrdinalIgnoreCase))
        {
            var resets = driver.Where(e => e.Reset).ToList();
            var others = driver.Where(e => !e.Reset).ToList();
            if (resets.Count > 0)
                findings.Add($"The graphics driver ({driver.Key}) stopped responding and was restarted {resets.Count} time(s), last on {resets[0].Time:yyyy-MM-dd HH:mm}. The screen freezes or goes black for a moment, and a game or app can close. Undo any GPU overclock, check for overheating, and update the driver, or roll it back if this began with an update; the graphics playbook has the steps.");
            if (others.Count >= 3)
                findings.Add($"The graphics driver ({driver.Key}) logged errors {others.Count} time(s) without a restart, last on {others[0].Time:yyyy-MM-dd HH:mm}. If games crashed or the screen went black at those times, follow the graphics playbook. If nothing happened then, they need no action.");
        }

        return findings;
    }

    internal static string Explain(DumpAnalysis analysis)
    {
        // The kernel is on every stack; Microsoft's name on every Windows driver is noise. Other makers are shown.
        var drivers = analysis.StackDrivers.Where(d => !TriageDump.IsKernel(d.Name)).Take(6)
            .Select(d => d.Company is null || d.Company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ? d.Name : $"{d.Name} ({d.Company})").ToList();
        var stack = drivers.Count == 0 ? "" : $" Drivers on the crashing stack: {string.Join(", ", drivers)}.";
        return analysis.ProbableCause is { } cause
            ? $"the probable cause is {cause}, because {analysis.Why}. Update, roll back or remove what installed it.{stack}"
            : analysis.Why is { } why ? $"{char.ToUpperInvariant(why[0])}{why[1..]}." : $"No driver stands out.{stack}";
    }
}
