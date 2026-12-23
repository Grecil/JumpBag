namespace JumpBag.Core.Watcher;

/// <summary>What the watcher's findings look like for a reader: the findings, and anything that stopped rules from running.</summary>
public sealed record WatcherReport
{
    /// <summary>"service" when read from the running service's store, "history scan" for a replay of the event logs.</summary>
    public string Source { get; init; } = "";

    public bool ServiceInstalled { get; init; }

    /// <summary>How many rules the scan used. The service's own count isn't in its store, so it's left out there.</summary>
    public int? Rules { get; init; }
    public List<Finding> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public static class WatcherScan
{
    /// <summary>
    /// Replays the last <paramref name="days"/> days of the event logs through the rules into a throwaway
    /// store, so the findings show what the watcher would have said. Reads logs only; nothing is kept.
    /// </summary>
    public static WatcherReport Scan(string packsRoot, int days = Watcher.HistoryDays)
    {
        var folder = Path.Combine(Path.GetTempPath(), "agent-watcher-scan", Guid.NewGuid().ToString("N"));
        try
        {
            using var watcher = new Watcher(packsRoot, folder);
            var findings = watcher.CatchUp(days);
            return new WatcherReport
            {
                Source = "history scan",
                ServiceInstalled = ServiceInstalled(),
                Rules = watcher.Rules.Count,
                Findings = findings.OrderByDescending(f => f.Time).ToList(),
                Notes = watcher.ProblemsSnapshot(),
            };
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>The findings the installed service has written.</summary>
    public static WatcherReport Read(string? folder = null)
    {
        var installed = ServiceInstalled();
        return new WatcherReport
        {
            Source = "service",
            ServiceInstalled = installed,
            Findings = WatchStore.ReadFindings(folder ?? WatchStore.DefaultFolder),
            Notes = installed ? [] : ["The watcher service isn't installed, so nothing is watched between scans. A history scan shows what it would have found."],
        };
    }

    public const string ServiceName = "JumpBag";

    public static bool ServiceInstalled()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");
        return key is not null;
    }
}
