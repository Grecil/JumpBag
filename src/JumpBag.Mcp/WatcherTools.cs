using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Watcher;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only watcher findings.</summary>
[McpServerToolType]
public static class WatcherTools
{
    [McpServerTool(Name = "get_watcher_findings", Title = "Watcher findings", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("What the watcher noticed, explained: boots much slower than usual (with what Windows says slowed them and what changed since the boot before: drivers, services, apps, updates), unclean shutdowns, blue screens, disk errors, file system damage, hardware errors, repeated service crashes and failing Windows updates. Each finding has a severity, plain-words explanation, evidence and what to look at next. By default it reads what the installed watcher service found. scan_history=true instead replays the last 30 days of the event logs through the same rules (read-only, a few seconds), which works without the service. Nothing is changed.")]
    public static string GetWatcherFindings(
        [Description("Replay the last 30 days of event logs through the rules instead of reading the service's findings.")] bool scan_history = false)
    {
        var packs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "packs");
        return InsightJson.Serialize(scan_history ? WatcherScan.Scan(packs) : WatcherScan.Read());
    }
}
