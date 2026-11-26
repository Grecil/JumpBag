namespace JumpBag.Core.Safety;

/// <summary>
/// Services no action may reconfigure: changing them breaks booting, sign-in, updates, networking,
/// elevation or security. Changing this list needs a maintainer vote (see docs/SAFETY.md).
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

    /// <summary>Returns why a service may not be reconfigured, or null when it may.</summary>
    public static string? Check(string serviceName) =>
        Reasons.TryGetValue(serviceName.Trim(), out var reason)
            ? $"Service '{serviceName}' is protected: {reason}."
            : null;
}
