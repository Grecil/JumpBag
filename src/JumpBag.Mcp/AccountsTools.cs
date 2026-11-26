using System.ComponentModel;
using JumpBag.Core.Accounts;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only accounts and sign-in tool.</summary>
[McpServerToolType]
public static class AccountsTools
{
    [McpServerTool(Name = "get_accounts", Title = "Accounts and sign-in", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Local accounts on this PC (enabled, local or Microsoft account, administrator, password required, last sign-in), whether the current user is an administrator and running elevated, sign-in settings (\"only allow Windows Hello sign-in for Microsoft accounts\", which greys out removing the PIN; the biometric service), the User Account Control level, and user profiles (temporary or corrupt profiles, and folders left by deleted accounts). Passwords and PINs are never read.")]
    public static string GetAccounts() => InsightJson.Serialize(AccountsCollector.Collect());

    [McpServerTool(Name = "get_permissions", Title = "File and folder permissions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Who owns a file or folder and who may use it: the owner (flagged when it's an account this PC doesn't know, typically data from another PC or an earlier Windows install), each permission rule (account, rights, allow or deny, inherited), and whether your account can open it. Explains \"Access denied\" and names the fix.")]
    public static string GetPermissions([Description("Full path of the file or folder.")] string path) =>
        InsightJson.Serialize(PermissionsCollector.Collect(path));
}
