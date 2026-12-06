using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JumpBag.Core;
using JumpBag.Core.Safety;
using Microsoft.Win32;

namespace JumpBag.Engine.Checkpoints;

/// <summary>A registry value as saved: its kind and its data as text (numbers in decimal, multi-strings joined by NUL, bytes in base64).</summary>
internal sealed record RegValue([property: JsonPropertyName("k")] string Kind, [property: JsonPropertyName("d")] string Data);

internal sealed class RegistrySnapshot
{
    public List<string> Roots { get; set; } = [];
    public Dictionary<string, Dictionary<string, RegValue>> Keys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keys that couldn't be opened: their subtrees are left out of diff and rollback both times.</summary>
    public List<string> Unreadable { get; set; } = [];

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
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
        @"HKLM\SOFTWARE\Microsoft\Windows\Dwm",
        @"HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting",
        @"HKLM\SOFTWARE\Microsoft\Windows Search",
        @"HKLM\SOFTWARE\Microsoft\Windows Defender",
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
        @"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\\(Cache|5\.0\\Cache|Wpad|Connections)",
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
        // Seen changing by themselves in a clean Windows 11 VM: feature usage reporting (the Overrides next to it
        // are real feature toggles and stay), an isolation session's data, and Secure Boot servicing's record of
        // the device.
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
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FeatureManagement\\UsageSubscriptions",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Services\\IsolationSession\\Data2",
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\Servicing\\DeviceAttributes",
        // A flag Windows sets for the boot in which it applied the SBAT update; seen added with nothing running in
        // the clean Windows 11 VM. (SBAT itself is value noise: everything but OptOut, below.)
        @"HKLM\\SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\SBInstalledInCurrentBootCycle",
        @"HKLM\\SOFTWARE\\Microsoft\\Windows Search\\(CatalogNames|Gather|Gathering Manager|CrawlScopeManager|Databases|UsnNotifier|Applications|ProjectModel|FileChangeClientConfigs|Preferences\\Collector|SetupCompletedSuccessfully|VolumeInfoCache|Tri)",
    ];

    private static readonly Regex Noise = new(string.Join('|', NoisePatterns.Select(p => $"^(?:{p})(\\\\|$)")),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Values that change by themselves inside keys that are otherwise kept.</summary>
    private static readonly Regex NoiseValue = new(
        @"^(LastUsedTimeStart|LastUsedTimeStop|LastWriteTime|LastAccessTime|ShutdownTime|Epoch|LastBootSucceeded|LastAliveStamp|LastAliveUptime|DirtyShutdownCount|LastShutdownTime|DhcpIPAddress|DhcpSubnetMask|DhcpServer|Lease|LeaseObtainedTime|LeaseTerminatesTime|T1|T2|DhcpDefaultGateway|DhcpNameServer|DhcpDomain|DhcpInterfaceOptions|DhcpGatewayHardware|DhcpGatewayHardwareCount|LastBoot|CurrentMoveCount|IdleTime|LastScan.*|LastCheck.*|Last.*Time(Stamp)?|.*Timestamp|.*TimeStamp|MRUList(Ex)?|NextRunTime|StartTime|StopTime|PreviousShutdownTime|ScanTime|LastLogOffEndTimePerfCounter|LastTaskOperationHandle|TaskbarStateLastRun|ParseAutoexec|cmproxyd-.*|BootId|WaitForIdleState|Settings)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Values that change by themselves in one key whose other values are settings: (key, value names). Windows
    /// writes them on its own, and some (TrustedInstaller's Events) can't be written back even elevated. Seen with no
    /// tool running, except TrustedInstaller's Events and System Restore's, seen in the WinUtil run.
    /// </summary>
    private static readonly (string Key, string Values)[] KeyNoiseValues =
    [
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Winlogon\\Notifications\\Components\\TrustedInstaller", "Events"),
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
        // A logger Windows Performance Recorder starts gets a new session GUID each time; its other values stay.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\WMI\\Autologger\\WPR_initiated_[^\\]+", "GUID"),
        // ReadyBoot's boot plan, retrained by Windows after boots.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\rdyboost\\Parameters", "BootPlan|ReadyBootPlanAge|EffectivePends"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Services\\rdyboost\\Diagnostics", "ReadyBootTrainingCountSinceLastServicing"),
        // A Store app's entry in a file type's Open With list, added as Windows registers the app; the type's
        // default program and other entries stay.
        (@"HKCU\\Software\\Classes\\\.[^\\]+\\OpenWithProgids", "AppX[0-9a-z]{32}"),
        // When Defender last failed to reach its cloud service; left after rollback in every clean-VM run.
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Spynet", "LastMAPSFailureTimeString"),
        // Search's revision stamps for the installed-app list.
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Search", "InstalledPackagedAppsRevision|InstalledWin32AppsRevision"),
        // When a feature toggle was last seen in use; the toggle itself stays.
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\FeatureManagement\\Overrides\\[^\\]+\\[^\\]+", "ImpressionTime"),
        (@"HKLM\\SYSTEM\\CurrentControlSet\\Control\\Srp\\Gp", "LastSmartlockerEnabled|RuleCount"),
        (@"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\GameDVR", "KGLToGCSUpdatedRevision"),
        // SystemRestorePointCreationFrequency is a setting and stays.
        (@"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\SystemRestore", "LastIndex|RPSessionInterval|FirstRun"),
    ];

    private static readonly (Regex Key, Regex Values)[] KeyNoise = KeyNoiseValues
        .Select(n => (
            new Regex($"^(?:{n.Key})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
            new Regex($"^(?:{n.Values})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)))
        .ToArray();

    internal static bool IsNoise(string key) => Noise.IsMatch(key);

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
        return Compare(old, now, info);
    }

    /// <summary>
    /// A checkpoint from an older JumpBag may hold keys this one treats as noise: they're dropped before comparing,
    /// or they'd show as removed.
    /// </summary>
    internal static void DropNoise(RegistrySnapshot snapshot)
    {
        foreach (var key in snapshot.Keys.Keys.Where(k => AncestorsAndSelf(k).Any(IsNoise)).ToList())
            snapshot.Keys.Remove(key);
        foreach (var (key, values) in snapshot.Keys)
        {
            foreach (var name in values.Keys.Where(n => IsNoiseValue(key, n)).ToList())
                values.Remove(name);
        }
    }

    private static IEnumerable<string> AncestorsAndSelf(string key)
    {
        for (var current = key; current.Contains('\\', StringComparison.Ordinal); current = Parent(current))
            yield return current;
    }

    internal static List<Change> Compare(RegistrySnapshot old, RegistrySnapshot now, CheckpointInfo info)
    {
        var unreadable = old.Unreadable.Concat(now.Unreadable).ToList();
        bool Hidden(string key) => unreadable.Any(u => Under(key, u));

        var changes = new List<Change>();
        var removed = old.Keys.Keys.Where(k => !now.Keys.ContainsKey(k) && !Hidden(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = now.Keys.Keys.Where(k => !old.Keys.ContainsKey(k) && !Hidden(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Keys with no values anywhere under them are left out: Windows creates and drops empty ones by itself
        // (policy and IPsec stores, for one), and an empty key rarely changes how anything behaves.
        foreach (var key in removed.Where(k => !removed.Contains(Parent(k))).Order(StringComparer.OrdinalIgnoreCase))
        {
            var values = old.Keys.Where(k => Under(k.Key, key)).Sum(k => k.Value.Count);
            if (values > 0 && !IsAppRegistration(key, old))
                changes.Add(Make(new RegChange(RegChangeKind.RemovedKey, key, null, null, null), $"key with {values} value(s)", null));
        }

        foreach (var key in added.Where(k => !added.Contains(Parent(k))).Order(StringComparer.OrdinalIgnoreCase))
        {
            var values = now.Keys.Where(k => Under(k.Key, key)).Sum(k => k.Value.Count);
            if (values == 0 || IsAppRegistration(key, now))
                continue;
            var leftAlone = InstalledSince(key);
            changes.Add(Make(new RegChange(RegChangeKind.AddedKey, key, null, null, null), null, $"key with {values} value(s)", leftAlone));
        }

        foreach (var (key, oldValues) in old.Keys.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!now.Keys.TryGetValue(key, out var newValues))
                continue;
            foreach (var (name, value) in oldValues.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!newValues.TryGetValue(name, out var current))
                {
                    // Windows' rules for a Store app come and go with the app; one changed since still shows.
                    if (!IsStoreAppRuleValue(key, name) && !SecureBootRequestsOnlyCleared(key, name, value, null))
                        changes.Add(Make(new RegChange(RegChangeKind.RemovedValue, key, name, value, null), Show(value), null));
                }
                else if (current != value && !SameText(key, value, current) && !SecureBootRequestsOnlyCleared(key, name, value, current))
                {
                    changes.Add(Make(new RegChange(RegChangeKind.ChangedValue, key, name, value, current), Show(value, current), Show(current, value)));
                }
            }

            foreach (var (name, value) in newValues.Where(v => !oldValues.ContainsKey(v.Key) && !IsStoreAppRuleValue(key, v.Key)).OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
                changes.Add(Make(new RegChange(RegChangeKind.AddedValue, key, name, null, value), null, Show(value)));
        }

        return changes;
    }

    /// <summary>A service, driver or device key that appeared: something was installed. Rollback leaves it, as it leaves the program.</summary>
    private static string? InstalledSince(string key)
    {
        if (ServiceRoot().IsMatch(key))
            return "a service or driver installed since; rollback doesn't remove it (uninstall what added it)";
        if (DeviceInstance().IsMatch(key))
            return "a device installed since; rollback doesn't remove it";
        return null;
    }

    /// <summary>
    /// SecureBoot\AvailableUpdates is a request register, not a setting: someone sets a bit to ask for a Secure Boot
    /// update (DB, DBX, SBAT, the boot manager), and Windows clears that bit once the firmware has it. A bit cleared
    /// since is servicing that finished; writing it back would ask the firmware for the update again, which can
    /// trigger BitLocker recovery or break a dual-boot loader, and gains nothing, since the firmware change can't be
    /// undone. So only bits set since are a change, and rollback only clears those (SecureBootRequestToWrite).
    /// </summary>
    private const string SecureBoot = @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot";
    private const string SecureBootRequests = "AvailableUpdates";

    private static bool IsSecureBootRequests(string key, string? name) =>
        key.Equals(SecureBoot, StringComparison.OrdinalIgnoreCase) && SecureBootRequests.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static uint? Bits(RegValue? value) =>
        value is { Kind: "DWord" } && long.TryParse(value.Data, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? unchecked((uint)number) : null;

    /// <summary>True when AvailableUpdates only lost bits since (or went away): Windows finished what was asked.</summary>
    private static bool SecureBootRequestsOnlyCleared(string key, string name, RegValue then, RegValue? now) =>
        IsSecureBootRequests(key, name) && Bits(then) is { } before && (now is null || (Bits(now) is { } after && (after & ~before) == 0));

    /// <summary>What rollback writes: the requests made since are cancelled, and none Windows has completed is made again.</summary>
    internal static uint SecureBootRequestToWrite(uint then, uint? now) => then & (now ?? 0);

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

    private static Change Make(RegChange change, string? before, string? after, string? cantPutBack = null)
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
            NeedsAdmin = change.KeyPath.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase),
            Hazard = PutBackHazard(change),
            Key = change,
        };
    }

    /// <summary>Putting it back is a hazard when writing the saved value (or deleting what was added) is one.</summary>
    private static Hazard? PutBackHazard(RegChange change) => change.Kind switch
    {
        RegChangeKind.ChangedValue or RegChangeKind.RemovedValue => Hazards.Registry(change.KeyPath, change.ValueName, change.Old?.Kind is "DWord" ? change.Old.Data : null),
        RegChangeKind.AddedValue => Hazards.Registry(change.KeyPath, change.ValueName),
        _ => Hazards.Registry(change.KeyPath, null),
    };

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

    private static string? StartName(RegValue? value) => value is null ? null : value.Data switch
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
        // Unless Windows made rules for Store apps since (registering them for a new account, a Store update): the
        // import would drop those and cut the apps off. The saved values are written instead, below, and apply after
        // a restart.
        var rules = Firewall + @"\FirewallRules";
        var appRulesSince = firewall.Count > 0 && StoreAppRulesAddedSince(old.Keys.GetValueOrDefault(rules)?.Keys.ToList() ?? [], LiveValueNames(rules));
        if (appRulesSince)
        {
            var written = 0;
            foreach (var change in firewall)
            {
                var reg = (RegChange)change.Key!;
                try
                {
                    log.Record(change, true, $"{Write(reg, old)}; applies after a restart (importing the saved policy would drop the rules Windows made for Store apps since)");
                    written++;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
                {
                    log.Record(change, false, ex.Message);
                }
            }

            // The verifying diff reads the registry, so it finds nothing left: the person must hear it from here.
            if (written > 0)
                log.Notes.Add("firewall: the firewall rules were written back, but Windows applies them after a restart; until then the rules changed since stay in force. (The saved policy wasn't imported: that would drop the rules Windows made for Store apps since.)");
            todo = todo.Except(firewall).ToList();
        }
        else if (firewall.Count > 0 && File.Exists(policy))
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
            var start = saved?.GetValueOrDefault("Start")?.Data;
            var delayed = saved?.GetValueOrDefault("DelayedAutoStart")?.Data == "1";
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
        foreach (var change in todo.Where(c => ((RegChange)c.Key!) is { ValueName: "HibernateEnabled", Old: { } } reg && reg.KeyPath.Equals(@"HKLM\SYSTEM\CurrentControlSet\Control\Power", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var on = ((RegChange)change.Key!).Old!.Data != "0";
            var result = ProcessRunner.Run(System32("powercfg.exe"), ["/hibernate", on ? "on" : "off"], TimeSpan.FromSeconds(60));
            if (result is { Succeeded: true })
            {
                log.Record(change, true, $"powercfg /hibernate {(on ? "on" : "off")}");
                todo.Remove(change);
            }
        }

        // Everything else is written to the registry: removed keys first (parents before children), then values, then
        // added keys.
        foreach (var change in todo.OrderBy(c => Order((RegChange)c.Key!)).ThenBy(c => ((RegChange)c.Key!).KeyPath.Length))
        {
            var reg = (RegChange)change.Key!;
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
                    if (IsSecureBootRequests(reg.KeyPath, reg.ValueName) && Bits(reg.Old) is { } then)
                    {
                        // Only the requests made since are cancelled: a bit Windows cleared since stays cleared. Gone
                        // since the diff (or not a number) counts as all cleared.
                        var write = SecureBootRequestToWrite(then, key.GetValue(reg.ValueName) is int live ? unchecked((uint)live) : null);
                        key.SetValue(reg.ValueName, unchecked((int)write), RegistryValueKind.DWord);
                        return write == then ? "value put back" : $"requests made since cancelled (0x{write:X}); updates Windows finished since aren't requested again";
                    }

                    SetValue(key, reg.ValueName!, reg.Old!);
                }

                return "value put back";
        }
    }

    /// <summary>
    /// The firewall's policy import rewrites some strings as String where they were ExpandString, same text: the
    /// firewall service expands them either way, so that isn't a change.
    /// </summary>
    private static bool SameText(string key, RegValue old, RegValue now) =>
        Under(key, Firewall) && old.Data == now.Data && old.Kind is "String" or "ExpandString" && now.Kind is "String" or "ExpandString";

    private static bool IsStart(string? valueName) => "Start".Equals(valueName, StringComparison.OrdinalIgnoreCase);

    private static int Order(RegChange change) => change.Kind switch
    {
        RegChangeKind.RemovedKey => 0,
        RegChangeKind.AddedKey => 2,
        _ => 1,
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
        var parts = new (Dictionary<string, Dictionary<string, RegValue>> Keys, List<string> Unreadable)[normalized.Count];
        Parallel.For(0, normalized.Count, i =>
        {
            var keys = new Dictionary<string, Dictionary<string, RegValue>>(StringComparer.OrdinalIgnoreCase);
            var unreadable = new List<string>();
            try
            {
                using var key = Open(normalized[i], create: false);
                if (key is not null)
                    Walk(key, normalized[i], keys, unreadable, 0);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                unreadable.Add(normalized[i]);
            }

            parts[i] = (keys, unreadable);
        });

        foreach (var (keys, unreadable) in parts)
        {
            foreach (var (path, values) in keys)
                snapshot.Keys[path] = values;
            snapshot.Unreadable.AddRange(unreadable);
        }

        return snapshot;
    }

    private static void Walk(RegistryKey key, string path, Dictionary<string, Dictionary<string, RegValue>> keys, List<string> unreadable, int depth)
    {
        if (depth > 64 || IsNoise(path))
            return;

        var values = new Dictionary<string, RegValue>(StringComparer.OrdinalIgnoreCase);
        string[] names;
        try
        {
            names = key.GetValueNames();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        keys[path] = values;
        foreach (var name in key.GetSubKeyNames())
        {
            var child = $@"{path}\{name}";
            if (IsNoise(child))
                continue;
            try
            {
                using var sub = key.OpenSubKey(name);
                if (sub is not null)
                    Walk(sub, child, keys, unreadable, depth + 1);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                unreadable.Add(child);
            }
        }
    }

    internal static RegValue? Encode(RegistryKey key, string name)
    {
        var kind = key.GetValueKind(name);
        var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return kind switch
        {
            RegistryValueKind.String or RegistryValueKind.ExpandString => new RegValue(kind.ToString(), raw as string ?? ""),
            RegistryValueKind.DWord => new RegValue("DWord", Convert.ToInt32(raw, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => new RegValue("QWord", Convert.ToInt64(raw, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)),
            RegistryValueKind.MultiString => new RegValue("MultiString", string.Join('\0', raw as string[] ?? [])),
            RegistryValueKind.Binary => new RegValue("Binary", Convert.ToBase64String(raw as byte[] ?? [])),
            _ => new RegValue("None", Convert.ToBase64String(raw as byte[] ?? [])),
        };
    }

    internal static void SetValue(RegistryKey key, string name, RegValue value)
    {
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
            default:
                key.SetValue(name, Convert.FromBase64String(value.Data), RegistryValueKind.None);
                break;
        }
    }

    private static string[] LiveValueNames(string path)
    {
        try
        {
            using var key = Open(path, create: false);
            return key?.GetValueNames() ?? [];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return [];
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

    [GeneratedRegex(@"^HKLM\\SYSTEM\\CurrentControlSet\\Services\\(?<name>[^\\]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceRoot();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\\{[^\\]+\}\\[0-9]{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceInstance();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    /// <summary>Tells running programs the environment changed, as System Properties does, so new windows see it.</summary>
    private static void BroadcastEnvironment() =>
        SendMessageTimeout(new IntPtr(0xffff), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 5000, out _);
}
