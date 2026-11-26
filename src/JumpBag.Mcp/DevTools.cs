using System.ComponentModel;
using JumpBag.Core.Developer;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only developer setup tool.</summary>
[McpServerToolType]
public static class DevTools
{
    [McpServerTool(Name = "get_dev_environment", Title = "Developer setup", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Developer setup on Windows: every user and machine PATH entry (repeats, folders that no longer exist, lengths), which copy of python, node, java, git, go, dotnet, nvcc and other tools actually runs and which copies it hides (with version and the package manager that installed it), Microsoft Store placeholders such as python3.exe that open the Store, package managers (winget, scoop, chocolatey), the NVIDIA GPU with its driver, the newest CUDA it supports, installed CUDA toolkits and whether the driver provides CUDA to WSL, long path support, Developer Mode, and Dev Drives. Nothing is changed and no tool is run except nvidia-smi and fsutil queries.")]
    public static string GetDevEnvironment() => InsightJson.Serialize(DevEnvironmentCollector.Collect());
}
