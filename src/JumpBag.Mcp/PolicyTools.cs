using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Settings;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only Group Policy and MDM tool.</summary>
[McpServerToolType]
public static class PolicyTools
{
    [McpServerTool(Name = "get_policies", Title = "Group Policy and MDM", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Why a setting is greyed out or Windows says \"Some settings are managed by your organization\": whether a domain, Entra ID (work or school account) or an MDM service such as Intune manages the PC, and the Group Policy objects applied; every policy set in the registry (HKLM and HKCU Policies, known restrictions under CurrentVersion\\Policies) and by MDM, with Windows' own defaults left out; and what the well-known ones do (WSUS and held feature versions, automatic updates off, Defender and SmartScreen off, Store and OneDrive blocked, diagnostic data, app permissions forced off, Task Manager or Registry Editor blocked, browser policies and force-installed extensions). Findings say who set them: on a PC no organisation manages, Local Group Policy or a program (privacy tools, installers, adware). Problems warn when Task Manager or Registry Editor is blocked there. Pass find to list only policies whose path, name, value or meaning contains that text (such as \"update\" or \"camera\"). Nothing is changed.")]
    public static string GetPolicies([Description("Optional text to filter the listed policies, such as \"WindowsUpdate\" or \"Edge\".")] string? find = null) =>
        InsightJson.Serialize(PolicyCollector.Collect(find));
}
