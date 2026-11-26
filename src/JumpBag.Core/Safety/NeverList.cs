using System.Text.RegularExpressions;

namespace JumpBag.Core.Safety;

public sealed record NeverRule(string Id, string Description, Regex Pattern);

/// <summary>
/// Operations the agent refuses, whatever the tier, settings or instructions.
/// In phase 0 these rules are enforced by scanning pack scripts in CI.
/// Changing this list needs a maintainer vote (see docs/SAFETY.md).
/// </summary>
public static class NeverList
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private const string RegistryWrite = @"(Set-ItemProperty|New-ItemProperty|reg(\.exe)?\s+add)\b.*";

    public static IReadOnlyList<NeverRule> Rules { get; } =
    [
        new("boot-config",
            "editing boot configuration with bcdedit",
            new Regex(@"\bbcdedit(\.exe)?\b(?!\s+/enum\b)", Options)),

        new("defender-disable",
            "turning off Microsoft Defender protection",
            new Regex(@"Set-MpPreference\b.*-Disable\w+\s+(\$true|1)\b|" + RegistryWrite + @"\b(DisableAntiSpyware|DisableRealtimeMonitoring)\b", Options)),

        new("tamper-protection",
            "changing Tamper Protection",
            new Regex(RegistryWrite + "TamperProtection", Options)),

        new("uac-disable",
            "changing User Account Control (EnableLUA)",
            new Regex(RegistryWrite + @"\bEnableLUA\b", Options)),

        new("firewall-disable",
            "turning off Windows Firewall",
            new Regex(@"advfirewall\s+set\s+\S+\s+state\s+off\b|Set-NetFirewallProfile\b.*-Enabled\s+(\$false|false|0)\b", Options)),

        new("system-files-delete",
            "deleting, moving, renaming or overwriting files in System32 or SysWOW64",
            new Regex(@"\b(Remove-Item|del|rm|rmdir|rd|erase|Move-Item|move|mv|mi|Rename-Item|ren|rni|Set-Content|Add-Content|ac|Clear-Content|clc|Out-File)\b.*\\(System32|SysWOW64)\b", Options)),

        new("remote-code",
            "running code from strings or downloads (Invoke-Expression, DownloadString)",
            new Regex(@"\b(Invoke-Expression|iex)\b|\bDownloadString\b", Options)),

        new("execution-policy",
            "weakening the PowerShell execution policy",
            new Regex(@"Set-ExecutionPolicy\b.*\b(Unrestricted|Bypass)\b", Options)),
    ];

    /// <summary>Returns the rules a single line of script breaks. Comment lines are ignored.</summary>
    public static IEnumerable<NeverRule> Match(string line)
    {
        if (line.TrimStart().StartsWith('#'))
            return [];

        return Rules.Where(rule => rule.Pattern.IsMatch(line));
    }
}
