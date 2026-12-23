using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JumpBag.Core;
using JumpBag.Core.Insight;
using JumpBag.Core.Safety;
using Microsoft.Win32;

namespace JumpBag.Engine.Checkpoints;

/// <summary>
/// A registry value as saved: its kind and its data as text (numbers in decimal, multi-strings joined by NUL, bytes in
/// base64). A number of the wrong size, or a type .NET has no name for, has the kind "Raw:" and its Win32 type, and its bytes.
/// </summary>
internal sealed record RegValue([property: JsonPropertyName("k")] string Kind, [property: JsonPropertyName("d")] string Data);

internal sealed record RegValueRef(string Key, string Name);

internal sealed record ServiceInfo(Dictionary<string, RegValue> Values, string? ServiceDll, bool ParametersUnreadable);

internal sealed record RegistryEnvironment(
    Func<string, bool> FileExists,
    string WindowsDirectory,
    Func<string, ServiceInfo?> ReadLiveService)
{
    public static RegistryEnvironment Default { get; } = new(
        File.Exists,
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        RegistryArea.ReadLiveService);
}

internal sealed class RegistrySnapshot
{
    public List<string> Roots { get; set; } = [];
    public Dictionary<string, Dictionary<string, RegValue>> Keys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keys that couldn't be opened: their subtrees are left out of diff and rollback both times.</summary>
    public List<string> Unreadable { get; set; } = [];

    /// <summary>Values that couldn't be read: left out of diff and rollback both times.</summary>
    public List<RegValueRef> UnreadableValues { get; set; } = [];

    public void Normalize()
    {
        Keys = new Dictionary<string, Dictionary<string, RegValue>>(
            Keys.Select(k => KeyValuePair.Create(k.Key, new Dictionary<string, RegValue>(k.Value, StringComparer.OrdinalIgnoreCase))),
            StringComparer.OrdinalIgnoreCase);
    }
}

internal enum RegChangeKind { AddedKey, RemovedKey, AddedValue, RemovedValue, ChangedValue }

internal sealed record RegChange(RegChangeKind Kind, string KeyPath, string? ValueName, RegValue? Old, RegValue? New);

/// <summary>
/// The registry where tweaks live: Explorer, privacy, policies, services and drivers, Control (power, session
/// manager, class filters), environment, startup. Keys that change by themselves (recent files, usage counters,
/// leases, device lists) are left out so a diff shows what someone changed.
/// </summary>
internal sealed partial class RegistryArea : ICheckpointArea
{
    public string Name => "registry";

    private const string FileName = "registry.json.gz";
    private const string FirewallFile = "firewall.wfw";
    private const string Firewall = @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
    private const string Services = @"HKLM\SYSTEM\CurrentControlSet\Services\";

    public static IReadOnlyList<string> DefaultRoots { get; } =
    [
        @"HKCU\Software\Microsoft\Windows\CurrentVersion",
        @"HKCU\Software\Microsoft\Windows NT\CurrentVersion",
        @"HKCU\Software\Microsoft\Windows\Shell",
        @"HKCU\Software\Microsoft\Windows\DWM",
        @"HKCU\Software\Microsoft\InputPersonalization",
        @"HKCU\Software\Microsoft\Personalization",
        @"HKCU\Software\Microsoft\Siuf",
        @"HKCU\Software\Microsoft\GameBar",
        @"HKCU\Software\Policies",
        @"HKCU\Software\Classes",
        @"HKCU\Control Panel",
        @"HKCU\Environment",
        @"HKCU\Keyboard Layout",
        @"HKCU\System\GameConfigStore",
        @"HKLM\SOFTWARE\Policies",
        @"HKLM\SOFTWARE\WOW6432Node\Policies",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
        @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AdvertisingInfo",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SilentProcessExit",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows",
        @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
        @"HKLM\SOFTWARE\Microsoft\Windows\Dwm",
        @"HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting",
        @"HKLM\SOFTWARE\Microsoft\Windows Search",
        @"HKLM\SOFTWARE\Microsoft\Windows Defender\Features", // Tamper Protection. The defender area saves the settings.
        @"HKLM\SOFTWARE\Microsoft\PolicyManager\current",
        @"HKLM\SYSTEM\CurrentControlSet\Control",
        @"HKLM\SYSTEM\CurrentControlSet\Services",

        // Where tweak tools (WinUtil, Win11Debloat) and hand tweaks write, measured in a sandbox.
        @"HKCU\AppEvents\Schemes",
        @"HKCU\Console\%%Startup",
        @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences",
        @"HKCU\Software\Microsoft\Speech_OneCore\Settings",
        @"HKCU\Software\Microsoft\input\TIPC",
        @"HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings",
        @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore",
        @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\CPSS\Store",
        @"HKLM\SYSTEM\Maps",

        // Measured in a clean Windows 11 VM (Sophia): recommended troubleshooting, and context-menu items it adds
        // to keys that exist only machine-wide, so they land in HKLM\SOFTWARE\Classes.
        @"HKLM\SOFTWARE\Microsoft\WindowsMitigation",
        @"HKLM\SOFTWARE\Classes\CABFolder\Shell",
        @"HKLM\SOFTWARE\Classes\Msi.Package\shell",
    ];

    /// <summary>Keys (and their subtrees) that change by themselves: usage history, caches, device and network state, update and antivirus bookkeeping.</summary>
    private static readonly string[] NoisePatterns =
    [
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\(UserAssist|RecentDocs|ComDlg32|TypedPaths|RunMRU|FeatureUsage|SessionInfo|StreamMRU|Streams|WordWheelQuery|MountPoints2|CIDOpen|CIDSave|BamThrottling|TWinUI|Discardable|SearchPlatform|ApplicationViewManagement|VirtualDesktops|StartPage2?|Taskband|LowRegistry|RecentApps|JumpListItems)",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\(CloudStore|Store|PushNotifications|Notifications\\Data|BackgroundAccessApplications|Search\\(JumpListData|RecentApps)|UFH|Shell Extensions\\Cached|ApplicationFrame|TaskManager|Group Policy|CDP|Prelaunch|InstallService|SettingSync|Holographic|ActivityDataModel|Lock Screen\\Creative|DeviceAccess|Diagnostics|SmartActionPlatform|WinTrust\\Trust Providers\\Software Publishing\\Trust Database|AccountPicture|PenWorkspace|Widgets|UserProfileEngagement|Privacy\\CoreParameters|AppHost|Mobility|WindowsCopilot|Capture|GameDVR\\Capture)",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager\\[^\\]+",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\\(Cache|5\.0\\Cache|Wpad)",
        @"HK(CU|LM)\\Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\(ConsentStore\\[^\\]+\\[^\\]+|UsageStatistics|Capabilities)",
        @"HKCU\\Software\\Classes\\Local Settings",
        @"HKCU\\Software\\Microsoft\\Windows\\Shell\\(Bags|BagMRU)",
        @"HKCU\\System\\GameConfigStore\\(Children|Parents)",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\(DesktopSpotlight|IrisService)",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\hns\\State",
        // Power plans are compared by their effective values, in the power area.
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Power\\User",
        @"HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\(AppCompatFlags\\Compatibility Assistant|TaskManager|Network\\Location Awareness|PrinterPorts|Devices|BackgroundModel|HostActivityManager)",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\(bam\\State|[^\\]+\\Enum|Tcpip6?\\Parameters\\Interfaces\\[^\\]+\\[^\\]+|Dnscache\\InterfaceSpecificParameters|iphlpsvc\\Parameters\\Isatap|EventLog\\[^\\]+\\[^\\]+|W32Time\\SecureTimeLimits|Netlogon\\Parameters\\State|vmsmp\\parameters\\(SwitchList|NicList))",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\(hivelist|DeviceClasses|DeviceContainers|DeviceMigration|DeviceContainerPropertyUpdateEvents|Bluetooth|usbflags|Nsi|WDI|Diagnostics|Session Manager\\Power|Power\\(PDC|ModernSleep|EnergyEstimation|Profile\\Events|SecurityDescriptors)|GraphicsDrivers\\(Configuration|Connectivity|ScaleFactors|MonitorDataStore|Feature)|Video\\[^\\]+\\[^\\]+\\(Mon[^\\]*|Settings)|Network\\Uninstalled|WMI\\Autologger\\[^\\]+\\[^\\]+|Class\\[^\\]+\\[0-9]{4}\\(Settings|DisplayDatabase|Ports)|RadioManagement|SystemInformation|StorageHealth|Hvsi|DeviceGuard\\Scenarios\\[^\\]+\\(Status|WasEnabledBy))",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\(Shell Folders|SessionInfo|Volatile|AutoplayHandlers\\(EventHandlersDefaultSelection|KnownDevices)|FolderTypes|SyncRootManager|ShellServiceObjects\\[^\\]+\\State)",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\(Orchestrator|UX\\StateVariables|Auto Update\\(Results|Detect|RequestedAppCategories|Download|Install|ServiceAvailability|EulaStorage|UpdateSessionRestartRequired)|Services\\(Pending|[0-9A-F-]+)|Reporting|OOBE|SLS|UpdatePolicy\\PolicyState|Test|CommitRequired|SetupFlags|StickyUpdates|UpdateHandlers)",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\(Exclusions|Signature Updates|Diagnostics|Reporting|Scan|Threats|Remediation|MpEngine|Features\\Controls|Real-Time Protection\\(Stats|Persistence)|NIS\\(Consumers|Engine)|CoreService|Miscellaneous Configuration\\State|Windows Defender Exploit Guard\\(ASR|Network Protection)\\State|Quarantine|Sense)",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows\\Windows Error Reporting\\(?!LocalDumps)[^\\]+",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Security and Maintenance\\Checks",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\VSS\\Diag",
        // Windows' own bookkeeping. Seen changing with no tool running: Explorer's per-extension Open With lists,
        // the network broker's cache, performance counter indexes. Seen in the WinUtil run, written by Windows
        // rather than the tool: the storage management service's session (which can't be written back even
        // elevated) and System Restore's volatile state.
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\FileExts\\[^\\]+\\(OpenWithList|OpenWithProgids)",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\(NcbService\\NCBKapiNlmCache|WmiApRpl\\Performance|DsmSvc\\State)",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\SystemRestore\\Volatile",
        // What Windows writes as it registers a Store app for the user (a new account's first minutes, a Store
        // update): the app's contracts, packaged COM, background-task capabilities and Explorer's install list.
        @"HKCU\\Software\\Classes\\Extensions\\ContractId",
        @"HK(CU|LM)\\Software\\Classes\\PackagedCom",
        @"HK(CU|LM)\\Software\\Microsoft\\Windows\\CurrentVersion\\Authentication\\LogonUI\\Notifications\\BackgroundCapability",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Package Installation",
        // Left after rollback in every clean-VM run, because Windows writes them again straight away: Windows
        // Update's service cookies and per-category scan times, and Game Bar's error history.
        @"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\(ClientCache|Auto Update\\LastOnlineScanTimeForAppCategory)",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\GameDVR\\Debug",
        // Seen changing by themselves in a clean Windows 11 VM: feature usage reporting (the Overrides next to it
        // are real feature toggles and stay), an isolation session's data, and Secure Boot servicing's record of
        // the device.
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FeatureManagement\\UsageSubscriptions",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\IsolationSession\\Data2",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\Servicing\\DeviceAttributes",
        // A flag Windows sets for the boot in which it applied the SBAT update; seen added with nothing running in
        // the clean Windows 11 VM. (SBAT itself is value noise: everything but OptOut, below.)
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\SBInstalledInCurrentBootCycle",
        // Seen changing by themselves within two days on a PC in use: Start's recommendation rules, the app list kept
        // for a new PC, lock screen pictures, window positions, display state, time service status, the active networks.
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\(RulesEngine|AppListBackup|SoftLanding|WindowProperties)",
        // The same, over three weeks with a Windows update, a Defender platform and app updates in them: Windows' feature
        // tables (levels 0 and 15 of the overrides come with Windows), and its update, boot and certificate records.
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FeatureManagement\\(Definitions|Staged|FeatureInventory|LastKnownGood|Overrides\\(0|15))",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\(AppID\\(CertStore|CertChainStore)|CI\\Aggregation|IntegrityServices|BGFX|Notifications|WMI\\Security|Cryptography\\Ngc|BitLocker\\PcrMon|Session Manager\\(AppCompatCache|Configuration Manager\\Defrag)|Class\\[^\\]+\\[0-9]{4}\\SSTInfo)",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\(DeploymentCallbackInfo|Mitigations|Auto Update\\RebootRequired)",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\(TPM\\WMI\\PcrInfo|mssmbios\\Data|EventLog\\State|ACPI\\Parameters\\WakeUp|NlaSvc\\Parameters\\Cache)",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\(DsRoot|Features\\(EcsConfigs|SCC))",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\\VolatileUserMgrKey",
        // Hyper-V's and Explorer's lists of the network adapters and Store apps there are.
        @"HKLM\\SYSTEM\\CurrentControlSet\\(Services\\VMSVSF\\Parameters\\NdisAdapters|Control\\Network\\\{4D36E972-E325-11CE-BFC1-08002BE10318\}\\Descriptions)",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\AutoplayHandlers\\Handlers\\[a-z0-9]{40,60}!.+",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows Search\\(Tracing\\EventThrottleState|PluginResourceData)",
        @"HKCU\\Software\\Classes\\(NotificationData|AppUserModelId\\NotifyIconGeneratedAumid_[0-9]+)",
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\(AccountsService|ApplicationAssociationToasts|Census|CloudDirect|GamingConfiguration|Explorer\\(LogonStats|Mru|Substrate))",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Authentication\\LogonUI\\Creative",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\(DisplayEnhancementService\\State|FDResPub\\ServiceData|W32Time\\Config\\Status|Dnscache\\Parameters\\DnsActiveIfs)",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\CI\\WhqlOnlyEvaluation",
        // What one version of a Store app registered, under a key named for that version. An update replaces it.
        @"HK(CU|LM)\\.+\\[^\\_]+_[0-9]+(\.[0-9]+){3}_[a-z0-9]+_[^\\_]*_[0-9a-z]{13}",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows Search\\(CatalogNames|Gather|Gathering Manager|CrawlScopeManager|Databases|UsnNotifier|Applications|ProjectModel|FileChangeClientConfigs|Preferences\\Collector|SetupCompletedSuccessfully|VolumeInfoCache|Tri)",
    ];

    private static readonly Regex Noise = new(string.Join('|', NoisePatterns.Select(p => $"^(?:{p})(\\\\|$)")),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Values that change by themselves inside keys that are otherwise kept.</summary>
    private static readonly Regex NoiseValue = new(
        @"^(LastUsedTimeStart|LastUsedTimeStop|LastWriteTime|LastAccessTime|ShutdownTime|Epoch|LastBootSucceeded|LastAliveStamp|LastAliveUptime|DirtyShutdownCount|LastShutdownTime|DhcpIPAddress|DhcpSubnetMask|DhcpServer|Lease|LeaseObtainedTime|LeaseTerminatesTime|T1|T2|DhcpDefaultGateway|DhcpNameServer|DhcpDomain|DhcpInterfaceOptions|DhcpGatewayHardware|DhcpGatewayHardwareCount|LastBoot|CurrentMoveCount|IdleTime|LastScan.*|LastCheck.*|Last.*Time(Stamp)?|.*Timestamp|.*TimeStamp|MRUList(Ex)?|NextRunTime|StartTime|StopTime|PreviousShutdownTime|ScanTime|LastLogOffEndTimePerfCounter|LastTaskOperationHandle|[A-Za-z]+StateLastRun|PeriodicNotificationCount|ParseAutoexec|cmproxyd-.*|BootId|WaitForIdleState|Settings)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Values that change by themselves in one key whose other values are settings: (key, value names). Windows
    /// writes them on its own, and some (TrustedInstaller's Events) can't be written back even elevated. Seen with no
    /// tool running, except TrustedInstaller's Events and System Restore's, seen in the WinUtil run.
    /// </summary>
    private static readonly (string Key, string Values)[] KeyNoiseValues =
    [
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Winlogon\\Notifications\\Components\\TrustedInstaller", "Events"),
        // The proxy as Windows uses it. Its other values have the same layout and counter, and nothing writes them back.
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\\Connections", "(?!DefaultConnectionSettings$).*"),
        // Secure Boot servicing's progress and status reports. (AvailableUpdates, one key up, is a request register
        // with its own rule: see SecureBootRequestsOnlyCleared.)
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\Servicing",
            "SecureBootTelemetryState|BucketHash|ConfidenceLevel|ConfidenceUpdateType|LastParsedBucketDataVersion|TaskState|UEFICA2023Status|WindowsUEFICA2023Capable"),
        // SBAT servicing's own record, added by Windows with nothing running in the clean Windows 11 VM: deleting it
        // could start SBAT servicing again. OptOut, which Microsoft tells dual-boot users to set by hand, stays; so
        // a whole SBAT key added or removed shows only when it holds OptOut (its other values are left out).
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\SBAT", "(?!OptOut$).*"),
        // Seen in a clean Windows 11 VM. Explorer bumps its association counter whenever file types change, so
        // writing it back only makes it move again.
        (@"HK(CU|LM)\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer", "GlobalAssocChangedCounter"),
        // A logger Windows Performance Recorder starts gets a new session GUID each time, and the telemetry service sizes
        // its buffers when it starts; its other values stay.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\WMI\\Autologger\\WPR_initiated_[^\\]+", "GUID|MinimumBuffers|MaximumBuffers"),
        // Error Reporting's own note of the telemetry setting it last saw.
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows\\Windows Error Reporting", "PreviousTelemetryMode"),
        // ReadyBoot's boot plan, retrained by Windows after boots.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\rdyboost\\Parameters", "BootPlan|ReadyBootPlanAge|EffectivePends"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\rdyboost\\Diagnostics", "ReadyBootTrainingCountSinceLastServicing"),
        // A Store app's entry in a file type's Open With list, added as Windows registers the app; the type's
        // default program and other entries stay.
        (@"HKCU\\Software\\Classes\\\.[^\\]+\\OpenWithProgids", "AppX[0-9a-z]{32}"),
        // When Defender last failed to reach its cloud service; left after rollback in every clean-VM run.
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Spynet", "LastMAPSFailureTimeString"),
        // Search's revision stamps for the installed-app list.
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Search", "InstalledPackagedAppsRevision|InstalledWin32AppsRevision|BingFlightAssignments|SnrBundleVersion|WebView2Version"),
        // Seen changing by themselves within two days on a PC in use.
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Start", "Config|LaunchSessionId"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters", "Health"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\UX Configuration", "AdvertiseLastScheduled|SsoLastScheduled|ToastOrSsoTrigger"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Memory Management", "PagefileUsage"),
        // When a feature toggle was last seen in use; the toggle itself stays.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FeatureManagement\\Overrides\\[^\\]+\\[^\\]+", "ImpressionTime"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Srp\\Gp", "LastSmartlockerEnabled|RuleCount"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\GameDVR", "KGLToGCSUpdatedRevision"),
        // Seen over three weeks on a PC in use. The licence (ProductPolicy) and the note that an update waits for the next
        // start (SystemUpdateOnBoot) must never be written back. Of a tray icon, only IsPromoted is someone's choice.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\ProductOptions", "ProductPolicy"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager", "SystemUpdateOnBoot"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Executive", "UuidSequenceNumber"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Session Manager\\Memory Management\\PrefetchParameters", "BaseTime"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control", "LastBootShutdown"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Windows", "CSDBuildNumber"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\CI\\Protected", "RevocationListLastLCUCreationTime"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Lsa", "LsaPid"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\MUI\\StringCacheSettings", "StringCacheGeneration"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Terminal Server", "InstanceID"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Winresume", "ResumeContext"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\Servicing", "Refire.+"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\CrashControl\\FullLiveKernelReports(\\[^\\]+)?", "LastFullLiveReport"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\WMI\\Autologger\\[^\\]+", "FileCounter"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\\{[^\\]+\}", "LastDeleteDate"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Print\\Printers\\[^\\]+", "ChangeID|DeviceInterfaceId|PrintQueueV4DriverDirectory|QueueInstanceId"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Print\\Printers\\[^\\]+\\PrinterDriverData", "V4_Config_.*ChangeID.*"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Print\\Environments\\[^\\]+\\Drivers\\.+", "DriverVersion|DriverDate|InfPath"),
        // The driver packages that use a driver, and a text that only describes.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\[^\\]+", "Owners|Description"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\ACPI\\Parameters", "BatteryFeaturesGranted"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\NetBIOS\\Linkage", "LanaMap"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\IntcOED\\Parameters", @"(Fw|Libs|Topology)(\\.+)?"), // how often Intel's sound driver loaded each file
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\\{[^\\]+\}\\[0-9]{4}", "LTROBFF"), // a Realtek driver writes it as the PC wakes
        (@"HKCU\\Software\\Microsoft\\Windows NT\\CurrentVersion\\TileDataModel\\Migration", "DBDeleted"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\CrossDeviceResume\\Configuration", "PauseFeatureExpiryDate"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\RunNotification", "StartupTNoti.+"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\AutoplayHandlers\\EventHandlers\\.+", "[a-z0-9]{40,60}!.+"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\KslD", "Version"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\TPM", "OsBootCount"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\TPM\\WMI", "AIKEnrollmentErrorCode|AIKCertAcquiredExpired|WindowsAIKHash"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\srvnet\\Parameters", "MajorSequence"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\LanmanServer\\Parameters", "Guid"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\NetBIOS\\Parameters", "MaxLana"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\PushToInstall\\Parameters", "LastAppUpdateRecoveryRunDate"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\W32Time\\TimeProviders\\NtpClient", "SpecialPollTimeRemaining"),
        // The rules Windows' container network writes again at each start, for an address that is new each time.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\SharedAccess\\Parameters\\FirewallPolicy\\FirewallRules", "HNS Container Networking - .+"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Features", "TamperProtectionSource"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Miscellaneous Configuration", "BddUpdateFailure|DeltaUpdateFailure"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows Search", "CurrentVersion"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows\\Dwm", "DwmInitSessionActivityId_[0-9a-f]+"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Windows", "Win32kLastWriteTime"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon", "ShutdownFlags"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Authentication\\LogonUI\\BootAnimation", "updateskips"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Authentication\\LogonUI\\FaceLogon", "CredProvUncompletedInstances"),
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced", "WebSearchProviderPackageVersion"),
        (@"HKCU\\Control Panel\\NotifyIconSettings", "UIOrderList"),
        (@"HKCU\\Control Panel\\NotifyIconSettings\\[0-9]+", "(?!IsPromoted$).*"),
        (@"HKCU\\Software\\Classes\\AppX[0-9a-z]{32}\\(Application|DefaultIcon)", "(ApplicationIcon)?"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer", "LogonCount"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Notifications\\QuietHours", "FullScreenProcess"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Notifications\\Settings", "QuietHoursTelemetryLastRun"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\SearchSettings", "WebSearchInstalledVersion"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Security and Maintenance\\Providers\\.+", "LastKnownState"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\UnifiedConsent\\.+", "lastModified"),
        (@"HKCU\\Software\\Microsoft\\Windows\\Shell\\Copilot", "CopilotLogonTelemetryTime"),
        // Requests Windows uses up at the next start: putting old ones back can rename or delete files that moved on.
        (@"HKLM\\SYSTEM\\(CurrentControlSet|ControlSet\d{3})\\Control\\Session Manager", "PendingFileRenameOperations2?"),
        // SystemRestorePointCreationFrequency is a setting and stays.
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\SystemRestore", "LastIndex|RPSessionInterval|FirstRun"),
    ];

    private static readonly (Regex Key, Regex Values)[] KeyNoise = KeyNoiseValues
        .Select(n => (
            new Regex($"^(?:{n.Key})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
            new Regex($"^(?:{n.Values})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)))
        .ToArray();

    internal static bool IsNoise(string key) => Noise.IsMatch(key);

    /// <summary>Whether the key is noise, or below a key that is.</summary>
    internal static bool IsLeftOut(string key) => AncestorsAndSelf(key).Any(IsNoise);

    internal static bool IsNoiseValue(string key, string name) =>
        KeyNoise.Any(n => n.Key.IsMatch(key) && n.Values.IsMatch(name)) ||
        NoiseValue.IsMatch(name)
        // "Settings" is noise only for the few binary blobs that track windows; elsewhere it's a real setting.
        && (!name.Equals("Settings", StringComparison.OrdinalIgnoreCase) || key.Contains(@"\Explorer\StuckRects", StringComparison.OrdinalIgnoreCase) || key.Contains(@"\Explorer\MMStuckRects", StringComparison.OrdinalIgnoreCase));

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        var snapshot = Read(info.RegistryRoots);
        if (snapshot.Unreadable.Count > 0)
            notes.Add($"registry: {snapshot.Unreadable.Count} key(s) couldn't be read{(info.Elevated ? "" : " without administrator rights")} and are left out.");
        if (snapshot.UnreadableValues.Count > 0)
            notes.Add($"registry: {snapshot.UnreadableValues.Count} value(s) couldn't be read and are left out.");
        foreach (var root in snapshot.Roots.Where(r => !snapshot.Keys.ContainsKey(r) && !snapshot.Unreadable.Contains(r, StringComparer.OrdinalIgnoreCase)))
        {
            if (IsLeftOut(root))
                notes.Add($"registry: {root} isn't saved: Windows changes it by itself, so JumpBag leaves it out.");
            else if (info.Kind == CheckpointKinds.Capture)
                notes.Add($"registry: {root} isn't there now. If it appears later, {(InstalledSince(root, PerUserAppState.Empty) is { } stays ? $"it counts as {stays}" : Under(ProxyKey, root) ? "rollback leaves it" : "rollback removes it")}.");
        }

        CheckpointStore.WriteGzip(Path.Combine(folder, FileName), snapshot);

        // The firewall service doesn't reread its registry: rollback imports the saved policy instead.
        if (info.Elevated && snapshot.Roots.Any(r => Under(Firewall, r)))
        {
            var result = ProcessRunner.Run(System32("netsh.exe"), ["advfirewall", "export", Path.Combine(folder, FirewallFile)], TimeSpan.FromSeconds(60));
            if (result is not { Succeeded: true })
                notes.Add("firewall: the policy couldn't be exported, so rollback writes firewall rules to the registry, which applies after a restart.");
        }
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        var old = CheckpointStore.ReadGzip<RegistrySnapshot>(Path.Combine(folder, FileName));
        if (old is null)
            return [];
        old.Normalize();
        DropNoise(old);
        var now = Read(old.Roots);
        if (now.UnreadableValues.Count > 0)
            notes.Add($"registry: {now.UnreadableValues.Count} value(s) couldn't be read now and are left out.");
        return Compare(old, now, info, windowsBuild: SystemCollector.WindowsBuild());
    }

    /// <summary>
    /// A checkpoint from an older JumpBag may hold keys this one treats as noise: they're dropped before comparing,
    /// or they'd show as removed.
    /// </summary>
    internal static void DropNoise(RegistrySnapshot snapshot)
    {
        foreach (var key in snapshot.Keys.Keys.Where(IsLeftOut).ToList())
            snapshot.Keys.Remove(key);
        foreach (var (key, values) in snapshot.Keys)
        {
            foreach (var name in values.Keys.Where(n => IsNoiseValue(key, n)).ToList())
                values.Remove(name);
        }

        DropUserServiceInstances(snapshot);
    }

    /// <summary>
    /// A per-user service's own key for one sign-in (CDPUserSvc_d3266): Windows makes new ones at each sign-in, from
    /// the service's template, which stays.
    /// </summary>
    private static void DropUserServiceInstances(RegistrySnapshot snapshot)
    {
        const int userServiceInstance = 0x80;
        var instances = snapshot.Keys
            .Where(k => ServiceRoot().IsMatch(k.Key) && DWordValue(k.Value.GetValueOrDefault("Type")) is { } type && (type & userServiceInstance) != 0)
            .Select(k => k.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in snapshot.Keys.Keys.Where(k => AncestorsAndSelf(k).Any(instances.Contains)).ToList())
            snapshot.Keys.Remove(key);
    }

    private static IEnumerable<string> AncestorsAndSelf(string key)
    {
        for (var current = key; current.Contains('\\', StringComparison.Ordinal); current = Parent(current))
            yield return current;
    }

    internal static List<Change> Compare(RegistrySnapshot old, RegistrySnapshot now, CheckpointInfo info, RegistryEnvironment? env = null, string? windowsBuild = null)
    {
        env ??= RegistryEnvironment.Default;
        var sameBuild = info.WindowsBuild is { } then && (windowsBuild is null || then == windowsBuild);
        var unreadable = old.Unreadable.Concat(now.Unreadable).ToList();
        bool Hidden(string key) => unreadable.Any(u => Under(key, u));
        var unreadableValues = old.UnreadableValues.Concat(now.UnreadableValues)
            .Select(v => (v.Key, v.Name))
            .ToHashSet(ValueRefComparer);
        bool HiddenValue(string key, string name) => unreadableValues.Contains((key, name));

        var changes = new List<Change>();
        var filters = old.Keys.Concat(now.Keys).Where(k => FilterListKey().IsMatch(k.Key))
            .SelectMany(k => FilterNames(k.Value.GetValueOrDefault("UpperFilters")).Concat(FilterNames(k.Value.GetValueOrDefault("LowerFilters"))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        void Add(RegChange change, string? before, string? after, string? leftAlone) =>
            changes.Add(Make(change, before, after, leftAlone, PutBackHazard(change, old, now, filters)));
        var removed = old.Keys.Keys.Where(k => !now.Keys.ContainsKey(k) && !Hidden(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = now.Keys.Keys.Where(k => !old.Keys.ContainsKey(k) && !Hidden(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var perUserApps = ComputePerUserApps(added, now, env);
        var devices = new DeviceHistory(old, now);

        // Keys with no values anywhere under them are left out: Windows creates and drops empty ones by itself
        // (policy and IPsec stores, for one), and an empty key rarely changes how anything behaves.
        foreach (var key in removed.Where(k => !removed.Contains(Parent(k))).Order(StringComparer.OrdinalIgnoreCase))
        {
            var values = old.Keys.Where(k => Under(k.Key, key)).Sum(k => k.Value.Count);
            if (values <= 0 || IsAppRegistration(key, old) || IsRollout(key, old.Keys[key], null, sameBuild) || devices.CameOrWent(key))
                continue;
            var leftAlone = RunOnceLeftAlone(RegChangeKind.RemovedKey, key)
                ?? DefenderLeftAlone(key)
                ?? (DeviceInstance().IsMatch(key) ? "a device removed since the checkpoint. Rollback doesn't bring it back" : null)
                ?? devices.DriverUpdated(key)
                ?? (PerUserUninstallKey().IsMatch(key) ? "an app uninstalled since the checkpoint. Rollback doesn't install it again" : null)
                ?? MissingRemovedKeyReason(key, old, now, env);
            Add(new RegChange(RegChangeKind.RemovedKey, key, null, null, null), $"key with {values} value(s)", null, leftAlone);
        }

        foreach (var key in added.Where(k => !added.Contains(Parent(k))).Order(StringComparer.OrdinalIgnoreCase))
        {
            var values = now.Keys.Where(k => Under(k.Key, key)).Sum(k => k.Value.Count);
            if (values == 0 || IsAppRegistration(key, now) || IsRollout(key, null, now.Keys[key], sameBuild) || devices.CameOrWent(key))
                continue;
            var leftAlone = DefenderLeftAlone(key) ?? ProxyNotSaved(key, now) ?? InstalledSince(key, perUserApps) ?? devices.DriverUpdated(key);
            Add(new RegChange(RegChangeKind.AddedKey, key, null, null, null), null, $"key with {values} value(s)", leftAlone);
        }

        foreach (var (key, oldValues) in old.Keys.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!now.Keys.TryGetValue(key, out var newValues) || devices.IsReplaced(key) || IsRollout(key, oldValues, newValues, sameBuild))
                continue;
            var appUpdated = PerUserUninstallKey().IsMatch(key) && oldValues.GetValueOrDefault("DisplayVersion") != newValues.GetValueOrDefault("DisplayVersion");
            var updated = appUpdated ? "the app was updated since the checkpoint. Rollback leaves its entry alone" : devices.DriverUpdated(key);
            var madeAgain = RulesMadeAgain(key, oldValues, newValues);

            // Of an update one row is enough: the version.
            bool Skip(string name) => HiddenValue(key, name) || madeAgain.Contains(name) || IsDriverFact(key, name, updated is not null)
                || (appUpdated && !name.Equals("DisplayVersion", StringComparison.OrdinalIgnoreCase));
            foreach (var (name, value) in oldValues.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (Skip(name))
                    continue;
                if (!newValues.TryGetValue(name, out var current))
                {
                    // Windows' rules for a Store app come and go with the app; one changed since still shows.
                    if (!IsStoreAppRuleValue(key, name) && !SecureBootRequestsOnlyCleared(key, name, value, null))
                    {
                        var leftAlone = updated ?? SecureBootLeftAlone(key, name) ?? DefenderLeftAlone(key, name)
                            ?? RunOnceLeftAlone(RegChangeKind.RemovedValue, key)
                            ?? MissingFilterReasonIfFilter(key, name, value, null, old, now, env);
                        Add(new RegChange(RegChangeKind.RemovedValue, key, name, value, null), Show(value), null, leftAlone);
                    }
                }
                else if (current != value && !SameText(key, value, current) && !SameProxy(key, name, value, current) && !SecureBootRequestsOnlyCleared(key, name, value, current)
                    && !devices.SameBindings(key, value, current) && !IsInstallerWaiting(key, name, value, current) && !IsCloudAddressList(key, name, value, current))
                {
                    var leftAlone = updated ?? SecureBootLeftAlone(key, name) ?? DefenderLeftAlone(key, name)
                        ?? RunOnceLeftAlone(RegChangeKind.ChangedValue, key)
                        ?? FileReplacedSince(key, name, value, current, env)
                        ?? MissingFilterReasonIfFilter(key, name, value, current, old, now, env);
                    Add(new RegChange(RegChangeKind.ChangedValue, key, name, value, current), Show(value, current), Show(current, value), leftAlone);
                }
            }

            foreach (var (name, value) in newValues.Where(v => !oldValues.ContainsKey(v.Key) && !Skip(v.Key) && !IsStoreAppRuleValue(key, v.Key)).OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
            {
                var leftAlone = updated ?? SecureBootLeftAlone(key, name) ?? DefenderLeftAlone(key, name) ?? perUserApps.OpenWithLeftAlone(key, name);
                Add(new RegChange(RegChangeKind.AddedValue, key, name, null, value), null, Show(value), leftAlone);
            }
        }

        return changes;
    }

    private sealed class StringPairIgnoreCaseComparer : IEqualityComparer<(string Key, string Name)>
    {
        public bool Equals((string Key, string Name) x, (string Key, string Name) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Key, y.Key) && StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name);

        public int GetHashCode((string Key, string Name) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }

    private static readonly StringPairIgnoreCaseComparer ValueRefComparer = new();

    private const string ProxyKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections";

    /// <summary>
    /// 0.1.0-beta.1 to beta.3 left the proxy key out of their checkpoints, so it looks added since. Deleting it, or a key
    /// that holds it, would take every proxy setting away, those of VPN connections too.
    /// </summary>
    private static string? ProxyNotSaved(string key, RegistrySnapshot now) =>
        Under(ProxyKey, key) && now.Keys.ContainsKey(ProxyKey)
            ? "this checkpoint doesn't hold the proxy settings Windows uses. Rollback leaves them"
            : null;

    /// <summary>A service, driver, device or per-user app key that appeared: something was installed. Rollback leaves it, as it leaves the program.</summary>
    private static string? InstalledSince(string key, PerUserAppState perUserApps)
    {
        if (ServiceRoot().IsMatch(key))
            return "a service or driver installed since; rollback doesn't remove it (uninstall what added it)";
        if (DeviceInstance().IsMatch(key))
            return "a device installed since; rollback doesn't remove it";
        if (PerUserUninstallKey().IsMatch(key))
            return "an app installed for this user since the checkpoint. Rollback leaves it alone (uninstall it if you don't want it)";
        if (PerUserAppPathsKey().IsMatch(key))
            return "an app path added since the checkpoint. Rollback leaves it alone (uninstall the app that added it)";
        if (perUserApps.ClassKeys.Contains(key))
            return "a file type or handler for an app installed since the checkpoint. Rollback leaves it alone (uninstall the app that added it)";
        return null;
    }

    private sealed record PerUserAppState(HashSet<string> ClassKeys, HashSet<string> ProgIds)
    {
        public static PerUserAppState Empty { get; } = new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));

        public string? OpenWithLeftAlone(string key, string name) =>
            ExtensionOpenWithKey().IsMatch(key) && ProgIds.Contains(name)
                ? "an Open With entry for an app installed since the checkpoint. Rollback leaves it alone"
                : null;
    }

    private static readonly HashSet<string> ClassesContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        @"HKCU\Software\Classes",
        @"HKCU\Software\Classes\CLSID",
        @"HKCU\Software\Classes\WOW6432Node",
        @"HKCU\Software\Classes\WOW6432Node\CLSID",
        @"HKCU\Software\Classes\Interface",
        @"HKCU\Software\Classes\TypeLib",
        @"HKCU\Software\Classes\Directory",
        @"HKCU\Software\Classes\Directory\shell",
        @"HKCU\Software\Classes\*",
        @"HKCU\Software\Classes\*\shell",
    };

    private static PerUserAppState ComputePerUserApps(HashSet<string> added, RegistrySnapshot now, RegistryEnvironment env)
    {
        var installFolders = new List<string>();
        foreach (var key in added.Where(k => PerUserUninstallKey().IsMatch(k)))
        {
            if (now.Keys.TryGetValue(key, out var values))
                AddInstallFolders(values, env, installFolders);
        }

        if (installFolders.Count == 0)
            return PerUserAppState.Empty;

        var topAddedClasses = added
            .Where(k => Under(k, @"HKCU\Software\Classes") && !added.Contains(Parent(k)) && !ClassesContainers.Contains(k))
            .ToList();
        var classKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var progIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var classKey in topAddedClasses)
        {
            if (!PointsInsideInstallFolder(classKey, now, installFolders, env))
                continue;
            classKeys.Add(classKey);
            if (ClassesChild().IsMatch(classKey))
                progIds.Add(classKey[@"HKCU\Software\Classes\".Length..]);
        }

        if (progIds.Count > 0)
        {
            foreach (var classKey in topAddedClasses.Where(k => !classKeys.Contains(k)))
            {
                if (ExtensionKey().IsMatch(classKey) && ExtensionPointsToProgId(classKey, now, progIds))
                    classKeys.Add(classKey);
                else if (ExtensionOpenWithKey().IsMatch(classKey) && OpenWithAllMatchProgIds(classKey, now, progIds))
                    classKeys.Add(classKey);
            }
        }

        return new PerUserAppState(classKeys, progIds);
    }

    private static void AddInstallFolders(Dictionary<string, RegValue> values, RegistryEnvironment env, List<string> installFolders)
    {
        if (values.TryGetValue("InstallLocation", out var location) && location is { Kind: "String" or "ExpandString" })
        {
            if (NormalizeInstallFolder(location.Data, env) is { } folder)
            {
                installFolders.Add(folder);
                return;
            }
        }

        foreach (var name in new[] { "DisplayIcon", "UninstallString", "QuietUninstallString" })
        {
            if (!values.TryGetValue(name, out var entry) || entry is not { Kind: "String" or "ExpandString" })
                continue;
            foreach (var candidate in ExtractPathCandidates(entry.Data))
            {
                if (Path.GetDirectoryName(candidate) is { } dir && NormalizeInstallFolder(dir, env) is { } folder)
                    installFolders.Add(folder);
            }
        }
    }

    private static string? NormalizeInstallFolder(string raw, RegistryEnvironment env)
    {
        var expanded = Environment.ExpandEnvironmentVariables(raw).Trim().Trim('"');
        if (expanded.Length < 3 || !Path.IsPathRooted(expanded) || expanded.StartsWith('\\') && !expanded.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (Path.GetDirectoryName(full) is null || IsTooBroadInstallFolder(full, env.WindowsDirectory))
            return null;
        return full;
    }

    private static bool IsTooBroadInstallFolder(string full, string windowsDir)
    {
        if (windowsDir.Length > 0 && Under(full, Path.TrimEndingDirectorySeparator(windowsDir)))
            return true;
        string[] broadRoots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Path.GetTempPath(),
        ];
        return broadRoots.Where(r => r.Length > 0).Any(r => Under(Path.TrimEndingDirectorySeparator(r), full));
    }

    private static bool PointsInsideInstallFolder(string classKey, RegistrySnapshot now, List<string> installFolders, RegistryEnvironment env)
    {
        foreach (var (_, values) in now.Keys.Where(k => Under(k.Key, classKey)))
        {
            foreach (var value in values.Values)
            {
                if (value is not { Kind: "String" or "ExpandString" } || value.Data.Length == 0)
                    continue;
                foreach (var candidate in ExtractPathCandidates(value.Data))
                {
                    if (installFolders.Any(dir => Under(candidate, dir)) && env.FileExists(candidate))
                        return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<string> ExtractPathCandidates(string raw)
    {
        var text = Environment.ExpandEnvironmentVariables(raw).Trim();
        if (text.StartsWith('@'))
            text = text[1..].TrimStart();
        if (text.Length == 0)
            yield break;

        foreach (Match match in QuotedDrivePath().Matches(text))
        {
            if (TryFullPath(match.Groups[1].Value) is { } quoted)
                yield return quoted;
        }

        if (text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\')
        {
            var trimmed = IconIndexSuffix().Replace(text, "");
            if (TryFullPath(trimmed) is { } full)
                yield return full;
            for (var index = trimmed.LastIndexOf(' '); index > 2; index = trimmed.LastIndexOf(' ', index - 1))
            {
                if (TryFullPath(trimmed[..index]) is { } prefix)
                    yield return prefix;
            }
        }
    }

    private static string? TryFullPath(string path)
    {
        try
        {
            var trimmed = path.Trim().Trim('"');
            if (trimmed.Length < 3 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':' || trimmed[2] != '\\')
                return null;
            return Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool ExtensionPointsToProgId(string extKey, RegistrySnapshot now, HashSet<string> progIds)
    {
        if (now.Keys.TryGetValue(extKey, out var values)
            && values.TryGetValue("", out var defaultVal)
            && defaultVal is { Kind: "String" or "ExpandString" }
            && defaultVal.Data.Trim() is { Length: > 0 } progId)
            return progIds.Contains(progId);
        return OpenWithAllMatchProgIds(extKey + @"\OpenWithProgids", now, progIds);
    }

    private static bool OpenWithAllMatchProgIds(string openWithKey, RegistrySnapshot now, HashSet<string> progIds) =>
        now.Keys.TryGetValue(openWithKey, out var values) && values.Count > 0 && values.Keys.All(progIds.Contains);

    private static string? RunOnceLeftAlone(RegChangeKind kind, string key) =>
        kind is RegChangeKind.RemovedKey or RegChangeKind.RemovedValue or RegChangeKind.ChangedValue && RunOnceKey().IsMatch(key)
            ? "RunOnce commands are used up when they run, so rollback doesn't put them back"
            : null;

    /// <summary>
    /// Resolves a service ImagePath or ServiceDll, including kernel forms (\SystemRoot\, system32\..., \??\, \??\UNC\),
    /// environment variables, quotes and unquoted paths with spaces.
    /// </summary>
    internal static (string Path, bool Exists) ResolveServiceFile(string raw, string windowsDir, Func<string, bool> fileExists, bool bareInSystem32 = false)
    {
        var expanded = Environment.ExpandEnvironmentVariables(raw).Trim();
        if (expanded.Length == 0)
            return ("", false);

        if (expanded.StartsWith('"'))
        {
            var close = expanded.IndexOf('"', 1);
            var inner = close > 1 ? expanded[1..close] : expanded.Trim('"');
            if (NormalizeServicePath(inner, windowsDir, bareInSystem32) is not { } normalized)
                return (inner, false);
            return CheckWithExeFallback(normalized, fileExists, !bareInSystem32);
        }

        if (NormalizeServicePath(expanded, windowsDir, bareInSystem32) is not { } candidate)
            return (expanded, false);

        if (CheckWithExeFallback(candidate, fileExists, !bareInSystem32) is { Exists: true } fullMatch)
            return fullMatch;

        // Unquoted ImagePath can hold arguments after the executable, or spaces inside the path.
        for (var index = candidate.LastIndexOf(' '); index > 0; index = candidate.LastIndexOf(' ', index - 1))
        {
            if (CheckWithExeFallback(candidate[..index].TrimEnd(), fileExists, !bareInSystem32) is { Exists: true } prefixMatch)
                return prefixMatch;
        }

        var firstSpace = candidate.IndexOf(' ');
        return (firstSpace > 0 ? candidate[..firstSpace] : candidate, false);
    }

    private static string? NormalizeServicePath(string path, string windowsDir, bool bareInSystem32)
    {
        var text = path.Trim();
        if (text.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
            return @"\\" + text[@"\??\UNC\".Length..];
        if (text.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
            return text[@"\??\".Length..];
        if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(windowsDir, text[@"\SystemRoot\".Length..]);
        if (text.StartsWith('\\') && !text.StartsWith(@"\\", StringComparison.Ordinal))
            return null; // an NT object path such as \Device\... that File.Exists can't verify
        if (Path.IsPathRooted(text))
            return text;
        return bareInSystem32 && !text.Contains('\\', StringComparison.Ordinal)
            ? Path.Combine(windowsDir, "System32", text)
            : Path.Combine(windowsDir, text);
    }

    private static (string Path, bool Exists) CheckWithExeFallback(string path, Func<string, bool> fileExists, bool tryExe)
    {
        if (fileExists(path))
            return (path, true);
        if (tryExe && Path.GetExtension(path).Length == 0 && fileExists(path + ".exe"))
            return (path + ".exe", true);
        return (path, false);
    }

    private static ServiceInfo ServiceInfoFromSnapshot(string serviceKey, RegistrySnapshot snapshot)
    {
        var values = snapshot.Keys.GetValueOrDefault(serviceKey) ?? new(StringComparer.OrdinalIgnoreCase);
        var paramsKey = serviceKey + @"\Parameters";
        var paramsUnreadable = snapshot.Unreadable.Any(u => Under(paramsKey, u));
        string? serviceDll = null;
        if (snapshot.Keys.TryGetValue(paramsKey, out var paramValues) && paramValues.TryGetValue("ServiceDll", out var dll) && dll is { Kind: "String" or "ExpandString" })
            serviceDll = dll.Data;
        else if (values.TryGetValue("ServiceDll", out var rootDll) && rootDll is { Kind: "String" or "ExpandString" })
            serviceDll = rootDll.Data;
        return new ServiceInfo(values, serviceDll, paramsUnreadable);
    }

    internal static ServiceInfo? ReadLiveService(string serviceKey)
    {
        try
        {
            using var key = Open(serviceKey, create: false);
            if (key is null)
                return null;
            var values = new Dictionary<string, RegValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in key.GetValueNames())
            {
                try
                {
                    if (Encode(key, name) is { } encoded)
                        values[name] = encoded;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidCastException or FormatException or ArgumentException)
                {
                }
            }

            string? serviceDll = null;
            var paramsUnreadable = false;
            try
            {
                using var parameters = key.OpenSubKey("Parameters", writable: false);
                if (parameters?.GetValue("ServiceDll", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string dll)
                    serviceDll = dll;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                paramsUnreadable = true;
            }

            if (serviceDll is null && values.TryGetValue("ServiceDll", out var rootDll) && rootDll is { Kind: "String" or "ExpandString" })
                serviceDll = rootDll.Data;
            return new ServiceInfo(values, serviceDll, paramsUnreadable);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
        {
            return null;
        }
    }

    private static string? MissingServiceFileReason(string serviceKey, ServiceInfo service, string serviceName, RegistryEnvironment env)
    {
        if (service.Values.TryGetValue("ImagePath", out var image))
        {
            if (image is not { Kind: "String" or "ExpandString" } || image.Data.Trim().Length == 0)
                return $"its ImagePath is empty or unreadable, so rollback leaves {serviceName} out";
            var (resolved, exists) = ResolveServiceFile(image.Data, env.WindowsDirectory, env.FileExists);
            if (!exists)
                return $"its file ({resolved}) is gone, so rollback leaves {serviceName} out";
            if (Path.GetFileName(resolved).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (service.ServiceDll is null || service.ServiceDll.Trim().Length == 0)
                    return service.ParametersUnreadable ? null : $"its ServiceDll is missing, so rollback leaves {serviceName} out";
                var (dllPath, dllExists) = ResolveServiceFile(service.ServiceDll, env.WindowsDirectory, env.FileExists, bareInSystem32: true);
                if (!dllExists)
                    return $"its ServiceDll ({dllPath}) is gone, so rollback leaves {serviceName} out";
            }

            return null;
        }

        if (service.Values.TryGetValue("Type", out var typeVal) && DWordValue(typeVal) is 1 or 2 or 8)
        {
            var defaultSys = Path.Combine(env.WindowsDirectory, "System32", "drivers", serviceName + ".sys");
            return env.FileExists(defaultSys) ? null : $"its driver file ({defaultSys}) is gone, so rollback leaves {serviceName} out";
        }

        if (service.Values.ContainsKey("Type") || service.Values.ContainsKey("Start"))
            return $"its ImagePath is missing, so rollback leaves {serviceName} out";
        return null;
    }

    private static string? MissingRemovedKeyReason(string key, RegistrySnapshot old, RegistrySnapshot? now, RegistryEnvironment env, bool requireLiveFilters = false)
    {
        if (ServiceRoot().Match(key) is { Success: true } svc)
        {
            if (MissingServiceFileReason(key, ServiceInfoFromSnapshot(key, old), svc.Groups["name"].Value, env) is { } reason)
                return reason;
        }
        else if (ServiceParametersKey().Match(key) is { Success: true } paramSvc
            && old.Keys.TryGetValue(key, out var paramValues)
            && paramValues.TryGetValue("ServiceDll", out var dll)
            && dll is { Kind: "String" or "ExpandString" })
        {
            var (dllPath, dllExists) = ResolveServiceFile(dll.Data, env.WindowsDirectory, env.FileExists, bareInSystem32: true);
            if (!dllExists)
                return $"its ServiceDll ({dllPath}) is gone, so rollback leaves {paramSvc.Groups["name"].Value}'s Parameters key out";
        }

        foreach (var (filterKey, values) in old.Keys.Where(k => Under(k.Key, key) && FilterListKey().IsMatch(k.Key)))
        {
            foreach (var name in new[] { "UpperFilters", "LowerFilters" })
            {
                if (values.TryGetValue(name, out var filterValue)
                    && MissingFilterReason(filterKey, name, filterValue, null, requireLiveFilters ? null : old, requireLiveFilters ? null : now, env) is { } filterReason)
                    return filterReason;
            }
        }

        return null;
    }

    private static bool IsFilterListValue(string key, string? name) =>
        name is not null
        && (name.Equals("UpperFilters", StringComparison.OrdinalIgnoreCase) || name.Equals("LowerFilters", StringComparison.OrdinalIgnoreCase))
        && FilterListKey().IsMatch(key);

    private static string[] FilterNames(RegValue? value) => value switch
    {
        { Kind: "MultiString" } => value.Data.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        { Kind: "String" or "ExpandString" } when value.Data.Trim() is { Length: > 0 } single => [single],
        _ => [],
    };

    private static string? MissingFilterReasonIfFilter(string key, string name, RegValue? oldValue, RegValue? nowValue, RegistrySnapshot old, RegistrySnapshot now, RegistryEnvironment env) =>
        IsFilterListValue(key, name) ? MissingFilterReason(key, name, oldValue, nowValue, old, now, env) : null;

    private static string? MissingFilterReason(string filterKey, string valueName, RegValue? oldValue, RegValue? nowValue, RegistrySnapshot? old, RegistrySnapshot? now, RegistryEnvironment env)
    {
        var existing = FilterNames(nowValue).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toRestore = FilterNames(oldValue).Where(n => !existing.Contains(n));
        var controlSet = FilterListKey().Match(filterKey).Groups["set"].Value;
        foreach (var filterName in toRestore)
        {
            var serviceKey = $@"HKLM\SYSTEM\{controlSet}\Services\{filterName}";
            ServiceInfo? service = null;
            if (now is not null && now.Keys.ContainsKey(serviceKey))
                service = ServiceInfoFromSnapshot(serviceKey, now);
            else if (old is not null && old.Keys.ContainsKey(serviceKey)
                && !old.Unreadable.Concat(now?.Unreadable ?? []).Any(u => Under(serviceKey, u))
                && old.Roots.Any(r => Under(serviceKey, r)))
                service = ServiceInfoFromSnapshot(serviceKey, old);
            else
                service = env.ReadLiveService(serviceKey);

            if (service is null)
                return $"filter driver '{filterName}' has no service key, so rollback leaves {valueName} alone";
            if (!service.Values.ContainsKey("ImagePath") && !service.Values.ContainsKey("Type") && !service.Values.ContainsKey("Start"))
                return $"filter driver '{filterName}' has no ImagePath, Type or Start, so rollback leaves {valueName} alone";
            if (MissingServiceFileReason(serviceKey, service, filterName, env) is { } fileReason)
                return $"filter driver '{filterName}' can't load ({fileReason}), so rollback leaves {valueName} alone";
        }

        return null;
    }

    /// <summary>
    /// SecureBoot\AvailableUpdates is a request register, not a setting: a bit set asks for a Secure Boot update
    /// (DB, DBX, SBAT, the boot manager), and Windows clears that bit once the firmware has it. A bit cleared since is
    /// servicing that finished, so it isn't a change. A bit set since shows, but Windows sets them itself as it rolls
    /// out an update (the 2023 certificates), and rollback can't tell its request from a tool's: cancelling it could
    /// leave the PC on certificates that expire, and writing a cleared bit back would ask the firmware for the update
    /// again (BitLocker recovery, a broken dual-boot loader). So rollback never writes it.
    /// </summary>
    private const string SecureBoot = @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot";
    private const string SecureBootRequests = "AvailableUpdates";

    private static bool IsSecureBootRequests(string key, string? name) =>
        key.Equals(SecureBoot, StringComparison.OrdinalIgnoreCase) && SecureBootRequests.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static int? DWordValue(RegValue? value) =>
        value is { Kind: "DWord" } && int.TryParse(value.Data, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static uint? Bits(RegValue? value) =>
        value is { Kind: "DWord" } && long.TryParse(value.Data, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? unchecked((uint)number) : null;

    /// <summary>True when AvailableUpdates only lost bits since (or went away): Windows finished what was asked.</summary>
    private static bool SecureBootRequestsOnlyCleared(string key, string name, RegValue then, RegValue? now) =>
        IsSecureBootRequests(key, name) && Bits(then) is { } before && (now is null || (Bits(now) is { } after && (after & ~before) == 0));

    private static string? SecureBootLeftAlone(string key, string name) =>
        IsSecureBootRequests(key, name) ? "Secure Boot update requests are Windows' own; rollback leaves them alone" : null;

    /// <summary>Administrators can only read Defender's own key: its settings go through the defender area, and Tamper Protection through its app.</summary>
    private static string? DefenderLeftAlone(string key, string? name = null)
    {
        const string root = @"HKLM\SOFTWARE\Microsoft\Windows Defender";
        if (!Under(key, root))
            return null;
        return "TamperProtection".Equals(name, StringComparison.OrdinalIgnoreCase) && key.Equals(root + @"\Features", StringComparison.OrdinalIgnoreCase)
            ? "only the Windows Security app can change Tamper Protection"
            : "only Defender can write its own registry key. Set-MpPreference changes its settings";
    }

    /// <summary>
    /// A firewall rule Windows makes for a Store app as it registers it for a user: named by the package family,
    /// the user's SID and the direction, e.g. Clipchamp.Clipchamp_yxz26nhyzhsrtS-1-5-21-...-1000-In-Block.
    /// </summary>
    internal static bool IsStoreAppRule(string name) => StoreAppRule().IsMatch(name);

    /// <summary>Whether the live policy holds Store app rules the saved one doesn't: importing the saved policy would drop them.</summary>
    internal static bool StoreAppRulesAddedSince(IEnumerable<string> saved, IEnumerable<string> live)
    {
        var before = saved.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return live.Any(name => IsStoreAppRule(name) && !before.Contains(name));
    }

    /// <summary>
    /// What Windows adds as it registers a Store app for the user, and drops as it unregisters one: the app's ProgID
    /// (AppX and a 32-character hash) and a bare protocol key (only "URL:name" and URL Protocol, no handler of its
    /// own: the app's package says what opens it). Values a tool writes into a ProgID that was already there still
    /// show, as does a protocol with a command of its own.
    /// </summary>
    private static bool IsAppRegistration(string key, RegistrySnapshot snapshot)
    {
        if (AppXProgId().IsMatch(key))
            return true;
        if (!ClassesChild().IsMatch(key))
            return false;
        var under = snapshot.Keys.Where(k => Under(k.Key, key) && k.Value.Count > 0).ToList();
        return under.Count == 1 && under[0].Key.Equals(key, StringComparison.OrdinalIgnoreCase)
            && under[0].Value.Count == 2
            && under[0].Value.TryGetValue("", out var name) && name.Data.StartsWith("URL:", StringComparison.OrdinalIgnoreCase)
            && under[0].Value.ContainsKey("URL Protocol");
    }

    private static bool IsStoreAppRuleValue(string key, string name) =>
        key.EndsWith(@"\FirewallRules", StringComparison.OrdinalIgnoreCase) && Under(key, Firewall) && IsStoreAppRule(name);

    [GeneratedRegex(@"^[^_\\]+_[0-9a-z]{13}S-1-5-21-[0-9-]+-(In|Out)-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StoreAppRule();

    [GeneratedRegex(@"^HKCU\\Software\\Classes\\AppX[0-9a-z]{32}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppXProgId();

    [GeneratedRegex(@"^HKCU\\Software\\Classes\\[^\\]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClassesChild();

    /// <summary>
    /// HKLM, and a user's policy keys where only administrators can write them. That's the default for Software\Policies
    /// and CurrentVersion\Policies, but not on every PC, so this asks for the key, or the nearest one above it.
    /// </summary>
    internal static bool NeedsAdmin(string keyPath)
    {
        if (keyPath.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!keyPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) || !$@"{keyPath}\".Contains(@"\Policies\", StringComparison.OrdinalIgnoreCase))
            return false;

        for (var path = keyPath[5..]; path.Length > 0; path = path[..Math.Max(path.LastIndexOf('\\'), 0)])
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(path, writable: true);
                if (key is not null)
                    return false;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    private static Change Make(RegChange change, string? before, string? after, string? cantPutBack = null, Hazard? hazard = null)
    {
        var (area, item, friendlyBefore, friendlyAfter) = Describe(change, before, after);
        return new Change
        {
            Area = area,
            Item = item,
            What = change.Kind switch
            {
                RegChangeKind.AddedKey or RegChangeKind.AddedValue => "added",
                RegChangeKind.RemovedKey or RegChangeKind.RemovedValue => "removed",
                _ => "changed",
            },
            Before = friendlyBefore,
            After = friendlyAfter,
            CantPutBack = cantPutBack,
            NeedsAdmin = NeedsAdmin(change.KeyPath),
            Hazard = hazard,
            Key = change,
        };
    }

    /// <summary>
    /// Putting it back is a hazard when writing the saved value (or deleting what was added) is one. A driver that was
    /// removed isn't in this PC's registry any more: the snapshots say whether it starts with Windows or is a filter.
    /// </summary>
    private static Hazard? PutBackHazard(RegChange change, RegistrySnapshot old, RegistrySnapshot now, HashSet<string> filters)
    {
        var live = change.Kind switch
        {
            RegChangeKind.ChangedValue or RegChangeKind.RemovedValue => Hazards.Registry(change.KeyPath, change.ValueName, change.Old is { Kind: "DWord" } ? change.Old.Data : null),
            RegChangeKind.AddedValue => Hazards.Registry(change.KeyPath, change.ValueName),
            _ => Hazards.Registry(change.KeyPath, null) ?? Hazards.CoversProtectedKey(change.KeyPath),
        };
        if (live is not null || change.Kind is not (RegChangeKind.RemovedKey or RegChangeKind.AddedKey) || ServiceRoot().Match(change.KeyPath) is not { Success: true } service)
            return live;

        var name = service.Groups["name"].Value;
        var values = (change.Kind == RegChangeKind.AddedKey ? now : old).Keys.GetValueOrDefault(change.KeyPath);
        return DWordValue(values?.GetValueOrDefault("Start")) is 0 or 1 ? Hazards.Driver($"{name}, a driver Windows loads while it starts: {change.KeyPath}")
            : filters.Contains(name) ? Hazards.Driver($"Filter driver {name}, which Windows loads for a device class or device: {change.KeyPath}")
            : null;
    }

    private static (string Area, string Item, string? Before, string? After) Describe(RegChange change, string? before, string? after)
    {
        var where = change.ValueName is null ? change.KeyPath : $@"{change.KeyPath}\{(change.ValueName.Length == 0 ? "(default)" : change.ValueName)}";
        if (ServiceRoot().Match(change.KeyPath) is { Success: true } service && (IsStart(change.ValueName) || "DelayedAutoStart".Equals(change.ValueName, StringComparison.OrdinalIgnoreCase)))
        {
            var name = service.Groups["name"].Value;
            return IsStart(change.ValueName)
                ? ("services", $"{name} start type", StartName(change.Old), StartName(change.New))
                : ("services", $"{name} delayed start", before, after);
        }

        // A firewall rule is one string value named by its id: shown by its name and what it does.
        if (change.ValueName is not null && change.KeyPath.EndsWith(@"\FirewallRules", StringComparison.OrdinalIgnoreCase)
            && (change.New ?? change.Old) is { Kind: "String" } rule)
        {
            var fields = rule.Data.Split('|').Select(f => f.Split('=', 2)).Where(f => f.Length == 2).GroupBy(f => f[0], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First()[1], StringComparer.OrdinalIgnoreCase);
            var name = fields.GetValueOrDefault("Name") ?? change.ValueName;
            string? Rule(RegValue? value) => value is null ? null : string.Join(' ', value.Data.Split('|').Where(f => f.StartsWith("Action=", StringComparison.Ordinal) || f.StartsWith("Active=", StringComparison.Ordinal) || f.StartsWith("Dir=", StringComparison.Ordinal) || f.StartsWith("App=", StringComparison.Ordinal) || f.StartsWith("RA4=", StringComparison.Ordinal) || f.StartsWith("RPort=", StringComparison.Ordinal) || f.StartsWith("LPort=", StringComparison.Ordinal)));
            return ("firewall", $"firewall rule '{name}' ({change.ValueName})", Rule(change.Old), Rule(change.New));
        }

        return (AreaOf(change.KeyPath), where, before, after);
    }

    internal static string AreaOf(string key)
    {
        if (Under(key, Firewall))
            return "firewall";
        if (Regex.IsMatch(key, @"^HKLM\\SYSTEM\\CurrentControlSet\\Services\\(Tcpip6?|Dnscache|LanmanServer|LanmanWorkstation|NetBT|NlaSvc|WcmSvc|iphlpsvc|Dhcp)(\\|$)", RegexOptions.IgnoreCase))
            return "network";
        if (key.StartsWith(Services, StringComparison.OrdinalIgnoreCase))
            return "services";
        if (Under(key, @"HKLM\SYSTEM\CurrentControlSet\Control\Power"))
            return "power";
        if (Under(key, @"HKLM\SYSTEM\CurrentControlSet\Control\Class"))
            return "drivers";
        if (Under(key, @"HKCU\Environment") || Under(key, @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment"))
            return "environment";
        if (Regex.IsMatch(key, @"\\CurrentVersion\\(Run|RunOnce|Explorer\\StartupApproved)(\\|$)", RegexOptions.IgnoreCase))
            return "startup";
        if (key.Contains(@"\Policies", StringComparison.OrdinalIgnoreCase) || key.Contains(@"\PolicyManager", StringComparison.OrdinalIgnoreCase))
            return "policies";
        return "registry";
    }

    private static string? StartName(RegValue? value) => value is null ? null : value.Kind != "DWord" ? Show(value) : value.Data switch
    {
        "0" => "Boot (0)",
        "1" => "System (1)",
        "2" => "Automatic (2)",
        "3" => "Manual (3)",
        "4" => "Disabled (4)",
        _ => value.Data,
    };

    /// <summary>A value for people: numbers in decimal, strings quoted, bytes in hex. The kind is shown when it differs from the other side's.</summary>
    internal static string Show(RegValue value, RegValue? other = null)
    {
        var text = value.Kind switch
        {
            "DWord" => unchecked((uint)int.Parse(value.Data, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture),
            "QWord" => value.Data,
            "String" or "ExpandString" => $"\"{Clip(value.Data)}\"",
            "MultiString" => $"[{Clip(string.Join(", ", value.Data.Split('\0').Select(s => $"\"{s}\"")))}]",
            _ => Hex(value.Data),
        };
        return other is null || other.Kind == value.Kind ? text : $"{value.Kind} {text}";
    }

    private static string Clip(string text) => text.Length > 120 ? text[..117] + "..." : text;

    private static string Hex(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        if (bytes.Length == 0)
            return "(empty)";
        var hex = Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 24)));
        return bytes.Length > 24 ? $"{hex}... ({bytes.Length} bytes)" : hex;
    }

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        var old = CheckpointStore.ReadGzip<RegistrySnapshot>(Path.Combine(folder, FileName))!;
        old.Normalize();
        var todo = changes.Where(c => c.Key is RegChange && c.CantPutBack is null).ToList();

        // The firewall service doesn't reread its registry: the saved policy is imported, which applies it now. The
        // saved values are then written too, since the import stores some of them differently (a log path's type).
        var firewall = todo.Where(c => c.Area == "firewall").ToList();
        var policy = Path.Combine(folder, FirewallFile);
        // Unless Windows made rules for Store apps since, or an app update made a rule again for its new version (the
        // import would drop them), or no saved policy exists:
        // write the saved values to the registry and tell the person they apply after a restart.
        var rules = Firewall + @"\FirewallRules";
        var importDrops = firewall.Count > 0
            && ImportWouldDropRules(rules, old.Keys.GetValueOrDefault(rules) ?? [], Read([rules]).Keys.GetValueOrDefault(rules) ?? []);
        if (firewall.Count > 0 && (importDrops || !File.Exists(policy)))
        {
            RestoreFirewallToRegistry(firewall, old, importDrops, log, Write);
            todo = todo.Except(firewall).ToList();
        }
        else if (firewall.Count > 0)
        {
            var result = ProcessRunner.Run(System32("netsh.exe"), ["advfirewall", "import", policy], TimeSpan.FromSeconds(120));
            if (result is { Succeeded: true })
            {
                foreach (var change in firewall)
                {
                    try
                    {
                        Write((RegChange)change.Key!, old);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
                    {
                    }

                    log.Record(change, true, "firewall policy imported");
                }
            }
            else
            {
                foreach (var change in firewall)
                    log.Record(change, false, $"netsh advfirewall import failed: {Output(result)}");
            }

            todo = todo.Except(firewall).ToList();
        }

        // Service start types through the Service Control Manager, so they apply now and not only after a restart.
        // DelayedAutoStart is then written as a value, below: sc can't set it together with manual or disabled.
        foreach (var group in todo.Where(c => c.Area == "services" && IsStart(((RegChange)c.Key!).ValueName) && ServiceRoot().IsMatch(((RegChange)c.Key!).KeyPath)).GroupBy(c => ((RegChange)c.Key!).KeyPath, StringComparer.OrdinalIgnoreCase).ToList())
        {
            var name = ServiceRoot().Match(group.Key).Groups["name"].Value;
            old.Keys.TryGetValue(group.Key, out var saved);
            var start = saved?.GetValueOrDefault("Start") is { Kind: "DWord" } startVal ? startVal.Data : null;
            var delayed = saved?.GetValueOrDefault("DelayedAutoStart") is { Kind: "DWord" } delayedVal && delayedVal.Data == "1";
            var mode = start switch
            {
                "0" => "boot",
                "1" => "system",
                "2" => delayed ? "delayed-auto" : "auto",
                "3" => "demand",
                "4" => "disabled",
                _ => null,
            };
            if (mode is null)
                continue; // no saved start type: written as a value below

            var result = ProcessRunner.Run(System32("sc.exe"), ["config", name, "start=", mode], TimeSpan.FromSeconds(30));
            if (result is { Succeeded: true })
            {
                foreach (var change in group)
                    log.Record(change, true, $"sc config {name} start= {mode}");
                todo = todo.Except(group).ToList();
            }
        }

        // Hibernation through powercfg, which also makes or removes hiberfil.sys. Power plans are the power area's.
        foreach (var change in todo.Where(c => HibernationTurnsOn((RegChange)c.Key!, old) is not null).ToList())
        {
            var reg = (RegChange)change.Key!;
            var on = HibernationTurnsOn(reg, old)!.Value;
            var result = ProcessRunner.Run(System32("powercfg.exe"), ["/hibernate", on ? "on" : "off"], TimeSpan.FromSeconds(60));
            if (result is { Succeeded: true })
            {
                // powercfg wrote the value. The checkpoint had none, which means Windows' default: delete it again.
                if (reg.Old is null)
                {
                    try
                    {
                        using var key = OpenWritable(reg.KeyPath);
                        key?.DeleteValue(reg.ValueName!, throwOnMissingValue: false);
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                    {
                        // Hibernation is as the checkpoint had it. The value stays, and the diff shows it as added.
                    }
                }

                log.Record(change, true, $"powercfg /hibernate {(on ? "on" : "off")}");
                todo.Remove(change);
            }
        }

        // Everything else is written to the registry: removed service keys first, then other removed keys, values,
        // filter lists, and finally added keys.
        foreach (var change in todo.OrderBy(c => Order((RegChange)c.Key!)).ThenBy(c => ((RegChange)c.Key!).KeyPath.Length))
        {
            var reg = (RegChange)change.Key!;
            if (RestoreSafetyRefusal(reg, old) is { } refusal)
            {
                log.Record(change, false, refusal);
                log.Notes.Add($"{change.Item}: {refusal}");
                continue;
            }

            try
            {
                log.Record(change, true, Write(reg, old));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
            {
                log.Record(change, false, ex is UnauthorizedAccessException or System.Security.SecurityException
                    ? $"access denied{(reg.KeyPath.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) && !info.Elevated ? "" : " (the key may belong to TrustedInstaller or be protected)")}"
                    : ex.Message);
            }
        }

        if (changes.Any(c => c.Area == "environment"))
            BroadcastEnvironment();
    }

    /// <summary>
    /// Whether rollback turns hibernation on (true) or off (false); null when the change isn't hibernation. An absent
    /// saved value means Windows' default for this PC, which HibernateEnabledDefault holds (on when that's absent too).
    /// </summary>
    internal static bool? HibernationTurnsOn(RegChange reg, RegistrySnapshot old)
    {
        const string power = @"HKLM\SYSTEM\CurrentControlSet\Control\Power";
        if (reg is not { ValueName: "HibernateEnabled" } || reg.Old is not (null or { Kind: "DWord" }) || !reg.KeyPath.Equals(power, StringComparison.OrdinalIgnoreCase))
            return null;
        return (reg.Old ?? old.Keys.GetValueOrDefault(power)?.GetValueOrDefault("HibernateEnabledDefault"))?.Data != "0";
    }

    /// <summary>Importing the saved firewall policy would drop rules made since: Windows' rules for Store apps, or a rule an app update made again.</summary>
    internal static bool ImportWouldDropRules(string rulesKey, Dictionary<string, RegValue> saved, Dictionary<string, RegValue> live) =>
        StoreAppRulesAddedSince(saved.Keys, live.Keys) || RulesMadeAgain(rulesKey, saved, live).Count > 0;

    internal static void RestoreFirewallToRegistry(IReadOnlyList<Change> firewall, RegistrySnapshot old, bool importDrops, RestoreLog log, Func<RegChange, RegistrySnapshot, string> write)
    {
        var reason = importDrops
            ? "importing the saved policy would drop rules Windows or an app update made since"
            : "no saved firewall policy was found";
        var written = 0;
        foreach (var change in firewall.OrderBy(c => Order((RegChange)c.Key!)).ThenBy(c => ((RegChange)c.Key!).KeyPath.Length))
        {
            var reg = (RegChange)change.Key!;
            try
            {
                log.Record(change, true, $"{write(reg, old)}. Applies after a restart ({reason})");
                written++;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
            {
                log.Record(change, false, ex.Message);
            }
        }

        // The verifying diff reads the registry, so it finds nothing left: the person must hear it from here.
        if (written > 0)
        {
            log.Notes.Add(importDrops
                ? "firewall: the firewall rules were written back, but Windows applies them after a restart. Until then, the rules changed since stay in force. The saved policy wasn't imported because importing the saved policy would drop rules Windows or an app update made since."
                : "firewall: no saved policy was found, so the firewall rules were written to the registry. They apply after a restart. Until then, the rules changed since stay in force.");
        }
    }

    /// <summary>Re-checks safety right before writing, in case a file disappeared or a service wasn't put back.</summary>
    private static string? RestoreSafetyRefusal(RegChange reg, RegistrySnapshot old)
    {
        if (RunOnceLeftAlone(reg.Kind, reg.KeyPath) is { } runOnce)
            return runOnce;
        if (reg.Kind == RegChangeKind.RemovedKey)
            return MissingRemovedKeyReason(reg.KeyPath, old, now: null, RegistryEnvironment.Default, requireLiveFilters: true);
        if (reg.Kind is RegChangeKind.RemovedValue or RegChangeKind.ChangedValue && IsFilterListValue(reg.KeyPath, reg.ValueName))
        {
            var liveValue = ReadLiveValue(reg.KeyPath, reg.ValueName!);
            return MissingFilterReason(reg.KeyPath, reg.ValueName!, reg.Old, liveValue, old: null, now: null, RegistryEnvironment.Default);
        }

        return null;
    }

    private static RegValue? ReadLiveValue(string keyPath, string valueName)
    {
        try
        {
            using var key = Open(keyPath, create: false);
            return key is null ? null : Encode(key, valueName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Puts one change back in the registry as the checkpoint saved it; returns what it did.</summary>
    private static string Write(RegChange reg, RegistrySnapshot old)
    {
        switch (reg.Kind)
        {
            case RegChangeKind.RemovedKey:
                foreach (var (key, values) in old.Keys.Where(k => Under(k.Key, reg.KeyPath)).OrderBy(k => k.Key.Length))
                {
                    using var created = Open(key, create: true)!;
                    foreach (var (name, value) in values)
                        SetValue(created, name, value);
                }

                return "key put back";
            case RegChangeKind.AddedKey:
                var (hive, subkey) = Split(reg.KeyPath);
                using (var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                    root.DeleteSubKeyTree(subkey, throwOnMissingSubKey: false);
                return "key deleted";
            case RegChangeKind.AddedValue:
                using (var key = OpenWritable(reg.KeyPath))
                    key?.DeleteValue(reg.ValueName!, throwOnMissingValue: false);
                return "value deleted";
            default:
                using (var key = Open(reg.KeyPath, create: true)!)
                {
                    SetValue(key, reg.ValueName!, WithNewerCounter(reg));
                }

                return "value put back";
        }
    }

    /// <summary>The proxy blob: only its flags, server, bypass list and setup script count. Its counter and detection data change by themselves.</summary>
    private static bool SameProxy(string key, string name, RegValue old, RegValue now) =>
        IsProxyBlob(key, name, old) && now.Kind == "Binary" && ParseProxy(old) is { } then && then == ParseProxy(now);

    private static bool IsProxyBlob(string key, string name, RegValue value) =>
        name.Equals("DefaultConnectionSettings", StringComparison.OrdinalIgnoreCase) && value.Kind == "Binary"
        && key.EndsWith(@"\Internet Settings\Connections", StringComparison.OrdinalIgnoreCase);

    /// <summary>The proxy settings in a blob, or null when the blob is too short or not one.</summary>
    private static JumpBag.Core.Network.ProxySettings.ConnectionSettings? ParseProxy(RegValue value)
    {
        try
        {
            return JumpBag.Core.Network.ProxySettings.ParseConnectionSettings(Convert.FromBase64String(value.Data));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// The saved value, and for the proxy blob with a counter above the live one, as network.ps1 does, so that
    /// Windows takes it as the newer setting.
    /// </summary>
    private static RegValue WithNewerCounter(RegChange reg)
    {
        var value = reg.Old!;
        if (!IsProxyBlob(reg.KeyPath, reg.ValueName!, value) || ReadLiveValue(reg.KeyPath, reg.ValueName!) is not { Kind: "Binary" } live)
            return value;
        try
        {
            var bytes = Convert.FromBase64String(value.Data);
            var now = Convert.FromBase64String(live.Data);
            if (bytes.Length < 8 || now.Length < 8)
                return value;
            BitConverter.GetBytes(BitConverter.ToInt32(now, 4) + 1).CopyTo(bytes, 4);
            return value with { Data = Convert.ToBase64String(bytes) };
        }
        catch (FormatException)
        {
            return value;
        }
    }

    /// <summary>
    /// The same setting written differently. The firewall's policy import rewrites some strings as String where they
    /// were ExpandString, which the firewall service reads the same. A Store app's update writes its new version into
    /// every path and name Windows keeps for it, and the old version is gone. And checkpoints from before 0.1.0-beta.3
    /// saved a type .NET has no name for as an empty None.
    /// </summary>
    private static bool SameText(string key, RegValue old, RegValue now)
    {
        if (old is { Kind: "None", Data: "" } && now.Kind.StartsWith(Raw, StringComparison.Ordinal))
            return true;
        if (old.Kind is not ("String" or "ExpandString" or "MultiString") || now.Kind is not ("String" or "ExpandString" or "MultiString"))
            return false;
        return (old.Data == now.Data && Under(key, Firewall))
            || (old.Kind == now.Kind && Unversioned(old.Data) is var text && text != old.Data && text == Unversioned(now.Data));
    }

    /// <summary>The version in a Store app's full name: Microsoft.WindowsTerminal_1.25.3131.0_x64__8wekyb3d8bbwe.</summary>
    [GeneratedRegex(@"(?<=[^\\_]_)[0-9]+(\.[0-9]+){3}(?=_[a-z0-9]+_[^\\_]*_[0-9a-z]{13})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StoreVersion();

    /// <summary>
    /// The new value names something that is there, and the old one names a file that is gone or the same file of another
    /// version: a program or driver updated itself. Putting the old path back would break it, now or when the updater
    /// clears the old version away.
    /// </summary>
    private static string? FileReplacedSince(string key, string name, RegValue old, RegValue now, RegistryEnvironment env)
    {
        if (old.Kind is not ("String" or "ExpandString") || now.Kind is not ("String" or "ExpandString"))
            return null;

        var service = ServiceKeyAny().IsMatch(key) && (name.Equals("ImagePath", StringComparison.OrdinalIgnoreCase) || name.Equals("ServiceDll", StringComparison.OrdinalIgnoreCase));
        var (was, stillThere) = Named(old.Data);
        if (was is null || (stillThere && !DiffersInVersionOnly(old.Data, now.Data)) || !Named(now.Data).Exists)
            return null;
        return stillThere
            ? $"the old value names another version of the same file ({was}). Rollback leaves the new one"
            : $"the old value names {was}, which is gone. Rollback leaves the new one";

        (string? Path, bool Exists) Named(string data)
        {
            if (service)
                return ResolveServiceFile(data, env.WindowsDirectory, env.FileExists, bareInSystem32: name.Equals("ServiceDll", StringComparison.OrdinalIgnoreCase));
            var paths = ExtractPathCandidates(data).ToList();
            return paths.Count == 0 ? (null, false) : (paths[0], Directory.Exists(paths[0]) || paths.Any(env.FileExists));
        }
    }

    private static bool IsStart(string? valueName) => "Start".Equals(valueName, StringComparison.OrdinalIgnoreCase);

    // Removed driver/service keys go before filter lists that name them, so a filter never points at a missing service.
    internal static int Order(RegChange change) => change.Kind switch
    {
        RegChangeKind.RemovedKey when ServiceKeyAny().IsMatch(change.KeyPath) => 0,
        RegChangeKind.RemovedKey => 1,
        RegChangeKind.AddedKey => 4,
        _ when IsFilterListValue(change.KeyPath, change.ValueName) => 3,
        _ => 2,
    };

    private static string Output(ProcessResult? result) =>
        result is null ? "it couldn't be started" : (result.Output + " " + result.Error).Trim() is { Length: > 0 } text ? text : $"exit code {result.ExitCode}";

    internal static string System32(string program) => Path.Combine(Environment.SystemDirectory, program);

    // ---- reading -------------------------------------------------------------------------------------------

    /// <summary>Reads the roots (normalized, nested ones dropped) and everything under them, noise left out.</summary>
    internal static RegistrySnapshot Read(IEnumerable<string> roots)
    {
        var normalized = roots.Select(RegistryPaths.Normalize).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        normalized = normalized.Where(r => !normalized.Any(other => !other.Equals(r, StringComparison.OrdinalIgnoreCase) && Under(r, other))).ToList();

        var snapshot = new RegistrySnapshot { Roots = normalized };
        var parts = new (Dictionary<string, Dictionary<string, RegValue>> Keys, List<string> Unreadable, List<RegValueRef> UnreadableValues)[normalized.Count];
        Parallel.For(0, normalized.Count, i =>
        {
            var keys = new Dictionary<string, Dictionary<string, RegValue>>(StringComparer.OrdinalIgnoreCase);
            var unreadable = new List<string>();
            var unreadableValues = new List<RegValueRef>();
            try
            {
                using var key = Open(normalized[i], create: false);
                if (key is not null)
                    Walk(key, normalized[i], keys, unreadable, unreadableValues, 0);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                unreadable.Add(normalized[i]);
            }

            parts[i] = (keys, unreadable, unreadableValues);
        });

        foreach (var (keys, unreadable, unreadableValues) in parts)
        {
            foreach (var (path, values) in keys)
                snapshot.Keys[path] = values;
            snapshot.Unreadable.AddRange(unreadable);
            snapshot.UnreadableValues.AddRange(unreadableValues);
        }

        DropUserServiceInstances(snapshot);
        return snapshot;
    }

    private static void Walk(RegistryKey key, string path, Dictionary<string, Dictionary<string, RegValue>> keys, List<string> unreadable, List<RegValueRef> unreadableValues, int depth)
    {
        if (depth > 64 || IsNoise(path))
            return;

        var values = new Dictionary<string, RegValue>(StringComparer.OrdinalIgnoreCase);
        string[] names;
        try
        {
            names = key.GetValueNames();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            unreadable.Add(path);
            return;
        }

        foreach (var name in names)
        {
            if (IsNoiseValue(path, name))
                continue;
            try
            {
                if (Encode(key, name) is { } value)
                    values[name] = value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidCastException or FormatException or ArgumentException)
            {
                unreadableValues.Add(new RegValueRef(path, name));
            }
        }

        keys[path] = values;
        string[] subKeyNames;
        try
        {
            subKeyNames = key.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            unreadable.Add(path);
            return;
        }

        foreach (var name in subKeyNames)
        {
            var child = $@"{path}\{name}";
            if (IsNoise(child))
                continue;
            try
            {
                using var sub = key.OpenSubKey(name);
                if (sub is not null)
                    Walk(sub, child, keys, unreadable, unreadableValues, depth + 1);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                unreadable.Add(child);
            }
        }
    }

    private const string Raw = "Raw:";

    internal static RegValue? Encode(RegistryKey key, string name)
    {
        var kind = key.GetValueKind(name);
        var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString when raw is string text => new RegValue(kind.ToString(), text),
            RegistryValueKind.DWord when raw is int number => new RegValue("DWord", number.ToString(CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord when raw is long number => new RegValue("QWord", number.ToString(CultureInfo.InvariantCulture)),
            RegistryValueKind.MultiString when raw is string[] lines => new RegValue("MultiString", string.Join('\0', lines)),
            RegistryValueKind.Binary when raw is byte[] bytes => new RegValue("Binary", Convert.ToBase64String(bytes)),
            RegistryValueKind.None when raw is byte[] bytes => new RegValue("None", Convert.ToBase64String(bytes)),
            _ when RegistryWriter.QueryRaw(key, name) is (var type, var bytes) => new RegValue(Raw + type.ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(bytes)),
            _ => null,
        };
    }

    internal static void SetValue(RegistryKey key, string name, RegValue value)
    {
        if (value.Kind.StartsWith(Raw, StringComparison.Ordinal))
        {
            RegistryWriter.SetRawValue(key, name, uint.Parse(value.Kind[Raw.Length..], CultureInfo.InvariantCulture), Convert.FromBase64String(value.Data));
            return;
        }

        switch (value.Kind)
        {
            case "String":
                key.SetValue(name, value.Data, RegistryValueKind.String);
                break;
            case "ExpandString":
                key.SetValue(name, value.Data, RegistryValueKind.ExpandString);
                break;
            case "DWord":
                key.SetValue(name, int.Parse(value.Data, CultureInfo.InvariantCulture), RegistryValueKind.DWord);
                break;
            case "QWord":
                key.SetValue(name, long.Parse(value.Data, CultureInfo.InvariantCulture), RegistryValueKind.QWord);
                break;
            case "MultiString":
                key.SetValue(name, value.Data.Length == 0 ? [] : value.Data.Split('\0'), RegistryValueKind.MultiString);
                break;
            case "Binary":
                key.SetValue(name, Convert.FromBase64String(value.Data), RegistryValueKind.Binary);
                break;
            case "None":
                // .NET's number for this kind is -1, which Windows doesn't know.
                RegistryWriter.SetRawValue(key, name, 0, Convert.FromBase64String(value.Data));
                break;
            default:
                throw new ArgumentException($"Unsupported registry kind '{value.Kind}'.");
        }
    }

    internal static RegistryKey? Open(string path, bool create)
    {
        var (hive, subkey) = Split(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        return create ? root.CreateSubKey(subkey, writable: true) : root.OpenSubKey(subkey, writable: false);
    }

    private static RegistryKey? OpenWritable(string path)
    {
        var (hive, subkey) = Split(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        return root.OpenSubKey(subkey, writable: true);
    }

    internal static (RegistryHive Hive, string Subkey) Split(string path)
    {
        var normalized = RegistryPaths.Normalize(path) ?? throw new ArgumentException($"Not an HKCU or HKLM path: {path}");
        var hive = normalized.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase) ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        return (hive, normalized.Length > 5 ? normalized[5..] : "");
    }

    internal static bool Under(string key, string root) =>
        key.Equals(root, StringComparison.OrdinalIgnoreCase) || key.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    private static string Parent(string key) => key[..Math.Max(key.LastIndexOf('\\'), 0)];

    [GeneratedRegex(@"^HKLM\\SYSTEM\\(?<set>CurrentControlSet|ControlSet\d{3})\\Services\\(?<name>[^\\]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceRoot();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\(?<set>CurrentControlSet|ControlSet\d{3})\\Services\\(?<name>[^\\]+)\\Parameters$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceParametersKey();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\(?<set>CurrentControlSet|ControlSet\d{3})\\Services\\(?<name>[^\\]+)(\\Parameters)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceKeyAny();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\(?<set>CurrentControlSet|ControlSet\d{3})\\(Control\\Class\\\{[0-9A-F-]+\}(\\[0-9]{4})?|Enum\\.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilterListKey();

    [GeneratedRegex(@"^HK(LM|CU)\\SOFTWARE\\(WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\RunOnce(\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunOnceKey();

    [GeneratedRegex(@"^HKCU\\Software\\(WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\Uninstall\\[^\\]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PerUserUninstallKey();

    [GeneratedRegex(@"^HKCU\\Software\\(WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\App Paths\\[^\\]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PerUserAppPathsKey();

    [GeneratedRegex(@"^HKCU\\Software\\Classes\\.[^\\]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionKey();

    [GeneratedRegex(@"^HKCU\\Software\\Classes\\.[^\\]+\\OpenWithProgids$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionOpenWithKey();

    [GeneratedRegex(@"""([A-Za-z]:\\[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedDrivePath();

    [GeneratedRegex(@",\s*-?\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex IconIndexSuffix();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\\{[^\\]+\}\\[0-9]{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceInstance();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    /// <summary>Tells running programs the environment changed, as System Properties does, so new windows see it.</summary>
    private static void BroadcastEnvironment() =>
        SendMessageTimeout(new IntPtr(0xffff), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 5000, out _);
}
