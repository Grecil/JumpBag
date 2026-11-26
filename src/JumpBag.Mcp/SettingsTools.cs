using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Settings;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only everyday settings: update restarts, time zone and clock, keyboards.</summary>
[McpServerToolType]
public static class SettingsTools
{
    [McpServerTool(Name = "get_everyday_settings", Title = "Everyday settings", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Single Windows settings people often ask about: Windows Update active hours, restart reminders, whether a restart is pending, a pause and its end date, and Windows Update policies; the time zone, 'Set time zone automatically', 'Set time automatically', the time server and location access; whether Print Screen opens the Snipping Tool; and the language list with each language's keyboards (ids such as 0409:00020409 and names). Pass find_layout (for example \"international\", \"dvorak\", \"german\") to search the keyboard layouts Windows has, with the id keyboard.layout.add takes. Nothing is changed.")]
    public static string GetEverydaySettings(
        [Description("Optional: part of a keyboard layout name to search for.")] string? find_layout = null) =>
        InsightJson.Serialize(EverydaySettingsCollector.Collect(find_layout));
}
