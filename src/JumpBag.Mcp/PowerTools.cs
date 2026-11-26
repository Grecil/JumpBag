using System.ComponentModel;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only sleep, wake and throttling tool.</summary>
[McpServerToolType]
public static class PowerTools
{
    [McpServerTool(Name = "get_power_status", Title = "Sleep, wake and throttling", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Sleep, wake and processor throttling: plugged in or on battery; which sleep states work (sleep, Modern Standby, hibernate, Fast Startup); the active power plan with its processor minimum and maximum and whether wake timers are allowed, plugged in and on battery; the processor's current share of its maximum frequency and any performance limit Windows applies; thermal zone temperatures and their limits where the PC reports them; the last two weeks of wakes with what woke the PC (device or wake timer); the devices allowed to wake it; enabled scheduled tasks set to wake it; and what keeps the PC or screen from sleeping right now (powercfg /requests, needs administrator rights). Findings explain repeated wakes, wake timers on battery, sleep blockers, Modern Standby drain, missing sleep, plan caps and throttling. Nothing is changed.")]
    public static string GetPowerStatus() => InsightJson.Serialize(PowerCollector.Collect());
}
