using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Peripherals;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only camera tool.</summary>
[McpServerToolType]
public static class CameraTools
{
    [McpServerTool(Name = "get_camera", Title = "Cameras and camera access", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Why an app can't use the camera: each camera Windows sees (Windows Hello infrared cameras marked) with its state (working, disabled, driver problem); the camera privacy switch for all apps and the separate one for desktop apps (Zoom, Discord, browsers); a policy turning cameras off; and which apps are using the camera right now. Problems and findings explain no camera found (privacy shutter, camera key, BIOS), a disabled device, each privacy switch, the policy, and a camera held by another app (0xA00F4243). Nothing is changed.")]
    public static string GetCamera() => InsightJson.Serialize(CameraCollector.Collect());
}
