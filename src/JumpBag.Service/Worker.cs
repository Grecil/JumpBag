using System.Diagnostics;
using JumpBag.Core.Watcher;

namespace JumpBag.Service;

/// <summary>
/// The watcher service. On start it catches up on what the event logs recorded while it was stopped,
/// then waits on event log subscriptions: between matching events nothing runs. It only writes findings;
/// it never changes the PC.
/// </summary>
public sealed class Worker(ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using (var self = Process.GetCurrentProcess())
            self.PriorityClass = ProcessPriorityClass.BelowNormal;

        // Installed as <root>\service\jumpbag-service.exe with the packs in <root>\packs (Program Files, admin-only).
        var packs = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "packs"));
        var folder = WatchStore.DefaultFolder;
        foreach (var aside in WatchFolder.Secure(folder))
            logger.LogWarning("Another account had put its own folder or link where the watcher keeps its data. It was moved to {Folder}; the watcher doesn't use it.", aside);

        using var watcher = new Watcher(packs, folder);
        foreach (var problem in watcher.ProblemsSnapshot())
            logger.LogWarning("Rule problem: {Problem}", problem);

        var caughtUp = watcher.CatchUp();
        logger.LogInformation("Watcher started with {Rules} rules; {Findings} finding(s) from history.", watcher.Rules.Count, caughtUp.Count);

        var known = watcher.ProblemsSnapshot().Count;
        watcher.Subscribe(finding => logger.LogInformation("{Severity}: {Title}. {Explanation}", finding.Severity, finding.Title, finding.Explanation));
        foreach (var problem in watcher.ProblemsSnapshot().Skip(known))
            logger.LogWarning("{Problem}", problem);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
