using System.ComponentModel;
using Agent.Core.Accounts;
using Agent.Core.Insight;
using ModelContextProtocol.Server;

namespace Agent.Mcp;

/// <summary>Read-only accounts and sign-in tool.</summary>
[McpServerToolType]
public static class AccountsTools
{
    [McpServerTool(Name = "get_accounts", Title = "Accounts and sign-in", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Local accounts on this PC (enabled, local or Microsoft account, administrator, password required, last sign-in), whether the current user is an administrator and running elevated, sign-in settings (\"only allow Windows Hello sign-in for Microsoft accounts\", which greys out removing the PIN; the biometric service), the User Account Control level, and user profiles (temporary or corrupt profiles, and folders left by deleted accounts). Passwords and PINs are never read.")]
    public static string GetAccounts() => InsightJson.Serialize(AccountsCollector.Collect());
}
