using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Virtualization;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only WSL and virtualization tool.</summary>
[McpServerToolType]
public static class WslTools
{
    [McpServerTool(Name = "get_wsl_status", Title = "WSL and virtualization", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("WSL and virtualization, without starting WSL: whether virtualization is on in the firmware and Windows' hypervisor is running (and what keeps it on: Virtual Machine Platform, Hyper-V, Sandbox, Memory Integrity, Credential Guard), the Windows features WSL needs, the WSL version and service, each distro (WSL 1 or 2, default, state, disk size and location, a missing or compressed disk), .wslconfig settings with mistakes WSL would silently ignore, Docker Desktop's data disk, exploit protection overrides on vmcompute.exe, and VirtualBox, VMware and Android emulators that clash with the hypervisor. Pass a WSL error code or message as error to get its meaning, usual causes and fixes, with what this PC shows about it. Reading the boot configuration's hypervisor setting needs administrator rights.")]
    public static string GetWslStatus(
        [Description("Optional: a WSL error code or message the user saw, such as 0x80370114 or Wsl/Service/CreateInstance/MountVhd/ERROR_FILE_NOT_FOUND.")] string? error = null) =>
        InsightJson.Serialize(WslCollector.Collect(error));
}
