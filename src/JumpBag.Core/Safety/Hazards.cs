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
/// Which changes are hazards: registry locations, services and script operations. Each match returns a warning that
/// asks for approval.
/// </summary>
public static partial class Hazards
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ControlSet = @"^HKLM\\SYSTEM\\(CurrentControlSet|ControlSet\d{3})";

    /// <summary>What can go wrong, and the way back, for each kind of hazard.</summary>
    private static readonly Dictionary<string, (string Risk, string WayBack)> Kinds = new(StringComparer.Ordinal)
    {
        ["boot"] = ("Windows may not start, and BitLocker may ask for its recovery key.",
            "undo puts it back. If Windows doesn't start, use Startup Repair or Safe Mode from Windows RE, and keep the BitLocker recovery key at hand (aka.ms/myrecoverykey)."),
        ["boot-trial"] = ("Windows may not start with the change. It's tried once first: the old boot entry stays the default, and BitLocker is suspended for that one restart.",
            "if Windows doesn't start, restart: the old entry starts, unchanged, and the change is dropped. Before the restart, undo cancels the trial; after it was kept, undo puts the old setting back."),
        ["security"] = ("This PC loses a protection against malware or attacks until it's turned back on.",
            "undo turns it back on."),
        ["sign-in"] = ("Signing in, or starting programs, can fail.",
            "undo puts it back. If you can't sign in, Safe Mode can, or Windows RE's command prompt with reg load to edit the hive offline."),
        ["core-service"] = ("Windows may lose what this service provides at the next start.",
            "undo restores the start type while Windows still starts and signs in. If it doesn't, boot Windows RE, load the SYSTEM hive (reg load HKLM\\Offline C:\\Windows\\System32\\config\\SYSTEM) and set the service's Start back under Offline\\ControlSet001\\Services (2 automatic, 3 manual)."),
        ["driver"] = ("The device stops working, and if it's a storage, boot or system driver, Windows can stop starting.",
            "undo puts it back while Windows starts; take drivers.backup first so a removed driver can be reinstalled (pnputil /add-driver). If Windows doesn't start, boot Windows RE and load the SYSTEM hive (reg load) to put the driver's Start back, or run Startup Repair."),
        ["disk"] = ("Everything on that disk or volume is gone, and undo can't bring it back.",
            "none once it runs: check the disk number or drive letter twice, and have a backup."),
        ["system-files"] = ("Windows itself can break.",
            "sfc /scannow and DISM /RestoreHealth (the repair.sfc and repair.dism-restorehealth actions) put back Windows' own files."),
        ["protected-key"] = ("Windows protects this key: with Administrators as its owner, Windows Update or a repair may fail to update it, and software running as administrator can change it.",
            "undo puts the key's saved owner and permissions back exactly, TrustedInstaller included. Undo once the change it was taken for is made."),
        ["recovery"] = ("The restore points or backups are gone, so they can't put back this change or a later one.",
            "none once it runs. Make a new restore point or backup afterwards."),
        ["test-marker"] = ("It marks this PC as disposable: jumpbag pack roundtrip and scenario run will then make and undo real changes here.",
            "undo removes the marker."),
        ["personal-data"] = ("These may be documents, photos, saves, projects or anything else that's yours.", DeleteWayBack),
        ["app-data"] = ("The app may lose its settings, sign-ins or data, or stop working. To remove an app, uninstall it instead.", DeleteWayBack),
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
        new("security", "Windows Update's automatic updates (security fixes stop arriving by themselves)",
            new Regex(@"^HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate\\AU$", Options), Names("NoAutoUpdate")),
        new("security", "Software restriction and AppLocker policies", new Regex(@"^HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\(Safer|SrpV2)(\\|$)", Options)),
        new("sign-in", "How programs, scripts and Settings open for this user (also a way around UAC)", new Regex(@"^HKCU\\Software\\Classes\\(exefile|comfile|batfile|cmdfile|scrfile|piffile|ms-settings|Folder)\\shell(\\|$)", Options)),
        new("test-marker", "JumpBag's disposable-machine marker", new Regex(@"^HKLM\\SOFTWARE\\(WOW6432Node\\)?JumpBag(\\|$)", Options)),
        new("sign-in", "The Windows folder variables (windir, SystemRoot, ComSpec, PATHEXT)", new Regex(@"^HK(CU|LM)\\(Environment|SYSTEM\\(CurrentControlSet|ControlSet\d{3})\\Control\\Session Manager\\Environment)$", Options),
            Names("windir", "SystemRoot", "ComSpec", "PATHEXT")),
    ];

    /// <summary>
    /// One protected key under each parent that a command could delete or replace whole, the worst first: a broad
    /// parent, such as HKLM\SOFTWARE, names that one.
    /// </summary>
    private static readonly (string Kind, string What, string Path)[] ProtectedBelow =
    [
        ("boot", "what Windows needs to start", @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot"),
        ("sign-in", "what Windows needs to sign you in", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"),
        ("sign-in", "your sign-in settings", @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Winlogon"),
        ("sign-in", "how programs open for you", @"HKCU\Software\Classes\exefile\shell"),
        ("security", "Windows Firewall's settings", @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy"),
        ("security", "User Account Control's settings", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System"),
        ("security", "policies on which programs may run", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\SrpV2"),
        ("driver", "every device's driver settings", @"HKLM\SYSTEM\CurrentControlSet\Control\Class\"),
        ("driver", "every device Windows knows", @"HKLM\SYSTEM\CurrentControlSet\Enum\"),
    ];

    /// <summary>
    /// The hazard of deleting or replacing a whole key that has a protected key somewhere below it, or null. For the
    /// protected key itself, <see cref="Registry"/> gives the more specific warning.
    /// </summary>
    public static Hazard? CoversProtectedKey(string path)
    {
        if (RegistryPaths.Normalize(path) is not { } normalized)
            return null;

        var key = Regex.Replace(normalized, @"^HKLM\\SYSTEM\\ControlSet\d{3}(?=\\|$)", @"HKLM\SYSTEM\CurrentControlSet", Options);
        key = Regex.Replace(key, @"^(HK(?:LM|CU)\\SOFTWARE)\\WOW6432Node(?=\\|$)", "$1", Options) + "\\";
        foreach (var (kind, what, below) in ProtectedBelow)
        {
            if (below.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                return Make(kind, $"This key holds {what}: {normalized}");
        }

        // A file type's own key (HKCU\Software\Classes\exefile): its shell key is the protected part.
        return Registry(key + "shell", null);
    }

    /// <summary>
    /// The hazard of writing this registry key or value (all of a key's values when name is null), or null. With the
    /// value it will be set to, a core service's Start turned back on (to automatic or manual) isn't one.
    /// </summary>
    public static Hazard? Registry(string path, string? name, string? value = null)
    {
        if (RegistryPaths.Normalize(path) is not { } normalized)
            return null;

        // Turning a core service back on, or leaving it as it is, isn't a hazard, even for one on the security list below.
        if (ServiceKey().Match(normalized) is { Success: true } own && IsCoreService(own.Groups["name"].Value) && StartTurnedOn(normalized, name, value))
            return null;

        var where = $"{normalized}{(name is null ? "" : $"\\{name}")}";
        foreach (var rule in RegistryRules)
        {
            if (rule.Path.IsMatch(normalized) && (rule.Names is null || name is null || rule.Names.Contains(name)))
                return Make(rule.Kind, $"{rule.What}: {where}");
        }

        // A service's or driver's own key: setting Start to 4 here does what services.start-type.set does, and more.
        if (ServiceKey().Match(normalized) is { Success: true } service && (name is null || ServiceValues.Contains(name)))
        {
            var serviceName = service.Groups["name"].Value;
            if (CoreServices.TryGetValue(serviceName, out var provides))
                return new Hazard("core-service", $"Service {serviceName}'s settings ({provides}): {where}", $"Windows may lose {provides} at the next start.", Kinds["core-service"].WayBack);
            if (BootOrSystemDriver(serviceName))
                return Make("driver", $"The start settings of {serviceName}, a driver Windows loads while it starts: {where}");
            if (IsFilterDriver(serviceName))
                return Make("driver", $"Filter driver {serviceName}, which Windows loads for a device class or device: {where}");
        }

        if (ClassKey().IsMatch(normalized) && (name is null || IsFilterName(name)))
            return Make("driver", $"Filter drivers for a whole device class (a wrong entry for disks or volumes stops Windows starting): {where}");

        if (DeviceKey().IsMatch(normalized) && (IsFilterName(name) || (name is null && LiveKeyHasFilters(normalized))))
            return Make("driver", $"Filter drivers for a device (a wrong entry can stop the device or Windows starting): {where}");

        return null;
    }

    private static bool IsFilterName(string? name) =>
        name is not null && (name.Equals("UpperFilters", StringComparison.OrdinalIgnoreCase) || name.Equals("LowerFilters", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Start set to automatic (2) or manual (3), and no lower than it is now: the service is turned back on or left
    /// as it is. As services.start-type.set, an unknown current value counts as turning it down.
    /// </summary>
    private static bool StartTurnedOn(string normalizedKey, string? name, string? value)
    {
        if (!"Start".Equals(name, StringComparison.OrdinalIgnoreCase) || DWord(value) is not { } wanted || wanted is not (2 or 3))
            return false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(normalizedKey["HKLM\\".Length..]);
            return key?.GetValue("Start") is int current && wanted <= current;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static int? DWord(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(text[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var hex) ? hex : null;
        return int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    /// <summary>The values of a service's key that decide whether and how it starts.</summary>
    private static readonly HashSet<string> ServiceValues = Names("Start", "ImagePath", "Type", "Group", "DependOnService", "ServiceDll");

    [GeneratedRegex(@"^HKLM\\SYSTEM\\(CurrentControlSet|ControlSet\d{3})\\Services\\(?<name>[^\\]+)(\\Parameters)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceKey();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\(CurrentControlSet|ControlSet\d{3})\\Control\\Class\\\{[0-9A-F-]+\}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClassKey();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\(CurrentControlSet|ControlSet\d{3})\\Enum\\.+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceKey();

    /// <summary>A driver Windows loads while it starts (Start 0, boot, or 1, system), read from this PC's registry.</summary>
    public static bool BootOrSystemDriver(string serviceName)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName.Trim()}");
            return key?.GetValue("Start") is int start && start is 0 or 1;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            return false;
        }
    }

    private sealed record FilterDrivers(long ReadAt, HashSet<string> Names);

    private static FilterDrivers? filterDrivers;

    /// <summary>A driver that a device class or a device loads beside its own (UpperFilters, LowerFilters), read from this PC's registry.</summary>
    private static bool IsFilterDriver(string serviceName)
    {
        // A diff asks this for every changed service, so one walk answers for the next seconds.
        var known = filterDrivers;
        if (known is null || Environment.TickCount64 - known.ReadAt > 10_000)
        {
            known = new FilterDrivers(Environment.TickCount64, Names());
            Add(@"SYSTEM\CurrentControlSet\Control\Class", 1);
            Add(@"SYSTEM\CurrentControlSet\Enum", 3); // the bus, the device, its instance
            filterDrivers = known;
        }

        return known.Names.Contains(serviceName.Trim());

        void Add(string path, int levels)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
                if (key is null)
                    return;
                known.Names.UnionWith(Filters(key));
                foreach (var child in levels > 0 ? key.GetSubKeyNames() : [])
                    Add($@"{path}\{child}", levels - 1);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }
        }
    }

    private static IEnumerable<string> Filters(Microsoft.Win32.RegistryKey key) =>
        new[] { key.GetValue("UpperFilters"), key.GetValue("LowerFilters") }
            .SelectMany(v => v switch { string[] list => list, string one => [one], _ => [] })
            .Select(f => f.Trim())
            .Where(f => f.Length > 0);

    private static bool LiveKeyHasFilters(string normalizedKey)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(normalizedKey["HKLM\\".Length..]);
            return key is not null && Filters(key).Any();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>The hazard of changing a driver Windows needs, for what this PC's own registry no longer shows.</summary>
    internal static Hazard Driver(string what) => Make("driver", what);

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
    /// The hazard of setting a service's start type, or null. Core services, and drivers Windows loads while it
    /// starts, are hazards when turned down or off (or changed without a start type): turning one further on gives
    /// back what Windows needs.
    /// </summary>
    public static Hazard? Service(string name, string? startType = null, string? currentStartType = null)
    {
        var core = CoreServices.TryGetValue(name.Trim(), out var provides);
        var bootOrSystem = !core && BootOrSystemDriver(name);
        var filter = !core && !bootOrSystem && IsFilterDriver(name);
        if (!core && !bootOrSystem && !filter)
            return null;
        var wanted = Rank(startType);
        var current = Rank(currentStartType);
        if (wanted > 0 && current >= 0 && wanted >= current)
            return null;

        var now = current >= 0 ? $", now {Order[current]}" : "";
        return core
            ? new Hazard("core-service", $"Service {name.Trim()} ({provides}{now}) turned down to {startType ?? "a new setting"}",
                $"Windows may lose {provides} at the next start.", Kinds["core-service"].WayBack)
            : filter
                ? Make("driver", $"Filter driver {name.Trim()} set to {startType ?? "a new setting"}")
                : Make("driver", $"{name.Trim()}, a driver Windows loads while it starts, set to {startType ?? "a new setting"}");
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
            full = JumpBag.Core.Insight.FolderKinds.Normalize(path);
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
        // sfc and DISM put back Windows' files, not who owns them: for permissions the way back is undo.
        if (system.Any(root => Under(full, root)))
            return new Hazard("system-files", $"The owner and permissions of a system location: {full}", Kinds["system-files"].Risk, PermissionsWayBack + " sfc and DISM repair Windows' files, not their owners or permissions.");
        if (HousekeepingFolder().IsMatch(full))
            return new Hazard("system-files", $"The owner and permissions of Windows' own drive housekeeping (restore points, the Recycle Bin): {full}", Kinds["system-files"].Risk, PermissionsWayBack);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var users = System.IO.Path.GetDirectoryName(profile) ?? "";
        if (Under(full, users) && !Under(full, profile) && !Under(full, System.IO.Path.Combine(users, "Public")))
            return new Hazard("other-account", $"The owner and permissions of another account's profile: {full}", "That account may lose access to its own files.", PermissionsWayBack);

        return null;
    }

    private const string PermissionsWayBack = "undo puts every item's owner and permissions back exactly, so keep the journal entry.";

    private const string DeleteWayBack = "sent to the Recycle Bin (storage.files.recycle), undo puts it back until the bin is emptied. Deleted for good (storage.files.delete, or a command), only a backup or file recovery (get_recovery_options) can bring it back.";

    /// <summary>
    /// The hazard of deleting a file or folder, or null for a cache or something a build tool rebuilds. It's labeled
    /// as the disk drill-down labels it: your files (and anything not recognized), an app's program or data (also one
    /// no installed app matches: only you know it's unused), Windows' own, or another account's.
    /// </summary>
    public static Hazard? Delete(string path, JumpBag.Core.Insight.FolderKinds? kinds = null)
    {
        string full;
        try
        {
            full = JumpBag.Core.Insight.FolderKinds.Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var kind = (kinds ?? new JumpBag.Core.Insight.FolderKinds()).KindOf(full);
        var drive = System.IO.Path.GetDirectoryName(full) is null;
        return kind.Label switch
        {
            _ when drive => new Hazard("system-files", $"Deleting everything on a drive: {full}", Kinds["system-files"].Risk, DeleteWayBack),
            "cache" or "rebuildable" => null,
            "windows" => new Hazard("system-files", $"Deleting Windows' own files ({kind.Detail.TrimEnd('.')}): {full}", Kinds["system-files"].Risk,
                "storage.disk-cleanup.run is the supported way to free space here; sfc /scannow and DISM /RestoreHealth repair Windows' files, not everything in this folder."),
            "app" or "apps" when kind.Leftover is { } why => new Hazard("app-data", $"Deleting app data that looks left behind ({why}): {full}",
                "If the app is still used (a portable copy, a tool without an uninstaller, or installed for another account), it loses its settings and data.", DeleteWayBack),
            "app" or "apps" => Make("app-data", $"Deleting an app's program or data ({kind.Detail.TrimEnd('.')}): {full}"),
            "other-account" => new Hazard("other-account", $"Deleting another account's files: {full}", "That account loses them.", DeleteWayBack),
            "repo" => Make("personal-data", $"Deleting a git repository's history: {full}"),
            _ => Make("personal-data", $"Deleting your files ({kind.Detail.TrimEnd('.')}): {full}"),
        };
    }

    private const string RegistryWrite = @"(Set-ItemProperty|New-ItemProperty|reg(\.exe)?\s+add)\b.*";

    /// <summary>An operation in a script that is a hazard, the commands it is about, and its way back when it isn't its kind's.</summary>
    public sealed record ScriptRule(string Kind, string What, Regex Pattern, IReadOnlyList<string> Commands, string? WayBack = null);

    /// <summary>Script operations that are hazards, matched against each command rebuilt on one line.</summary>
    public static IReadOnlyList<ScriptRule> ScriptRules { get; } =
    [
        // Reading it, or the boot menu's timeout, can't stop Windows starting.
        new("boot", "Editing the boot configuration with bcdedit", new Regex(@"\bbcdedit(\.exe)?\b(?!\s+/(enum|timeout)\b)", Options), ["bcdedit"]),
        new("boot-trial", "Changing the boot entry, tried once first", new Regex(@"^Start-BootTrial\b", Options), ["Start-BootTrial"]),
        new("security", "Turning off Microsoft Defender protection",
            new Regex(@"Set-MpPreference\b.*\s-Disable\w+(?:\s+|:)['""]?(\$true|true|1)\b|" + RegistryWrite + @"\b(DisableAntiSpyware|DisableRealtimeMonitoring)\b", Options),
            ["Set-MpPreference", "Set-ItemProperty", "New-ItemProperty", "reg"]),
        new("security", "Excluding files, folders or programs from Microsoft Defender scanning",
            new Regex(@"^(Add|Set)-MpPreference\b.*\s-Exclusion(Pa|Pr|E|I)\w*\b", Options), ["Add-MpPreference", "Set-MpPreference"]),
        new("security", "Changing Tamper Protection", new Regex(RegistryWrite + "TamperProtection", Options), ["Set-ItemProperty", "New-ItemProperty", "reg"]),
        new("security", "Changing User Account Control (EnableLUA)", new Regex(RegistryWrite + @"\bEnableLUA\b", Options), ["Set-ItemProperty", "New-ItemProperty", "reg"]),
        new("security", "Turning off Windows Firewall",
            new Regex(@"advfirewall\s+set\s+\S+\s+state\s+off\b|Set-NetFirewallProfile\b.*\s-Enabled(?:\s+|:)['""]?(\$false|false|0)\b", Options),
            ["netsh", "Set-NetFirewallProfile"]),
        new("system-files", "Deleting, moving or overwriting files in System32 or SysWOW64",
            new Regex(@"\b(Remove-Item|Move-Item|Rename-Item|Set-Content|Add-Content|Clear-Content|Out-File|del|rmdir|rd|erase|move|ren)\b.*\\(System32|SysWOW64)\b", Options),
            ["Remove-Item", "Move-Item", "Rename-Item", "Set-Content", "Add-Content", "Clear-Content", "Out-File", "cmd"]),
        new("protected-key", "Taking ownership of a registry key Windows protects",
            new Regex(@"^Set-RegistryKeySecurity\b.*\s-t[a-z]*\b(?!:(?:\$false|false|0)\b)", Options), ["Set-RegistryKeySecurity"]),
        new("disk", "Wiping a disk or volume (Format-Volume, Clear-Disk, Remove-Partition)",
            new Regex(@"^(Format-Volume|Clear-Disk|Remove-Partition)\b", Options), ["Format-Volume", "Clear-Disk", "Remove-Partition"]),
        new("disk", "Running diskpart, which can wipe disks and partitions", new Regex(@"^diskpart\b", Options), ["diskpart"]),
        new("disk", "Formatting a volume with format", new Regex(@"^format(\.com)?\s+[A-Za-z]:", Options), ["format"]),
        new("driver", "Removing a driver from the driver store",
            new Regex(@"^pnputil\b.*([/-]delete-driver\b|\s[/-]d(\s|$))|^Remove-WindowsDriver\b", Options), ["pnputil", "Remove-WindowsDriver"]),
        new("recovery", "Deleting restore points, shadow copies or backups",
            new Regex(@"^(vssadmin|wbadmin)\s+delete\b|^Disable-ComputerRestore\b", Options), ["vssadmin", "wbadmin", "Disable-ComputerRestore"]),
        new("personal-data", "Deleting a WSL distro and every file in it", new Regex(@"^wsl\b.*\s--unregister\b", Options), ["wsl"],
            "none once it runs, so export the distro first: wsl --export <distro> <file>.tar."),
        new("security", "Turning off BitLocker, which decrypts the drive",
            new Regex(@"^manage-bde\b.*\s[/-]off\b|^Disable-BitLocker\b", Options), ["manage-bde", "Disable-BitLocker"],
            "turn it on again (manage-bde -on <drive> -recoverypassword), which encrypts the drive with a new recovery key."),
    ];

    [GeneratedRegex(@"^[A-Za-z]:\\(System Volume Information|\$Recycle\.Bin)(\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HousekeepingFolder();

    /// <summary>The hazards of one command, rebuilt as its real name and arguments on one line.</summary>
    public static IEnumerable<Hazard> Script(string commandLine)
    {
        // The program as a bare name, whichever way it was written: C:\Windows\System32\diskpart.exe is diskpart.
        var parts = commandLine.Split(' ', 2);
        var name = System.IO.Path.GetFileName(parts[0].Trim('"', '\''));
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".com", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        commandLine = parts.Length > 1 ? $"{name} {parts[1]}" : name;
        foreach (var rule in ScriptRules)
        {
            if (rule.Commands.Contains(name, StringComparer.OrdinalIgnoreCase) && rule.Pattern.IsMatch(commandLine))
                yield return rule.WayBack is { } wayBack ? Make(rule.Kind, rule.What) with { WayBack = wayBack } : Make(rule.Kind, rule.What);
        }
    }
}

/// <summary>Registry paths as JumpBag writes them.</summary>
public static class RegistryPaths
{
    /// <summary>"HKCU:\Software\X\" or "HKEY_CURRENT_USER\Software\X" becomes "HKCU\Software\X". Other hives return null.</summary>
    public static string? Normalize(string path)
    {
        var text = path.Trim();
        if (text.StartsWith("Registry::", StringComparison.OrdinalIgnoreCase))
            text = text["Registry::".Length..];
        text = text.Replace('/', '\\').TrimEnd('\\');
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
