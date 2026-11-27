using System.ComponentModel;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only event log tool.</summary>
[McpServerToolType]
public static class EventLogTools
{
    [McpServerTool(Name = "query_event_log", Title = "Event Viewer", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Reads any Windows event log, like a filtered Event Viewer: System, Application, Security, Setup, or an Applications and Services log such as Microsoft-Windows-WLAN-AutoConfig/Operational. Filter by level, source (provider), event IDs, days back and words in the message. By default repeats are grouped (source and event ID, with count, first and last time and the latest message), errors and critical events only, over 3 days. Messages come back as written, up to 2,000 characters each. The Security log needs administrator rights. Use the focused tools first when they fit (get_crash_history for blue screens and unexpected shutdowns, get_hardware_health for reliability, get_repair_status for update failures); use this for everything else.")]
    public static string QueryEventLog(
        [Description("Log name. Default System.")] string log = "System",
        [Description("Levels: critical, error, warning, information, verbose, or all. Default critical and error.")] string[]? level = null,
        [Description("Only this source (provider), for example Microsoft-Windows-Kernel-Power or Service Control Manager.")] string? provider = null,
        [Description("Only these event IDs.")] int[]? ids = null,
        [Description("Days back, 1 to 365. Default 3.")] int days = 3,
        [Description("Only events whose message contains this text.")] string? contains = null,
        [Description("Most groups or events to return, 1 to 1000. Default 50.")] int max = 50,
        [Description("Group repeats (default true). False lists events newest first.")] bool group = true)
    {
        try
        {
            return InsightJson.Serialize(EventLogCollector.Query(log, level, provider, ids, days, contains, max, group));
        }
        catch (ArgumentException ex)
        {
            return InsightJson.Serialize(new { error = ex.Message });
        }
    }
}
