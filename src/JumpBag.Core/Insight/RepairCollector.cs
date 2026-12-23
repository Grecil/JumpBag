using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record UpdateFailure(DateTimeOffset Time, string Update, string Code, string? Meaning);

public sealed record SystemFileScan(int RepairedFiles, int UnrepairableFiles, DateTimeOffset? LastProblem, List<string> UnrepairableExamples);

public sealed record RepairReport
{
    /// <summary>healthy, repairable or not repairable (DISM /CheckHealth); null without administrator rights.</summary>
    public string? ComponentStore { get; init; }

    public SystemFileScan? SystemFiles { get; init; }
    public bool RestartPending { get; init; }
    public List<string> RestartReasons { get; init; } = [];

    /// <summary>Files Windows replaces or deletes at the next restart. An installer or a driver left them, and only that program waits for it.</summary>
    public int FilesWaitingForRestart { get; init; }
    public Dictionary<string, ServiceStatus> UpdateServices { get; init; } = [];
    public List<UpdateFailure> UpdateFailures { get; init; } = [];
    public double? UpdateCacheGb { get; init; }

    /// <summary>Windows RE and the EFI, System Reserved and recovery partitions, with their free space.</summary>
    public RecoveryEnvironment? Recovery { get; init; }

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Whether Windows needs repair: component store health, system files SFC couldn't repair, pending restarts,
/// Windows Update failures with their codes explained, and the update services. Read-only.
/// </summary>
public static partial class RepairCollector
{
    private static readonly string[] UpdateServiceNames = ["wuauserv", "BITS", "CryptSvc", "TrustedInstaller", "UsoSvc"];

    /// <summary>Windows' own start type for each update service, which turning it back on restores.</summary>
    internal static readonly Dictionary<string, string> UpdateServiceDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wuauserv"] = "Manual",
        ["BITS"] = "Manual",
        ["CryptSvc"] = "Automatic",
        ["TrustedInstaller"] = "Manual",
        ["UsoSvc"] = "AutomaticDelayed",
    };

    public static RepairReport Collect(int days = 60)
    {
        var notes = new List<string>();
        var store = Elevation.IsElevated() ? ComponentStoreHealth(notes) : null;
        if (store is null && !Elevation.IsElevated())
            notes.Add("Component store health needs administrator rights.");

        var reasons = RestartReasons();
        var waiting = FilesWaiting();
        var services = ServicesCollector.Status(UpdateServiceNames, notes, "Update services");
        var failures = UpdateFailures(days, notes);
        var files = SystemFiles(notes);
        var cache = FolderGb(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download"));
        var recovery = BootPartitions.Collect(notes);

        return new RepairReport
        {
            ComponentStore = store,
            SystemFiles = files,
            RestartPending = reasons.Count > 0,
            RestartReasons = reasons,
            FilesWaitingForRestart = waiting.Count,
            UpdateServices = services,
            UpdateFailures = failures,
            UpdateCacheGb = cache,
            Recovery = recovery,
            Problems = Problems(store, services),
            Findings = [.. Findings(files, reasons, failures, cache, waiting), .. BootPartitions.Findings(recovery), .. ManagedUpdateFindings(JumpBag.Core.Settings.UpdateManagement.Read())],
            Notes = notes,
        };
    }

    // ----- DISM API (locale-independent, unlike dism.exe's output) -----

    internal const string OnlineImage = "DISM_{53BFAE52-B167-4E2F-A258-0A37B57FF845}";
    internal static readonly Lock DismLock = new();

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismInitialize(int logLevel, string? logFilePath, string? scratchDirectory);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismOpenSession(string imagePath, string? windowsDirectory, string? systemDrive, out uint session);

    [DllImport("dismapi.dll")]
    private static extern int DismCheckImageHealth(uint session, [MarshalAs(UnmanagedType.Bool)] bool scanImage, IntPtr cancelEvent, IntPtr progress, IntPtr userData, out int health);

    [DllImport("dismapi.dll")]
    private static extern int DismCloseSession(uint session);

    [DllImport("dismapi.dll")]
    private static extern int DismShutdown();

    /// <summary>The quick check (DISM /CheckHealth): reads the corruption flags servicing has recorded. It doesn't scan.</summary>
    internal static string? ComponentStoreHealth(List<string> notes)
    {
        lock (DismLock)
        {
            try
            {
                if (DismInitialize(0, null, null) < 0)
                    return null;
                try
                {
                    if (DismOpenSession(OnlineImage, null, null, out var session) < 0)
                        return null;
                    try
                    {
                        return DismCheckImageHealth(session, false, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var health) < 0
                            ? null
                            : health switch { 0 => "healthy", 1 => "repairable", _ => "not repairable" };
                    }
                    finally
                    {
                        DismCloseSession(session);
                    }
                }
                finally
                {
                    DismShutdown();
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                notes.Add("The DISM API isn't available on this Windows.");
                return null;
            }
        }
    }

    // ----- restarts, services, updates -----

    internal static List<string> RestartReasons()
    {
        var reasons = new List<string>();
        if (Reg.Open(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") is { } cbs)
        {
            cbs.Dispose();
            reasons.Add("Windows servicing (an update or feature change) is waiting for a restart");
        }

        if (Reg.Open(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") is { } wu)
        {
            wu.Dispose();
            reasons.Add("Windows Update installed updates that need a restart");
        }

        return reasons;
    }

    /// <summary>The files in PendingFileRenameOperations, which lists each file and then its new name (empty to delete it).</summary>
    private static List<string> FilesWaiting() =>
        Reg.Get(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations") is string[] pairs ? FilesIn(pairs) : [];

    /// <summary>Each file is written as \??\C:\..., sometimes with a number before it (*1\??\C:\...).</summary>
    internal static List<string> FilesIn(string[] pairs) =>
        pairs.Where((_, i) => i % 2 == 0).Select(file => file[(file.IndexOf(@"\??\", StringComparison.Ordinal) is var at and >= 0 ? at + 4 : 0)..]).ToList();

    /// <summary>
    /// Windows Update writes installs (event 19) and failures (event 20) to the System log, not to its own Operational log.
    /// </summary>
    private static List<UpdateFailure> UpdateFailures(int days, List<string> notes)
    {
        var events = new List<(int, DateTimeOffset, string?, string?, string)>();
        var ms = ((long)TimeSpan.FromDays(days).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and (EventID=19 or EventID=20) and TimeCreated[timediff(@SystemTime) <= {ms}]]]"));
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    var data = XDocument.Parse(record.ToXml()).Descendants().Where(e => e.Name.LocalName == "Data")
                        .ToDictionary(e => (string?)e.Attribute("Name") ?? "", e => e.Value, StringComparer.OrdinalIgnoreCase);
                    events.Add((record.Id, record.TimeCreated is { } t ? new DateTimeOffset(t) : DateTimeOffset.MinValue,
                        data.GetValueOrDefault("updateGuid"), data.GetValueOrDefault("updateTitle"), data.GetValueOrDefault("errorCode") ?? ""));
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            notes.Add("The Windows Update event log could not be read.");
        }

        return FilterUpdateFailures(events);
    }

    /// <summary>
    /// The failures (event 20) that still matter: not Store apps, which retry on their own, and not updates that
    /// installed later (event 19). A later install counts when it has the same update ID, or the same title (when both have one) once
    /// KB numbers, year-month and version numbers are taken out: next month's cumulative update or a newer driver
    /// replaces the one that failed.
    /// </summary>
    internal static List<UpdateFailure> FilterUpdateFailures(IEnumerable<(int EventId, DateTimeOffset Time, string? Guid, string? Title, string Code)> events)
    {
        var list = events.ToList();
        // Two updates without a title share nothing, so a title counts only when the event has one.
        var successes = list.Where(e => e.EventId == 19)
            .Select(e => (e.Time, e.Guid, Family: string.IsNullOrWhiteSpace(e.Title) ? null : UpdateFamily(e.Title))).ToList();
        return list
            .Where(e => e.EventId == 20 && !HealthCollector.IsStoreApp(e.Title ?? ""))
            .Where(f =>
            {
                var family = string.IsNullOrWhiteSpace(f.Title) ? null : UpdateFamily(f.Title);
                return !successes.Any(s => s.Time > f.Time
                    && (!string.IsNullOrWhiteSpace(f.Guid) && string.Equals(s.Guid, f.Guid, StringComparison.OrdinalIgnoreCase)
                        || family is not null && string.Equals(s.Family, family, StringComparison.OrdinalIgnoreCase)));
            })
            .Select(f => new UpdateFailure(f.Time, string.IsNullOrWhiteSpace(f.Title) ? "an update" : f.Title, f.Code, UpdateErrorMeaning(f.Code)))
            .OrderByDescending(f => f.Time)
            .ToList();
    }

    /// <summary>An update's title without its KB number, year-month and version numbers; the whole title when nothing else is left.</summary>
    private static string UpdateFamily(string title) =>
        Spaces().Replace(VersionParts().Replace(title, ""), " ").Trim() is { Length: > 0 } family ? family : title.Trim();

    [GeneratedRegex(@"KB\d+|\d{4}-\d{2}\b|(?<=\d)(?:\.\d+)+")]
    private static partial Regex VersionParts();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Common Windows Update error codes, and what fixes them.</summary>
    internal static string? UpdateErrorMeaning(string code) => code.Trim().ToUpperInvariant() switch
    {
        "0X80070002" or "0X80070003" => "files the update needs are missing: reset the Windows Update cache",
        "0X8007000D" or "0X8024200D" or "0X80246007" => "the download is damaged or incomplete: reset the Windows Update cache",
        "0X80073712" or "0X80073701" or "0X800F0831" or "0X800F081F" => "the component store is damaged or missing files: run DISM RestoreHealth, then SFC",
        "0X800F0922" => "it couldn't finish: often a VPN or proxy, or the System Reserved partition is too small",
        "0X80070643" => "the installer failed; for some security updates the recovery partition is too small",
        "0X80070070" => "not enough disk space",
        "0X80070008" => "not enough memory was free: close programs or restart, then try again",
        "0X80070005" => "access was denied: security software may be blocking it",
        "0X80070020" => "a file was in use, often by security software",
        "0X8024402C" or "0X80072EE2" or "0X80072EFD" or "0X8024401C" or "0X80244022" or "0X80072F8F" => "Windows Update couldn't reach Microsoft's servers: the network, a proxy, a VPN, or the clock",
        "0X800705B4" => "it timed out",
        "0XC1900101" => "a driver blocked the upgrade: update drivers (especially storage, graphics and Wi-Fi) and unplug extra devices",
        "0X80240017" => "the update doesn't apply to this PC",
        "0X80240FFF" => "an unexpected error that Windows Update has no other code for: the Windows Update log says more (Get-WindowsUpdateLog)",
        _ => null,
    };

    private static SystemFileScan? SystemFiles(List<string> notes)
    {
        var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs", "CBS", "CBS.log");
        try
        {
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return ParseCbs(ReadLines(reader));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add("The CBS log (system file checks) could not be read.");
            return null;
        }

        static IEnumerable<string> ReadLines(StreamReader reader)
        {
            for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
                yield return line;
        }
    }

    /// <summary>One scan in the log: how many components it checked, and what it couldn't repair (key, example).</summary>
    private sealed class FileScan
    {
        public int Components { get; set; }
        public Dictionary<(string Name, bool Wow), (DateTimeOffset? Time, string Text)> Unrepaired { get; } = [];
    }

    /// <summary>
    /// SFC writes "[SR]" lines to CBS.log, in English whatever the display language. A file it couldn't repair counts
    /// until a later line says it was repaired, or a later scan of as many components doesn't name it.
    /// </summary>
    internal static SystemFileScan ParseCbs(IEnumerable<string> lines)
    {
        var scans = new List<FileScan> { new() };
        var repaired = new Dictionary<(string Name, bool Wow), DateTimeOffset?>();
        DateTimeOffset? before = null;
        var batch = 0;
        foreach (var line in lines.Where(l => l.Contains("[SR]", StringComparison.Ordinal)))
        {
            DateTimeOffset? at = line.Length >= 19 && DateTime.TryParseExact(line[..19], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)
                ? new DateTimeOffset(time) : null;
            if (VerifyingLine().Match(line) is { Success: true } verifying && int.TryParse(verifying.Groups[1].Value, CultureInfo.InvariantCulture, out var count))
            {
                // A scan takes the components a hundred at a time and the rest last, so a batch after a smaller one
                // starts another scan. So does a long silence.
                if (batch > 0 && (count > batch || at - before > TimeSpan.FromMinutes(30)))
                    scans.Add(new FileScan());
                batch = count;
                scans[^1].Components += count;
            }
            else if (CannotLine().Match(line) is { Success: true } cannot)
            {
                var start = cannot.Groups[1].Index;
                scans[^1].Unrepaired[(FileName(cannot.Groups[1].Value), line.Contains("Guest= x86", StringComparison.OrdinalIgnoreCase) || line.Contains("arch x86", StringComparison.OrdinalIgnoreCase))] =
                    (at, line[start..Math.Min(line.Length, start + 120)]);
            }
            else if (RepairedLine().Match(line) is { Success: true } repair)
            {
                var key = (FileName(repair.Groups[1].Value), line.Contains(@"\SysWOW64", StringComparison.OrdinalIgnoreCase));
                repaired[key] = at;
                foreach (var scan in scans)
                    scan.Unrepaired.Remove(key);
            }

            before = at ?? before;
        }

        for (var i = 0; i < scans.Count; i++)
        {
            // A scan that was stopped early says nothing about what it didn't reach. Updates add and remove components.
            if (scans.Skip(i + 1).Any(later => later.Components > 0 && later.Components >= scans[i].Components * 9L / 10))
                scans[i].Unrepaired.Clear();
        }

        var current = scans.SelectMany(s => s.Unrepaired).GroupBy(u => u.Key, u => u.Value).Select(g => g.Last()).ToList();
        return new SystemFileScan(repaired.Count, current.Count, current.Count > 0 ? current.Max(u => u.Time) : repaired.Values.Max(), [.. current.Take(5).Select(u => u.Text)]);
    }

    /// <summary>The file's name in a log line, which writes it as [l:12]'x.dll', as "\??\C:\Windows\System32"\[l:12]"x.dll" or plain.</summary>
    private static string FileName(string text) =>
        LengthMark().Replace(text, "").Replace("\"", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal).Split('\\')[^1].Trim().ToLowerInvariant();

    [GeneratedRegex(@"\[SR\] Verifying (\d+)")]
    private static partial Regex VerifyingLine();

    [GeneratedRegex(@"Cannot repair member file (.+?)(?: of |$)")]
    private static partial Regex CannotLine();

    [GeneratedRegex(@"(?:Repairing corrupted file|Repairing file|Repaired file) (.+?)(?: from store| by copying|$)")]
    private static partial Regex RepairedLine();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex LengthMark();

    private static double? FolderGb(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
                return null;
            long total = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })) // a big update leaves 300,000 files here
                total += file.Length;
            return Math.Round(total / 1e9, 2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Before any Windows Update repair: say when an organisation's policy decides where updates come from.</summary>
    internal static List<string> ManagedUpdateFindings(JumpBag.Core.Settings.UpdateManagement updates)
    {
        var findings = new List<string>();
        if (updates.Describe() is { } how)
            findings.Add($"Windows Update is managed by policy ({how}; get_policies shows the details). Repairs won't change that, and a missing update may be the policy working as intended: check with whoever manages this PC before resetting anything.");
        if (updates.RepairLikelyBlocked)
            findings.Add("DISM RestoreHealth probably can't download repair files here: the component repair policy doesn't allow Windows Update, so it would fail after a long wait (0x800f081f, 0x800f0906 or 0x800f0907). It needs a repair source from whoever manages this PC.");
        return findings;
    }

    internal static List<string> Problems(string? store, Dictionary<string, ServiceStatus> services)
    {
        var problems = new List<string>();
        if (store is "repairable")
            problems.Add("The component store (the source Windows repairs itself from) is damaged but repairable: run repair.dism-restorehealth, then repair.sfc.");
        else if (store is "not repairable")
            problems.Add("The component store is damaged beyond DISM's repair: an in-place upgrade (reinstall keeping files and apps) is the fix.");

        foreach (var (name, _) in services.Where(s => s.Value.Disabled))
            problems.Add($"The {name} service is disabled, so Windows Update can't work. \"Debloat\" or \"privacy\" tools often do this. Turn it back on with services.start-type.set name={name} start_type={UpdateServiceDefaults.GetValueOrDefault(name, "Manual")} (Windows' own setting; undo puts back the current one).");
        return problems;
    }

    internal static List<string> Findings(SystemFileScan? files, List<string> restart, List<UpdateFailure> failures, double? cacheGb, List<string>? waiting = null)
    {
        var findings = new List<string>();

        if (files is { UnrepairableFiles: > 0 })
            findings.Add($"SFC found {files.UnrepairableFiles} system file(s) it couldn't repair (last on {files.LastProblem:yyyy-MM-dd}): run DISM RestoreHealth first, then SFC again.");
        else if (files is { RepairedFiles: > 0 })
            findings.Add($"SFC repaired {files.RepairedFiles} system file(s) (last on {files.LastProblem:yyyy-MM-dd}).");

        if (restart.Count > 0)
            findings.Add($"A restart is pending: {string.Join("; ", restart)}. Restart before repairing or updating anything else.");
        else if (waiting is { Count: > 0 })
            findings.Add($"{waiting.Count} file(s) are waiting to be replaced or deleted at the next restart, such as {waiting[0]}. An installer or a driver left them. Some installers refuse to run until then, and nothing else has to wait.");

        foreach (var group in failures.GroupBy(f => f.Code).OrderByDescending(g => g.Count()))
        {
            var f = group.First();
            findings.Add($"{group.Count()} update installation(s) failed with {f.Code} and haven't installed since (last: {f.Update}, {f.Time:yyyy-MM-dd}){(f.Meaning is null ? "." : $": {f.Meaning}.")}");
        }

        if (cacheGb > 5)
            findings.Add($"The Windows Update download cache holds {cacheGb:0.#} GB.");
        return findings;
    }
}
