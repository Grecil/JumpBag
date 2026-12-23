using System.ComponentModel;
using JumpBag.Core.Devices;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only device and driver tools.</summary>
[McpServerToolType]
public static class DeviceTools
{
    [McpServerTool(Name = "get_devices", Title = "Devices and drivers", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Devices with problems (Device Manager's yellow marks, with the problem code explained), and the graphics, network, audio, Bluetooth, storage, camera and USB devices, plus other devices whose maker's driver has previous versions on the PC: the installed driver (version, maker, date) and its age, older versions still in the driver store (what a rollback would return to, and which one Windows would pick), and newer versions already on the PC but not in use. With windows_update it also searches Windows Update for driver updates (online, up to a minute). Device serial numbers are never included.")]
    public static string GetDevices(
        [Description("Also search Windows Update for driver updates. Needs the internet; can take up to a minute. Default false.")] bool windows_update = false) =>
        InsightJson.Serialize(DevicesCollector.Collect(windows_update));

    [McpServerTool(Name = "get_crash_history", Title = "Blue screens and crashes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Blue screens and unexpected shutdowns from the event log over the last N days (with the bug check code, its name and usual cause, and for shutdowns whether the PC was asleep or the power button was held); graphicsErrors, the times the graphics driver stopped responding and was restarted without a blue screen (Display 4101) and the errors NVIDIA's driver logged itself (nvlddmkm 13, 14, 153), one entry per hang; crash dump files (minidumps, MEMORY.DMP, and live kernel reports Windows writes when a driver misbehaves without crashing) with the bug check read from each dump's header and the driver a live report names; for small dumps (minidumps, and the dumps Windows keeps with live kernel events where it recovered without a blue screen), the drivers on the crashing stack with their makers and the probable cause (a stop code parameter pointing into a driver, or the first non-Microsoft driver on the stack), read from the dump itself with no debugger or symbols; and whether a kernel debugger is installed. Reading the Minidump folder needs administrator rights.")]
    public static string GetCrashHistory(
        [Description("How many days of events to include (1 to 365). Default 90.")] int days = 90) =>
        InsightJson.Serialize(CrashCollector.Collect(Math.Clamp(days, 1, 365)));

    [McpServerTool(Name = "get_repair_status", Title = "Windows repair status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Whether Windows needs repair: component store health (DISM's quick CheckHealth, needs administrator rights), system files SFC repaired or couldn't repair (from the CBS log), pending restarts and why, the Windows Update services' state, failed update installations over the last N days with each error code explained, and the size of the update download cache. Use it before running SFC or DISM, and when updates keep failing.")]
    public static string GetRepairStatus(
        [Description("Days of Windows Update history to include (1 to 365). Default 60.")] int days = 60) =>
        InsightJson.Serialize(RepairCollector.Collect(Math.Clamp(days, 1, 365)));
}
