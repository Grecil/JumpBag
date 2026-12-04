using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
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
        Secure(folder);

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

    /// <summary>
    /// The store's folder: SYSTEM and administrators may change it, everyone else on the PC may only read
    /// it, so no program can plant findings or edit the history the rules judge.
    /// </summary>
    private static void Secure(string folder)
    {
        var directory = Directory.CreateDirectory(folder);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var (sid, rights) in new[]
        {
            (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl),
            (new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl),
            (new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute),
        })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, rights, Inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        directory.SetAccessControl(security);
    }
}
