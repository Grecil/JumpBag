using System.Text.RegularExpressions;

namespace JumpBag.Core.Safety;

public sealed record ProtectedKey(string Id, string Reason, Regex Path, IReadOnlySet<string>? Names = null);

/// <summary>
/// Registry locations no action may write, whatever the tier or approval. They protect security
/// settings (the Never list in registry form) and the places malware uses to persist or escalate.
/// Changing this list needs a maintainer vote (see docs/SAFETY.md).
/// </summary>
public static class ProtectedRegistry
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ControlSet = @"^HKLM\\SYSTEM\\(CurrentControlSet|ControlSet\d{3})";

    private static HashSet<string> Names(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ProtectedKey> Keys { get; } =
    [
        new("security-hives", "the SAM and SECURITY hives hold accounts and secrets", new Regex(@"^HKLM\\(SAM|SECURITY)(\\|$)", Options)),
        new("boot-config", "boot configuration (BCD) can make Windows unbootable", new Regex(@"^HKLM\\BCD00000000(\\|$)", Options)),
        new("lsa", "LSA settings control sign-in and credential protection", new Regex(ControlSet + @"\\Control\\Lsa(\\|$)", Options)),
        new("security-providers", "security providers load into sign-in", new Regex(ControlSet + @"\\Control\\SecurityProviders(\\|$)", Options)),
        new("secure-boot", "Secure Boot state", new Regex(ControlSet + @"\\Control\\SecureBoot(\\|$)", Options)),
        new("device-guard", "VBS and Memory Integrity have their own Confirm-tier action with a warning", new Regex(ControlSet + @"\\Control\\(DeviceGuard|CI)(\\|$)", Options)),
        new("boot-execute", "programs that run before Windows starts", new Regex(ControlSet + @"\\Control\\Session Manager$", Options), Names("BootExecute", "SetupExecute", "Execute")),
        new("firewall", "Windows Firewall settings", new Regex(ControlSet + @"\\Services\\SharedAccess\\Parameters\\FirewallPolicy(\\|$)|^HKLM\\SOFTWARE\\Policies\\Microsoft\\WindowsFirewall(\\|$)", Options)),
        new("security-services", "security services (Defender, firewall, Security Center, event log)", new Regex(ControlSet + @"\\Services\\(WinDefend|WdNisSvc|WdNisDrv|WdFilter|WdBoot|Sense|SecurityHealthService|wscsvc|mpssvc|BFE|EventLog)(\\|$)", Options)),
        new("defender", "Microsoft Defender settings, including Tamper Protection", new Regex(@"^HKLM\\SOFTWARE\\(Policies\\)?Microsoft\\Windows Defender(\\|$)|^HKLM\\SOFTWARE\\Microsoft\\Windows Defender Security Center(\\|$)", Options)),
        new("uac", "User Account Control", new Regex(@"^HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System$", Options),
            Names("EnableLUA", "ConsentPromptBehaviorAdmin", "ConsentPromptBehaviorUser", "PromptOnSecureDesktop", "FilterAdministratorToken",
                  "EnableSecureUIAPaths", "EnableInstallerDetection", "ValidateAdminCodeSignatures", "EnableVirtualization", "LocalAccountTokenFilterPolicy")),
        new("winlogon", "Winlogon shell and startup programs are a common malware hiding place", new Regex(@"^HK(LM|CU)\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows NT\\CurrentVersion\\Winlogon$", Options),
            Names("Shell", "Userinit", "Taskman", "AppSetup", "VMApplet", "DefaultPassword")),
        new("ifeo", "Image File Execution Options can hijack any program", new Regex(@"^HKLM\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows NT\\CurrentVersion\\(Image File Execution Options|SilentProcessExit)(\\|$)", Options)),
        new("appinit", "AppInit_DLLs loads code into every program", new Regex(@"^HKLM\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows NT\\CurrentVersion\\Windows$", Options),
            Names("AppInit_DLLs", "LoadAppInit_DLLs", "RequireSignedAppInit_DLLs")),
        new("software-restriction", "software restriction and AppLocker policies", new Regex(@"^HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\(Safer|SrpV2)(\\|$)", Options)),
        new("uac-bypass", "per-user handlers for these file types and settings are used to bypass UAC", new Regex(@"^HKCU\\Software\\Classes\\(exefile|comfile|batfile|cmdfile|scrfile|piffile|ms-settings|Folder)\\shell(\\|$)", Options)),
        new("jumpbag", "JumpBag's own machine settings, such as the disposable-machine marker that lets round trips run", new Regex(@"^HKLM\\SOFTWARE\\(WOW6432Node\\)?JumpBag(\\|$)", Options)),
        new("environment-hijack", "redirecting the Windows folder variables can hijack system programs", new Regex(@"^HK(CU|LM)\\(Environment|SYSTEM\\(CurrentControlSet|ControlSet\d{3})\\Control\\Session Manager\\Environment)$", Options),
            Names("windir", "SystemRoot", "ComSpec", "PATHEXT")),
    ];

    /// <summary>
    /// The only actions allowed past a protected rule: dedicated, reviewed, Confirm-tier actions that
    /// explain the trade-off to the user. The generic registry pack is never on this list.
    /// Adding an entry needs a maintainer vote, like the list itself.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> SanctionedExceptions { get; } = new Dictionary<string, IReadOnlySet<string>>
    {
        ["device-guard"] = new HashSet<string>(StringComparer.Ordinal) { "compatibility.memory-integrity.disable", "compatibility.memory-integrity.enable" },
    };

    /// <summary>
    /// Returns why a write is refused, or null when it is allowed. <paramref name="actionId"/> lets a
    /// sanctioned action through the one rule it is listed for.
    /// </summary>
    public static string? Check(string path, string? name, string? actionId = null)
    {
        var normalized = Normalize(path);
        if (normalized is null)
            return $"'{path}' is not a supported registry path. Use HKCU:\\... or HKLM:\\... (write per-user file types under HKCU:\\Software\\Classes).";

        foreach (var key in Keys)
        {
            if (!key.Path.IsMatch(normalized))
                continue;
            if (actionId is not null && SanctionedExceptions.TryGetValue(key.Id, out var allowed) && allowed.Contains(actionId))
                continue;
            if (key.Names is null || (name is not null && key.Names.Contains(name)) || name is null)
                return $"{normalized}{(name is null ? "" : $"\\{name}")} is protected: {key.Reason} (rule '{key.Id}').";
        }

        return null;
    }

    /// <summary>"HKCU:\Software\X\" or "HKEY_CURRENT_USER\Software\X" becomes "HKCU\Software\X". Other hives return null.</summary>
    public static string? Normalize(string path)
    {
        var text = path.Trim().Replace('/', '\\').TrimEnd('\\');
        var slash = text.IndexOf('\\');
        var hive = (slash < 0 ? text : text[..slash]).TrimEnd(':').ToUpperInvariant();
        var rest = slash < 0 ? "" : text[slash..];
        while (rest.Contains(@"\\", StringComparison.Ordinal))
            rest = rest.Replace(@"\\", @"\", StringComparison.Ordinal);

        return hive switch
        {
            "HKCU" or "HKEY_CURRENT_USER" => "HKCU" + rest,
            "HKLM" or "HKEY_LOCAL_MACHINE" => "HKLM" + rest,
            _ => null,
        };
    }
}
