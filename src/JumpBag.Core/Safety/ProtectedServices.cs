namespace JumpBag.Core.Safety;

/// <summary>
/// Services no action may turn off or reconfigure: changing them breaks booting, sign-in, updates,
/// networking, elevation or security. The one change allowed is turning one back on (a start type other
/// than Disabled), which only restores what Windows needs. Changing this list needs a maintainer vote
/// (see docs/SAFETY.md).
/// </summary>
public static class ProtectedServices
{
    private static readonly Dictionary<string, string> Reasons = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows can't run without these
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
        ["Winmgmt"] = "WMI, which Windows and this tool rely on",
        ["EventLog"] = "event logs (evidence for diagnosis)",
        ["Schedule"] = "Task Scheduler, which Windows maintenance relies on",

        // Updates and installation
        ["wuauserv"] = "Windows Update (turning it off leaves security holes open)",
        ["UsoSvc"] = "Windows Update orchestrator",
        ["WaaSMedicSvc"] = "Windows Update repair",
        ["BITS"] = "background downloads used by Windows Update",
        ["TrustedInstaller"] = "Windows Modules Installer (updates and repairs)",
        ["msiserver"] = "Windows Installer (installing and removing apps)",
        ["CryptSvc"] = "cryptographic services (signature checks for updates and apps)",
        ["AppXSvc"] = "installing and running Microsoft Store apps",
        ["ClipSVC"] = "Microsoft Store app licensing",
        ["sppsvc"] = "Windows activation",

        // Security
        ["WinDefend"] = "Microsoft Defender Antivirus",
        ["WdNisSvc"] = "Microsoft Defender network inspection",
        ["Sense"] = "Microsoft Defender for Endpoint",
        ["SecurityHealthService"] = "Windows Security",
        ["wscsvc"] = "Security Center",
        ["mpssvc"] = "Windows Firewall",
        ["BFE"] = "Base Filtering Engine (firewall and IPsec)",

        // Networking
        ["Dhcp"] = "networking (DHCP client)",
        ["Dnscache"] = "networking (DNS client)",
        ["nsi"] = "networking (network store interface)",
        ["NlaSvc"] = "networking (network location awareness)",
        ["netprofm"] = "networking (network list)",
        ["WlanSvc"] = "Wi-Fi",
    };

    /// <summary>
    /// Why a service may not be set to this start type, or null when it may. A protected service may only be
    /// turned back on: Automatic, AutomaticDelayed or Manual. With no start type, any change to it is refused.
    /// </summary>
    public static string? Check(string serviceName, string? startType = null)
    {
        if (!Reasons.TryGetValue(serviceName.Trim(), out var reason))
            return null;
        if (startType is not null && !startType.Trim().Equals("Disabled", StringComparison.OrdinalIgnoreCase))
            return null; // turning a protected service back on only restores what Windows needs
        return $"Service '{serviceName}' is protected: {reason}. It can only be turned back on (Automatic, AutomaticDelayed or Manual), never off.";
    }

    public static bool IsProtected(string serviceName) => Reasons.ContainsKey(serviceName.Trim());
}
