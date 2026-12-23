using System.ComponentModel;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only "what is busy right now" tool.</summary>
[McpServerToolType]
public static class ActivityTools
{
    [McpServerTool(Name = "get_activity", Title = "What is busy right now", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("What is busy right now, sampled over about a second: total CPU and the processes using most; bytes read and written per process (all I/O the process does: disk, files already in memory, and network); how busy each physical disk is (active %, queue, MB/s); GPU engine use per process (3D, video decode, compute) and video memory per process and per GPU with its name; for NVIDIA cards the temperature, power, what slows the card down now (heat, power supply, power limit) and for how long heat has done so; and Windows' own background work running now (installing updates, Defender scans, search indexing, OneDrive sync). JumpBag's own load is left out and shown as jumpBagCpuPercent, so call this on its own, not together with other tools. Findings explain a disk at 100%, a maxed-out processor or GPU, nearly full video memory, and load that is Windows' own temporary work. Use it when the PC is slow, the disk light is on, the fans are loud or a game stutters. Nothing is changed.")]
    public static string GetActivity() => InsightJson.Serialize(ActivityCollector.Collect());
}
