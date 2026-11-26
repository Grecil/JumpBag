using System.ComponentModel;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Kernel memory tool. Read-only, unless asked to remember a sample in the agent's own folder.</summary>
[McpServerToolType]
public static class KernelMemoryTools
{
    [McpServerTool(Name = "get_kernel_memory", Title = "Kernel memory and leaks", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Kernel memory, for a PC that gets slower until restarted or runs out of memory with little in use: the nonpaged and paged pools against RAM and uptime; the pool tags using most of them, with the driver behind each (a table of common tags, and for big unknown tags the driver files containing that tag); growth per tag since a sample saved earlier in the same boot, which is what shows a leak; event tracing (ETW) sessions running against Windows' limit (error 1450 at the limit); and processes holding tens of thousands of handles. A single run can't prove a leak: pass remember=true to save a sample (pool sizes only, in %LOCALAPPDATA%\\JumpBag), then call again hours later without restarting. That file is the only thing written; nothing in Windows is changed. Pool tags and trace sessions need administrator rights.")]
    public static string GetKernelMemory([Description("Save this sample to compare with later (only pool sizes are kept).")] bool remember = false) =>
        InsightJson.Serialize(KernelMemoryCollector.Collect(remember));
}
