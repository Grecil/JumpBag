using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Peripherals;

public sealed record PrinterInfo(string Name, bool Default, bool Network, bool Offline, string Status, string? Driver, int Jobs, int StuckJobs);

/// <summary>A queued print job: its printer, document, owner and status.</summary>
public sealed record PrintJobInfo(string Printer, string? Document, string? Owner, string Status, bool Stuck);

public sealed record PrintersReport
{
    public string? Spooler { get; init; }

    /// <summary>True when Windows picks the default printer itself (the last one used in the current location).</summary>
    public bool? WindowsManagesDefault { get; init; }

    public List<PrinterInfo> Printers { get; init; } = [];
    public List<PrintJobInfo> Jobs { get; init; } = [];

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Printers, the default, stuck jobs and the print spooler. Read-only.</summary>
public static class PrinterCollector
{
    public static PrintersReport Collect()
    {
        var notes = new List<string>();
        var spooler = Wmi.Query(Wmi.Cimv2, "SELECT State, StartMode FROM Win32_Service WHERE Name = 'Spooler'", notes, "Print spooler")
            .Select(s => $"{Wmi.Str(s, "State")}, start {Wmi.Str(s, "StartMode")}").FirstOrDefault();

        // Job names are "printer, id"; the document and its owner are their own properties.
        var jobs = Wmi.Query(Wmi.Cimv2, "SELECT Name, Document, Owner, JobStatus, Status FROM Win32_PrintJob", notes, "Print jobs")
            .Select(j => (Printer: (Wmi.Str(j, "Name") ?? "").Split(',')[0].Trim(), Document: Wmi.Str(j, "Document"), Owner: Wmi.Str(j, "Owner"), Status: $"{Wmi.Str(j, "JobStatus")} {Wmi.Str(j, "Status")}"))
            .ToList();

        var printers = Wmi.Query(Wmi.Cimv2, "SELECT Name, Default, Network, WorkOffline, PrinterStatus, DriverName FROM Win32_Printer", notes, "Printers")
            .Select(p =>
            {
                var name = Wmi.Str(p, "Name") ?? "";
                var mine = jobs.Where(j => j.Printer.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                return new PrinterInfo(
                    name,
                    Wmi.Bool(p, "Default") == true,
                    Wmi.Bool(p, "Network") == true,
                    Wmi.Bool(p, "WorkOffline") == true,
                    StatusName(Wmi.Int(p, "PrinterStatus")),
                    Wmi.Str(p, "DriverName"),
                    mine.Count,
                    mine.Count(j => IsStuck(j.Status)));
            })
            .OrderByDescending(p => p.Default)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var legacy = Reg.Int(RegistryHive.CurrentUser, @"Software\Microsoft\Windows NT\CurrentVersion\Windows", "LegacyDefaultPrinterMode");
        return new PrintersReport
        {
            Spooler = spooler,
            WindowsManagesDefault = legacy is null ? true : legacy == 0,
            Printers = printers,
            Jobs = [.. jobs.Select(j => new PrintJobInfo(j.Printer, j.Document, j.Owner, j.Status.Trim(), IsStuck(j.Status)))],
            Problems = Problems(spooler),
            Findings = Findings(spooler, printers),
            Notes = notes,
        };
    }

    internal static bool IsStuck(string status) =>
        status.Contains("Error", StringComparison.OrdinalIgnoreCase)
        || status.Contains("Deleting", StringComparison.OrdinalIgnoreCase)
        || status.Contains("Blocked", StringComparison.OrdinalIgnoreCase)
        || status.Contains("Paused", StringComparison.OrdinalIgnoreCase);

    internal static string StatusName(int? status) => status switch
    {
        3 => "idle",
        4 => "printing",
        5 => "warming up",
        6 => "stopped printing",
        7 => "offline",
        1 or 2 => "unknown",
        null => "unknown",
        _ => $"status {status}",
    };

    private static bool Disabled(string spooler) => spooler.Contains("Disabled", StringComparison.OrdinalIgnoreCase);

    internal static List<string> Problems(string? spooler)
    {
        var problems = new List<string>();
        if (spooler is not null && !spooler.StartsWith("Running", StringComparison.OrdinalIgnoreCase) && Disabled(spooler))
            problems.Add($"The print spooler is disabled ({spooler}), so nothing can print and printers vanish from Settings. \"Debloat\" tools often do this: services.start-type.set name=Spooler start_type=Automatic.");
        return problems;
    }

    internal static List<string> Findings(string? spooler, List<PrinterInfo> printers)
    {
        var findings = new List<string>();
        if (spooler is not null && !spooler.StartsWith("Running", StringComparison.OrdinalIgnoreCase) && !Disabled(spooler))
            findings.Add($"The print spooler isn't running ({spooler}), so nothing can print. A restart usually starts it again; if it keeps stopping, a printer driver is crashing it (get_devices).");
        foreach (var p in printers.Where(p => p.StuckJobs > 0))
            findings.Add($"{p.Name} has {p.StuckJobs} stuck job(s), which block everything behind them: printers.queue.clear printer=\"{p.Name}\".");
        foreach (var p in printers.Where(p => p.Offline && !p.Name.StartsWith("Microsoft", StringComparison.Ordinal)))
            findings.Add($"{p.Name} is set to work offline: untick \"Use printer offline\" in its print queue window, or check it's on and connected.");
        if (printers.Count > 0 && !printers.Any(p => p.Default))
            findings.Add("No default printer is set.");
        return findings;
    }
}
