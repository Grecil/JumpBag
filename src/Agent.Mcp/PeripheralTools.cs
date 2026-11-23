using System.ComponentModel;
using Agent.Core.Insight;
using Agent.Core.Peripherals;
using ModelContextProtocol.Server;

namespace Agent.Mcp;

/// <summary>Read-only display and audio tools.</summary>
[McpServerToolType]
public static class PeripheralTools
{
    [McpServerTool(Name = "get_displays", Title = "Displays", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Active displays: name, connection (built-in, HDMI, DisplayPort, USB-C), resolution and native resolution, refresh rate and the rates available at this resolution, scaling, and HDR support and state. Flags a display running below its best refresh rate or native resolution, and HDR that's available but off.")]
    public static string GetDisplays() => InsightJson.Serialize(DisplayCollector.Collect());

    [McpServerTool(Name = "get_audio_devices", Title = "Audio devices", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Playback and recording devices with their state (active, disabled, unplugged), the default device most apps use, and the default for calls (communications). Flags no usable device, and calls going to a different device than other apps.")]
    public static string GetAudioDevices() => InsightJson.Serialize(AudioCollector.Collect());

    [McpServerTool(Name = "get_printers", Title = "Printers", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Printers with status, the default, whether Windows manages the default itself, queued and stuck jobs per printer (document names aren't collected), and the print spooler's state. Flags stuck jobs, printers set to work offline, a stopped spooler and no default printer.")]
    public static string GetPrinters() => InsightJson.Serialize(PrinterCollector.Collect());
}
