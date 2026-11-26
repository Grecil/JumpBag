using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Peripherals;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only Bluetooth tool.</summary>
[McpServerToolType]
public static class BluetoothTools
{
    [McpServerTool(Name = "get_bluetooth", Title = "Bluetooth", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Why Bluetooth is missing or a device won't connect: the Bluetooth adapter and its driver state (working, disabled, error code); whether Bluetooth is on, off or disabled by a key, switch or BIOS, as Quick Settings shows it; airplane mode; the Bluetooth Support Service; and each paired device (classic or low energy) with whether it's connected, its battery where it reports one, and any device problem. Device names have personal names masked; Bluetooth addresses are never collected. Findings explain a missing or failing adapter, Bluetooth off, airplane mode, a disabled support service, a device needing re-pairing and low batteries. For Bluetooth headphones that sound mono or muffled, see get_audio_devices. Nothing is changed.")]
    public static string GetBluetooth() => InsightJson.Serialize(BluetoothCollector.Collect());
}
