using System.ComponentModel;
using Agent.Core.Appearance;
using Agent.Core.Insight;
using ModelContextProtocol.Server;

namespace Agent.Mcp;

/// <summary>Read-only appearance and ricing tool.</summary>
[McpServerToolType]
public static class AppearanceTools
{
    [McpServerTool(Name = "get_appearance", Title = "Appearance and ricing", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("How Windows looks and what ricing costs: dark or light mode for apps and Windows, accent colour (and whether it follows the wallpaper, shows on the taskbar or title bars), transparency, the wallpaper (picture, colour, slideshow or Spotlight, and how it fits), the cursor scheme, Windows Terminal's default colour scheme and font; the themes ready for theme.apply (yours in %LOCALAPPDATA%\\Agent\\themes, and the built-in ones), each checked, with what's wrong if it can't be applied; and the ricing tools (Rainmeter, Windhawk, GlazeWM, komorebi, Zebar, YASB, Flow Launcher, TranslucentTB, Lively, Nilesoft Shell, PowerToys): installed, running, private memory and CPU share over half a second, with their winget ids. Nothing is changed.")]
    public static string GetAppearance()
    {
        var builtIn = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agent", "packs", "theme", "themes");
        return InsightJson.Serialize(AppearanceCollector.Collect(builtIn));
    }
}
