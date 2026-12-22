using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Sharing;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only file sharing and Remote Desktop tool.</summary>
[McpServerToolType]
public static class SharingTools
{
    [McpServerTool(Name = "get_sharing_status", Title = "File sharing and Remote Desktop", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("File sharing between PCs and Remote Desktop: each network's name and firewall profile (Public or Private), whether the File and Printer Sharing, Network Discovery and Remote Desktop firewall rules are on and for which profiles, the sharing services, folders this PC shares, mapped network drives, SMB signing and guest-logon settings (why a NAS stops working on Windows 11 24H2), SMB1, and Remote Desktop: whether this edition can host it, on or off, Network Level Authentication, port, and Credential Guard blocking saved passwords. Problems and findings name the action that fixes each one.")]
    public static string GetSharingStatus() => InsightJson.Serialize(SharingCollector.Collect());
}
