using System.ComponentModel;
using JumpBag.Core.Checkup;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>The quick checks at once, for broad questions.</summary>
[McpServerToolType]
public static class CheckupTools
{
    [McpServerTool(Name = "get_checkup", Title = "PC checkup", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Start here for broad questions (\"something's wrong\", \"check my PC\", \"it's been slow since last week\"). Runs the quick read-only checks at once in about 20 seconds (repair status, crashes, disk and battery health, devices, startup, memory and kernel memory, power, security, policies, a quick network diagnosis, developer setup, WSL, sound, displays, printers, camera, Bluetooth, accounts, sharing, settings, user folders, and the watcher's findings from the last week) and returns findings only. Upstream causes come first (a safety stop after a failed rollback, a pending restart, a failing or nearly full system disk, a PC an organisation manages, memory nearly full), then the rest by severity (problem, warning, info). Each finding names the tool to call for detail and the actions it suggests. notChecked lists what needed administrator rights, timed out, or isn't part of the checkup: don't read silence there as healthy. Nothing is changed; the network diagnosis sends a little test traffic, and one request asks GitHub for the list of JumpBag releases.")]
    public static string GetCheckup() => InsightJson.Serialize(Checkup.Run());
}
