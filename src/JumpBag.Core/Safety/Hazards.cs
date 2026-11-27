using System.Text.RegularExpressions;

namespace JumpBag.Core.Safety;

/// <summary>
/// A change that can leave Windows unable to start or sign in, take away a protection, or break Windows' own
/// files. A hazard never blocks anything: the plan names it with what can go wrong and the way back, and the
/// change needs the person's yes (--yes) before it runs.
/// </summary>
public sealed record Hazard(string Kind, string What, string Risk, string WayBack)
{
    public override string ToString() => $"{What}. {Risk} Way back: {WayBack}";
}

/// <summary>
/// Which changes are hazards: registry locations, services and script operations. This replaces the old refusal
/// lists (the Never list, protected registry keys and protected services) with warnings that ask for approval.
/// </summary>
public static class Hazards
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ControlSet = @"^HKLM\\SYSTEM\\(CurrentControlSet|ControlSet\d{3})";

    /// <summary>What can go wrong, and the way back, for each kind of hazard.</summary>
    private static readonly Dictionary<string, (string Risk, string WayBack)> Kinds = new(StringComparer.Ordinal)
    {
        ["boot"] = ("Windows may not start, and BitLocker may ask for its recovery key.",
            "undo puts it back. If Windows doesn't start, use Startup Repair or Safe Mode from Windows RE, and keep the BitLocker recovery key at hand (aka.ms/myrecoverykey)."),
        ["security"] = ("This PC loses a protection against malware or attacks until it's turned back on.",
            "undo turns it back on."),
        ["sign-in"] = ("Signing in, or starting programs, can fail.",
            "undo puts it back. If you can't sign in, Safe Mode can, or Windows RE's command prompt with reg load to edit the hive offline."),
        ["core-service"] = ("Windows may lose what this service provides at the next start.",
            "undo restores the start type, and works offline."),
        ["system-files"] = ("Windows itself can break.",
            "sfc /scannow and DISM /RestoreHealth (the repair.sfc and repair.dism-restorehealth actions) put back Windows' own files."),
        ["test-marker"] = ("It marks this PC as disposable: jumpbag pack roundtrip and scenario run will then make and undo real changes here.",
            "undo removes the marker."),
    };

    private static Hazard Make(string kind, string what) => new(kind, what, Kinds[kind].Risk, Kinds[kind].WayBack);

    private static HashSet<string> Names(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    private sealed record RegistryRule(string Kind, string What, Regex Path, IReadOnlySet<string>? Names = null);

    private static readonly RegistryRule[] RegistryRules =
    [
        new("sign-in", "The SAM or SECURITY hive (accounts and system secrets)", new Regex(@"^HKLM\\(SAM|SECURITY)(\\|$)", Options)),
        new("boot", "The boot configuration (BCD)", new Regex(@"^HKLM\\BCD00000000(\\|$)", Options)),
        new("sign-in", "LSA settings (sign-in and credential protection)", new Regex(ControlSet + @"\\Control\\Lsa(\\|$)", Options)),
        new("sign-in", "Security providers, which load into sign-in", new Regex(ControlSet + @"\\Control\\SecurityProviders(\\|$)", Options)),
        new("boot", "Secure Boot state", new Regex(ControlSet + @"\\Control\\SecureBoot(\\|$)", Options)),
        new("security", "VBS, Memory Integrity or code integrity", new Regex(ControlSet + @"\\Control\\(DeviceGuard|CI)(\\|$)", Options)),
        new("boot", "Programs that run before Windows starts (BootExecute)", new Regex(ControlSet + @"\\Control\\Session Manager$", Options), Names("BootExecute", "SetupExecute", "Execute")),
        new("security", "Windows Firewall settings", new Regex(ControlSet + @"\\Services\\SharedAccess\\Parameters\\FirewallPolicy(\\|$)|^HKLM\\SOFTWARE\\Policies\\Microsoft\\WindowsFirewall(\\|$)", Options)),
        new("security", "A security service (Defender, firewall, Security Center, event log)", new Regex(ControlSet + @"\\Services\\(WinDefend|WdNisSvc|WdNisDrv|WdFilter|WdBoot|Sense|SecurityHealthService|wscsvc|mpssvc|BFE|EventLog)(\\|$)", Options)),
        new("security", "Microsoft Defender settings, Tamper Protection included", new Regex(@"^HKLM\\SOFTWARE\\(Policies\\)?Microsoft\\Windows Defender(\\|$)|^HKLM\\SOFTWARE\\Microsoft\\Windows Defender Security Center(\\|$)", Options)),
        new("security", "User Account Control", new Regex(@"^HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System$", Options),
            Names("EnableLUA", "ConsentPromptBehaviorAdmin", "ConsentPromptBehaviorUser", "PromptOnSecureDesktop", "FilterAdministratorToken",
                  "EnableSecureUIAPaths", "EnableInstallerDetection", "ValidateAdminCodeSignatures", "EnableVirtualization", "LocalAccountTokenFilterPolicy")),
        new("sign-in", "Winlogon's shell and startup programs (also where malware hides)", new Regex(@"^HK(LM|CU)\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows NT\\CurrentVersion\\Winlogon$", Options),
            Names("Shell", "Userinit", "Taskman", "AppSetup", "VMApplet", "DefaultPassword")),
        new("sign-in", "Image File Execution Options, which can replace or stop any program", new Regex(@"^HKLM\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows NT\\CurrentVersion\\(Image File Execution Options|SilentProcessExit)(\\|$)", Options)),
        new("sign-in", "AppInit_DLLs, loaded into every program", new Regex(@"^HKLM\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows NT\\CurrentVersion\\Windows$", Options),
            Names("AppInit_DLLs", "LoadAppInit_DLLs", "RequireSignedAppInit_DLLs")),
        new("security", "Software restriction and AppLocker policies", new Regex(@"^HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\(Safer|SrpV2)(\\|$)", Options)),
        new("sign-in", "How programs, scripts and Settings open for this user (also a way around UAC)", new Regex(@"^HKCU\\Software\\Classes\\(exefile|comfile|batfile|cmdfile|scrfile|piffile|ms-settings|Folder)\\shell(\\|$)", Options)),
        new("test-marker", "JumpBag's disposable-machine marker", new Regex(@"^HKLM\\SOFTWARE\\(WOW6432Node\\)?JumpBag(\\|$)", Options)),
        new("sign-in", "The Windows folder variables (windir, SystemRoot, ComSpec, PATHEXT)", new Regex(@"^HK(CU|LM)\\(Environment|SYSTEM\\(CurrentControlSet|ControlSet\d{3})\\Control\\Session Manager\\Environment)$", Options),
            Names("windir", "SystemRoot", "ComSpec", "PATHEXT")),
    ];

    /// <summary>The hazard of writing this registry key or value (all of a key's values when name is null), or null.</summary>
    public static Hazard? Registry(string path, string? name)
    {
        if (RegistryPaths.Normalize(path) is not { } normalized)
            return null;

        foreach (var rule in RegistryRules)
        {
            if (rule.Path.IsMatch(normalized) && (rule.Names is null || name is null || rule.Names.Contains(name)))
                return Make(rule.Kind, $"{rule.What}: {normalized}{(name is null ? "" : $"\\{name}")}");
        }

        return null;
    }

    /// <summary>Services Windows needs to boot, sign in, update, stay secure or reach the network, and what each provides.</summary>
    private static readonly Dictionary<string, string> CoreServices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RpcSs"] = "core system (Remote Procedure Call)",
        ["RpcEptMapper"] = "core system (RPC endpoint mapper)",
        ["DcomLaunch"] = "core system (DCOM launcher)",
        ["BrokerInfrastructure"] = "core system (background tasks)",
        ["CoreMessagingRegistrar"] = "core system (messaging)",
        ["SystemEventsBroker"] = "core system (system events)",
        ["StateRepository"] = "core system (app state)",
        ["Power"] = "core system (power management)",
        ["PlugPlay"] = "core system (device detection)",
        ["LSM"] = "sign-in (Local Session Manager)",
        ["ProfSvc"] = "sign-in (user profiles)",
        ["UserManager"] = "sign-in (user manager)",
        ["SamSs"] = "sign-in (Security Accounts Manager)",
        ["KeyIso"] = "sign-in and credentials (key isolation)",
        ["VaultSvc"] = "credentials (Credential Manager)",
        ["Appinfo"] = "elevation: without it, Run as administrator stops working",
        ["gpsvc"] = "Group Policy",
        ["Winmgmt"] = "WMI, which Windows and JumpBag rely on",
        ["EventLog"] = "event logs (the evidence for diagnosis)",
        ["Schedule"] = "Task Scheduler, which Windows maintenance relies on",
        ["wuauserv"] = "Windows Update",
        ["UsoSvc"] = "Windows Update orchestrator",
        ["WaaSMedicSvc"] = "Windows Update repair",
        ["BITS"] = "background downloads used by Windows Update",
        ["TrustedInstaller"] = "Windows Modules Installer (updates and repairs)",
        ["msiserver"] = "Windows Installer (installing and removing apps)",
        ["CryptSvc"] = "cryptographic services (signature checks for updates and apps)",
        ["AppXSvc"] = "installing and running Microsoft Store apps",
        ["ClipSVC"] = "Microsoft Store app licensing",
        ["sppsvc"] = "Windows activation",
        ["WinDefend"] = "Microsoft Defender Antivirus",
        ["WdNisSvc"] = "Microsoft Defender network inspection",
        ["Sense"] = "Microsoft Defender for Endpoint",
        ["SecurityHealthService"] = "Windows Security",
        ["wscsvc"] = "Security Center",
        ["mpssvc"] = "Windows Firewall",
        ["BFE"] = "Base Filtering Engine (firewall and IPsec)",
        ["Dhcp"] = "networking (DHCP client)",
        ["Dnscache"] = "networking (DNS client)",
        ["nsi"] = "networking (network store interface)",
        ["NlaSvc"] = "networking (network location awareness)",
        ["netprofm"] = "networking (network list)",
        ["WlanSvc"] = "Wi-Fi",
    };

    /// <summary>Start types from off to fully on.</summary>
    private static readonly string[] Order = ["Disabled", "Manual", "AutomaticDelayed", "Automatic"];

    public static bool IsCoreService(string name) => CoreServices.ContainsKey(name.Trim());

    /// <summary>
    /// The hazard of setting a service's start type, or null. Only core services are hazards, and only when they
    /// are turned down or off (or changed without a start type): turning one further on gives back what Windows needs.
    /// </summary>
    public static Hazard? Service(string name, string? startType = null, string? currentStartType = null)
    {
        if (!CoreServices.TryGetValue(name.Trim(), out var provides))
            return null;
        var wanted = Rank(startType);
        var current = Rank(currentStartType);
        if (wanted > 0 && current >= 0 && wanted >= current)
            return null;

        var now = current >= 0 ? $", now {Order[current]}" : "";
        return new Hazard("core-service", $"Service {name.Trim()} ({provides}{now}) turned down to {startType ?? "a new setting"}",
            $"Windows may lose {provides} at the next start.", Kinds["core-service"].WayBack);
    }

    private static int Rank(string? startType) =>
        startType is null ? -1 : Array.FindIndex(Order, o => o.Equals(startType.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The hazard of changing the owner or permissions of a file or folder, or null: Windows, Program Files and
    /// ProgramData (Windows, updates and apps depend on their permissions), and another account's profile.
    /// </summary>
    public static Hazard? Path(string path)
    {
        string full;
        try
        {
            full = System.IO.Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        static bool Under(string full, string root) =>
            root.Length > 0 && (full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase));

        string[] system =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        ];
        if (system.Any(root => Under(full, root)))
            return Make("system-files", $"The owner and permissions of a system location: {full}");

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var users = System.IO.Path.GetDirectoryName(profile) ?? "";
        if (Under(full, users) && !Under(full, profile) && !Under(full, System.IO.Path.Combine(users, "Public")))
        {
            return new Hazard("other-account", $"The owner and permissions of another account's profile: {full}",
                "That account may lose access to its own files.", "undo puts every item's owner and permissions back exactly.");
        }

        return null;
    }

    private const string RegistryWrite = @"(Set-ItemProperty|New-ItemProperty|reg(\.exe)?\s+add)\b.*";

    /// <summary>An operation in a script that is a hazard, and the commands it is about.</summary>
    public sealed record ScriptRule(string Kind, string What, Regex Pattern, IReadOnlyList<string> Commands);

    /// <summary>Script operations that are hazards, matched against each command rebuilt on one line.</summary>
    public static IReadOnlyList<ScriptRule> ScriptRules { get; } =
    [
        new("boot", "Editing the boot configuration with bcdedit", new Regex(@"\bbcdedit(\.exe)?\b(?!\s+/enum\b)", Options), ["bcdedit"]),
        new("security", "Turning off Microsoft Defender protection",
            new Regex(@"Set-MpPreference\b.*-Disable\w+\s+(\$true|1)\b|" + RegistryWrite + @"\b(DisableAntiSpyware|DisableRealtimeMonitoring)\b", Options),
            ["Set-MpPreference", "Set-ItemProperty", "New-ItemProperty", "reg"]),
        new("security", "Changing Tamper Protection", new Regex(RegistryWrite + "TamperProtection", Options), ["Set-ItemProperty", "New-ItemProperty", "reg"]),
        new("security", "Changing User Account Control (EnableLUA)", new Regex(RegistryWrite + @"\bEnableLUA\b", Options), ["Set-ItemProperty", "New-ItemProperty", "reg"]),
        new("security", "Turning off Windows Firewall",
            new Regex(@"advfirewall\s+set\s+\S+\s+state\s+off\b|Set-NetFirewallProfile\b.*-Enabled\s+(\$false|false|0)\b", Options),
            ["netsh", "Set-NetFirewallProfile"]),
        new("system-files", "Deleting, moving or overwriting files in System32 or SysWOW64",
            new Regex(@"\b(Remove-Item|Move-Item|Rename-Item|Set-Content|Add-Content|Clear-Content|Out-File|del|rmdir|rd|erase|move|ren)\b.*\\(System32|SysWOW64)\b", Options),
            ["Remove-Item", "Move-Item", "Rename-Item", "Set-Content", "Add-Content", "Clear-Content", "Out-File", "cmd"]),
    ];

    /// <summary>The hazards of one command, rebuilt as its real name and arguments on one line.</summary>
    public static IEnumerable<Hazard> Script(string commandLine)
    {
        var name = commandLine.Split(' ', 2)[0];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        foreach (var rule in ScriptRules)
        {
            if (rule.Commands.Contains(name, StringComparer.OrdinalIgnoreCase) && rule.Pattern.IsMatch(commandLine))
                yield return Make(rule.Kind, rule.What);
        }
    }
}

/// <summary>Registry paths as JumpBag writes them.</summary>
public static class RegistryPaths
{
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
