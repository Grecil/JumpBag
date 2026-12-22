using System.Diagnostics;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Settings;

/// <summary>One policy value: where it is, what it's set to, and what it does when that's known.</summary>
public sealed record PolicyEntry(string Scope, string Source, string Area, string Name, string Value)
{
    public string? Meaning { get; init; }
}

/// <summary>Who could be managing this PC.</summary>
public sealed record ManagementState(bool DomainJoined, bool? EntraJoined, List<string> MdmProviders, List<string> GroupPolicyObjects)
{
    /// <summary>A domain, Entra ID (Azure AD) or an MDM service such as Intune manages the PC.</summary>
    public bool ByOrganisation => DomainJoined || EntraJoined == true || MdmProviders.Count > 0;
}

public sealed record PolicyReport
{
    public ManagementState Management { get; init; } = new(false, null, [], []);

    /// <summary>Policies set on this PC, Windows' own defaults left out.</summary>
    public int PolicyCount { get; init; }

    /// <summary>How many policies each area holds, largest first.</summary>
    public Dictionary<string, int> Areas { get; init; } = [];

    /// <summary>Policies whose effect is known, explained.</summary>
    public List<PolicyEntry> Explained { get; init; } = [];

    /// <summary>The policies themselves (all, or those matching --find), up to 200.</summary>
    public List<PolicyEntry> Policies { get; init; } = [];

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Group Policy and MDM: which policies are set, what the well-known ones do, and who set them. Answers
/// "Some settings are managed by your organization" and "this setting is greyed out". Read-only.
/// </summary>
public static class PolicyCollector
{
    private const int MaxListed = 200;

    public static PolicyReport Collect(string? find = null)
    {
        var notes = new List<string>();
        var entries = new List<PolicyEntry>();
        Read(Registry.LocalMachine, @"SOFTWARE\Policies", "machine", "policy", entries, all: true);
        Read(Registry.CurrentUser, @"SOFTWARE\Policies", "user", "policy", entries, all: true);
        Read(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies", "machine", "policy", entries, all: false);
        Read(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies", "user", "policy", entries, all: false);
        ReadMdm(entries);

        var management = Management(notes);
        return Build(entries, management, find, notes);
    }

    internal static PolicyReport Build(List<PolicyEntry> raw, ManagementState management, string? find, List<string> notes)
    {
        var entries = raw.Where(e => !IsWindowsDefault(e.Area, e.Name, e.Value))
            .Select(e => e with { Meaning = Meaning(e.Area, e.Name, e.Value) })
            .ToList();
        var listed = string.IsNullOrWhiteSpace(find)
            ? entries
            : entries.Where(e => $"{e.Area}\\{e.Name} {e.Value} {e.Meaning}".Contains(find, StringComparison.OrdinalIgnoreCase)).ToList();

        var report = new PolicyReport
        {
            Management = management,
            PolicyCount = entries.Count,
            Areas = entries.GroupBy(e => TopArea(e.Area)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count()),
            Explained = entries.Where(e => e.Meaning is not null).ToList(),
            Policies = listed.Take(MaxListed).ToList(),
            Notes = notes,
        };
        if (listed.Count > MaxListed)
            notes.Add($"{listed.Count - MaxListed} more policies aren't listed; narrow them with find.");
        return report with { Problems = Problems(report, entries), Findings = Findings(report, entries) };
    }

    // ----- reading -----

    /// <summary>
    /// Every value under a policy root. Under CurrentVersion\Policies only known restrictions count:
    /// Windows keeps ordinary settings there too (UAC, for one).
    /// </summary>
    private static void Read(RegistryKey hive, string root, string scope, string source, List<PolicyEntry> entries, bool all)
    {
        using var key = hive.OpenSubKey(root);
        if (key is null)
            return;
        var prefix = all ? "" : @"CurrentVersion\Policies\";
        Walk(key, "", (area, name, value) =>
        {
            if (all || RestrictionNames.Contains(name))
                entries.Add(new PolicyEntry(scope, source, prefix + area, name, value));
        }, depth: 0);
    }

    private static void Walk(RegistryKey key, string area, Action<string, string, string> found, int depth)
    {
        if (depth > 8)
            return;
        foreach (var name in key.GetValueNames())
            found(area, name.Length == 0 ? "(default)" : name, Format(key.GetValue(name)));
        foreach (var sub in key.GetSubKeyNames())
        {
            try
            {
                using var child = key.OpenSubKey(sub);
                if (child is not null)
                    Walk(child, area.Length == 0 ? sub : $"{area}\\{sub}", found, depth + 1);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                // A key only administrators may read: skipped.
            }
        }
    }

    private static string Format(object? value)
    {
        var text = value switch
        {
            string[] many => string.Join("; ", many),
            byte[] bytes => $"({bytes.Length} bytes)",
            null => "",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
        };
        return text.Length > 200 ? text[..200] + "..." : text;
    }

    /// <summary>
    /// MDM policies: PolicyManager keeps each one an MDM service set beside a "_ProviderSet" marker.
    /// "knobs" is Windows' own bookkeeping, not policy.
    /// </summary>
    private static void ReadMdm(List<PolicyEntry> entries)
    {
        using var device = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\PolicyManager\current\device");
        if (device is null)
            return;
        foreach (var areaName in device.GetSubKeyNames().Where(a => !a.Equals("knobs", StringComparison.OrdinalIgnoreCase)))
        {
            using var area = device.OpenSubKey(areaName);
            if (area is null)
                continue;
            var names = area.GetValueNames();
            foreach (var name in names.Where(n => !n.Contains('_', StringComparison.Ordinal) && names.Contains(n + "_ProviderSet", StringComparer.OrdinalIgnoreCase)))
                entries.Add(new PolicyEntry("machine", "MDM", areaName, name, Format(area.GetValue(name))));
        }
    }

    private static ManagementState Management(List<string> notes)
    {
        var domain = Wmi.Query(Wmi.Cimv2, "SELECT PartOfDomain FROM Win32_ComputerSystem", notes, "Domain membership").FirstOrDefault()?["PartOfDomain"] is true;
        return new ManagementState(domain, EntraJoined(), MdmProviders(), GroupPolicyObjects());
    }

    /// <summary>"AzureAdJoined : YES" from dsregcmd /status; its field names aren't translated.</summary>
    private static bool? EntraJoined()
    {
        var result = ProcessRunner.RunSystem("dsregcmd.exe", ["/status"], TimeSpan.FromSeconds(10));
        if (result is null || result.TimedOut)
            return null;
        var line = result.Output.Split('\n').FirstOrDefault(l => l.Trim().StartsWith("AzureAdJoined", StringComparison.OrdinalIgnoreCase));
        return line is null ? null : line.Contains("YES", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Windows' own enrollment authorities aren't MDM services; Intune shows as "MS DM Server".</summary>
    private static readonly HashSet<string> InternalProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Local Authority", "Cloud Authority", "Deploy Authority", "WMI_Bridge_Server", "SCCM",
    };

    private static List<string> MdmProviders()
    {
        using var enrollments = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Enrollments");
        var providers = new List<string>();
        foreach (var id in enrollments?.GetSubKeyNames() ?? [])
        {
            using var enrollment = enrollments!.OpenSubKey(id);
            if (enrollment?.GetValue("ProviderID") is string provider && provider.Length > 0 && !InternalProviders.Contains(provider))
                providers.Add(provider == "MS DM Server" ? "Microsoft Intune (MS DM Server)" : provider);
        }

        return providers.Distinct().ToList();
    }

    /// <summary>Group Policy objects applied to the computer, by display name ("Local Group Policy" is gpedit).</summary>
    private static List<string> GroupPolicyObjects()
    {
        using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Group Policy\State\Machine\GPO-List");
        var names = new List<string>();
        foreach (var n in list?.GetSubKeyNames() ?? [])
        {
            using var gpo = list!.OpenSubKey(n);
            if (gpo?.GetValue("DisplayName") is string name && name.Length > 0)
                names.Add(name);
        }

        return names;
    }

    // ----- what's normal -----

    /// <summary>
    /// Values Windows writes under Policies on every PC; they don't mean anyone manages it. An empty unnamed
    /// value is only an empty key.
    /// </summary>
    internal static bool IsWindowsDefault(string area, string name, string value) =>
        area.StartsWith(@"Microsoft\SystemCertificates", StringComparison.OrdinalIgnoreCase)
        || area.StartsWith(@"Microsoft\Cryptography", StringComparison.OrdinalIgnoreCase)
        || area.Equals(@"Microsoft\Windows NT\Printers\DriverRanking", StringComparison.OrdinalIgnoreCase)
        || (area.Equals(@"Microsoft\TPM", StringComparison.OrdinalIgnoreCase) && name.Equals("OSManagedAuthLevel", StringComparison.OrdinalIgnoreCase))
        || (area.Equals(@"Microsoft\Windows\Appx", StringComparison.OrdinalIgnoreCase) && name.Equals("MdmHosts", StringComparison.OrdinalIgnoreCase))
        || (name == "(default)" && value.Length == 0)
        || (DefaultValues.TryGetValue($@"{area}\{name}", out var normal) && value.Equals(normal, StringComparison.OrdinalIgnoreCase));

    /// <summary>Policies a clean Windows 11 sets, at the value it sets: changed by a tool, they count again.</summary>
    private static readonly Dictionary<string, string> DefaultValues = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"Microsoft\Windows\CurrentVersion\Internet Settings\CallLegacyWCMPolicies"] = "0",
        [@"Microsoft\Windows\EnhancedStorageDevices\TCGSecurityActivationDisabled"] = "0",
        [@"Microsoft\Windows\Network Connections\NC_PersonalFirewallConfig"] = "0",
        [@"Microsoft\Windows\safer\codeidentifiers\authenticodeenabled"] = "0",
        [@"Microsoft\Windows\WcmSvc\Local\WCMPresent"] = "1",
        [@"Microsoft\Windows NT\Terminal Services\Client\fEnableUsbBlockDeviceBySetupClass"] = "1",
        [@"Microsoft\Windows NT\Terminal Services\Client\fEnableUsbNoAckIsochWriteToDevice"] = "80",
        [@"Microsoft\Windows NT\Terminal Services\Client\fEnableUsbSelectDeviceByInterface"] = "1",
        [@"Microsoft\Windows NT\Terminal Services\Client\UsbBlockDeviceBySetupClasses\1000"] = "{3376f4ce-ff8d-40a2-a80f-bb4359d1415c}",
        [@"Microsoft\Windows NT\Terminal Services\Client\UsbSelectDeviceByInterfaces\1000"] = "{6bdd1fc6-810f-11d0-bec7-08002be2092f}",
        [@"Microsoft\Windows NT\Windows File Protection\KnownDllList"] = "nlhtml.dll",
    };

    /// <summary>The restrictions counted under CurrentVersion\Policies (the rest there are ordinary settings).</summary>
    private static readonly HashSet<string> RestrictionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DisableTaskMgr", "DisableRegistryTools", "DisableCMD", "NoControlPanel", "NoRun", "NoDrives", "NoViewOnDrive",
        "NoDispCPL", "NoFolderOptions", "NoChangingWallPaper", "NoSetTaskbar", "NoTrayContextMenu", "NoClose",
        "NoLogoff", "DisableChangePassword", "DisableLockWorkstation", "HideFastUserSwitching", "NoWinKeys", "RestrictRun",
    };

    private static string TopArea(string area)
    {
        var parts = area.Split('\\');
        return parts.Length >= 3 && parts[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) && parts[1].Equals("Windows", StringComparison.OrdinalIgnoreCase)
            ? string.Join('\\', parts.Take(3))
            : string.Join('\\', parts.Take(2));
    }

    // ----- what the well-known ones do -----

    private sealed record Known(string Area, string? Name, Func<string, bool> When, Func<string, string> Text);

    private static Known K(string area, string? name, string when, string text) =>
        new(area, name, value => when == "*" || value.Equals(when, StringComparison.OrdinalIgnoreCase), _ => text);

    private static Known K(string area, string? name, Func<string, string> text) => new(area, name, _ => true, text);

    private static readonly List<Known> KnownPolicies =
    [
        // Windows Update
        K(@"Microsoft\Windows\WindowsUpdate\AU", "UseWUServer", "1", "Updates come from a WSUS server, not Microsoft: 'Check for updates' asks that server. Left behind after leaving an organisation, it stops updates (0x8024401C, 0x80244022)."),
        K(@"Microsoft\Windows\WindowsUpdate", "WUServer", v => $"The WSUS server updates come from: {v}."),
        K(@"Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", "1", "Automatic updates are turned off by policy."),
        K(@"Microsoft\Windows\WindowsUpdate", "DisableWindowsUpdateAccess", "1", "The Windows Update page is blocked by policy."),
        K(@"Microsoft\Windows\WindowsUpdate", "SetDisablePauseUXAccess", "1", "The 'Pause updates' button is hidden by policy."),
        K(@"Microsoft\Windows\WindowsUpdate", "TargetReleaseVersionInfo", v => $"Feature updates are held at version {v}: Windows won't move past it."),
        K(@"Microsoft\Windows\WindowsUpdate", "ProductVersion", v => $"Feature updates are held on {v}."),
        K(@"Microsoft\Windows\WindowsUpdate", "DeferFeatureUpdatesPeriodInDays", v => $"Feature updates are delayed {v} days."),
        K(@"Microsoft\Windows\WindowsUpdate", "DeferQualityUpdatesPeriodInDays", v => $"Monthly quality updates are delayed {v} days."),
        K(@"Microsoft\Windows\WindowsUpdate", "DoNotConnectToWindowsUpdateInternetLocations", "1", "Windows Update and the Microsoft Store can't reach Microsoft's servers (only a WSUS server)."),
        K(@"Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate", "1", "Windows Update doesn't install drivers."),
        // Defender and SmartScreen
        K(@"Microsoft\Windows Defender", "DisableAntiSpyware", "1", "Microsoft Defender was told to turn off by policy (ignored by current Windows while Tamper Protection is on, but a sign of a tweak tool or malware). Remove it with registry.machine-value.delete (a hazard: the plan asks first), set it to Not configured in gpedit.msc, or let Defender's own repair remove it."),
        K(@"Microsoft\Windows Defender\Real-Time Protection", "DisableRealtimeMonitoring", "1", "Defender's real-time protection is turned off by policy. Remove it with registry.machine-value.delete (a hazard: the plan asks first; Tamper Protection may block it until turned off in Windows Security), or set it to Not configured in gpedit.msc."),
        K(@"Microsoft\Windows\System", "EnableSmartScreen", "0", "SmartScreen (warnings for unknown downloads and apps) is turned off by policy."),
        // Store, OneDrive, apps
        K(@"Microsoft\WindowsStore", "RemoveWindowsStore", "1", "The Microsoft Store is blocked by policy."),
        K(@"Microsoft\WindowsStore", "DisableStoreApps", "1", "Store apps are blocked by policy."),
        K(@"Microsoft\WindowsStore", "AutoDownload", "2", "Store apps don't update automatically (policy)."),
        K(@"Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", "1", "OneDrive can't sync files (policy)."),
        K(@"Microsoft\Windows\GameDVR", "AllowGameDVR", "0", "Game Bar recording and captures are turned off by policy."),
        new(@"Microsoft\Windows\AppPrivacy", null, v => v == "2", _ => "An app permission (camera, microphone, location...) is forced off for all apps by policy; Settings shows it greyed out."),
        K(@"Microsoft\Camera", "AllowCamera", "0", "Cameras are turned off by policy."),
        // Privacy and search
        K(@"Microsoft\Windows\DataCollection", "AllowTelemetry", v => v == "0"
            ? "Diagnostic data is at the minimum by policy: Windows Insider, some feedback and troubleshooting features stop working, and the Settings page is greyed out."
            : $"Diagnostic data is set by policy (level {v}); the Settings page is greyed out."),
        K(@"Microsoft\Windows\Windows Search", "AllowCortana", "0", "Cortana is turned off by policy."),
        K(@"Microsoft\Windows\Windows Search", "DisableWebSearch", "1", "Web results in Windows search are turned off by policy."),
        K(@"Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", "1", "Bing suggestions in Start search are turned off by policy."),
        K(@"Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", "1", "Suggested apps and ads in Start are turned off by policy."),
        K(@"Microsoft\Windows\Personalization", "NoLockScreen", "1", "The lock screen is skipped by policy."),
        K(@"Microsoft\Windows\Personalization", "NoChangingLockScreen", "1", "The lock screen picture can't be changed (policy)."),
        K(@"Microsoft\Windows\DeliveryOptimization", "DODownloadMode", v => v == "100" ? "Delivery Optimization is bypassed (updates download over plain BITS)." : $"Delivery Optimization's download mode is set by policy ({v})."),
        // Restrictions often left by malware or kiosk tools
        K(@"CurrentVersion\Policies\System", "DisableTaskMgr", "1", "Task Manager is blocked. On a home PC this is a common malware trick."),
        K(@"CurrentVersion\Policies\System", "DisableRegistryTools", "1", "Registry Editor is blocked. On a home PC this is a common malware trick."),
        K(@"CurrentVersion\Policies\System", "DisableCMD", "*", "Command Prompt is blocked by policy."),
        K(@"Microsoft\Windows\System", "DisableCMD", "*", "Command Prompt is blocked by policy."),
        K(@"CurrentVersion\Policies\Explorer", "NoControlPanel", "1", "Control Panel and Settings are blocked by policy."),
        K(@"CurrentVersion\Policies\Explorer", "NoRun", "1", "The Run dialog (Windows+R) is blocked by policy."),
        K(@"CurrentVersion\Policies\Explorer", "NoDrives", "*", "Some drives are hidden in File Explorer by policy."),
    ];

    internal static string? Meaning(string area, string name, string value)
    {
        foreach (var known in KnownPolicies)
        {
            var areaMatches = area.Equals(known.Area, StringComparison.OrdinalIgnoreCase)
                || (known.Name is null && area.StartsWith(known.Area + "\\", StringComparison.OrdinalIgnoreCase))
                || (known.Name is null && area.Equals(known.Area, StringComparison.OrdinalIgnoreCase));
            if (areaMatches && (known.Name is null || known.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) && known.When(value))
                return known.Text(value);
        }

        if (BrowserArea(area) is { } browser && area.EndsWith("ExtensionInstallForcelist", StringComparison.OrdinalIgnoreCase))
            return $"{browser} installs this extension and won't let it be removed. On a home PC, check it's one you want: adware uses this.";
        return null;
    }

    private static string? BrowserArea(string area) =>
        area.StartsWith(@"Microsoft\Edge", StringComparison.OrdinalIgnoreCase) ? "Edge"
        : area.StartsWith(@"Google\Chrome", StringComparison.OrdinalIgnoreCase) ? "Chrome"
        : area.StartsWith(@"BraveSoftware\Brave", StringComparison.OrdinalIgnoreCase) ? "Brave"
        : area.StartsWith(@"Mozilla\Firefox", StringComparison.OrdinalIgnoreCase) ? "Firefox"
        : null;

    // ----- findings -----

    internal static List<string> Problems(PolicyReport r, List<PolicyEntry> entries)
    {
        var problems = new List<string>();
        if (entries.Any(e => e.Area.StartsWith("CurrentVersion", StringComparison.Ordinal) && (e.Name is "DisableTaskMgr" or "DisableRegistryTools") && e.Value != "0") && !r.Management.ByOrganisation)
            problems.Add("Task Manager or Registry Editor is blocked on a PC no organisation manages. That is a classic malware sign: run a full Microsoft Defender scan (or the offline scan) before removing the block.");
        return problems;
    }

    internal static List<string> Findings(PolicyReport r, List<PolicyEntry> entries)
    {
        var findings = new List<string>();
        if (entries.Count == 0)
            return findings;

        var m = r.Management;
        if (m.ByOrganisation)
        {
            var by = new List<string>();
            if (m.DomainJoined) by.Add("a domain");
            if (m.EntraJoined == true) by.Add("Entra ID (work or school account)");
            if (m.MdmProviders.Count > 0) by.Add($"MDM ({string.Join(", ", m.MdmProviders)})");
            findings.Add($"This PC is managed by an organisation through {string.Join(" and ", by)}. Its {entries.Count} policies are set on purpose; changing them locally is undone at the next policy refresh. Ask that organisation's IT to change them.");
        }
        else
        {
            var local = m.GroupPolicyObjects.Count > 0 ? " Local Group Policy (gpedit.msc) or" : "";
            findings.Add($"No organisation manages this PC (no domain, Entra ID or MDM), yet {(entries.Count == 1 ? "1 policy is" : $"{entries.Count} policies are")} set. They came from{local} a program writing them directly: privacy or \"debloat\" tools, some installers, or adware. They are what makes Settings say \"Some settings are managed by your organization\". Ones you don't want can be removed with registry.machine-value.delete or registry.user-value.delete (Defender, firewall and AppLocker policies are hazards: the plan says so and asks first).");
        }

        foreach (var browser in entries.Select(e => BrowserArea(e.Area)).Where(b => b is not null).Distinct())
        {
            var count = entries.Count(e => BrowserArea(e.Area) == browser);
            var forced = entries.Count(e => BrowserArea(e.Area) == browser && e.Area.EndsWith("ExtensionInstallForcelist", StringComparison.OrdinalIgnoreCase));
            findings.Add($"{browser} has {count} policies, so it says \"Managed by your organization\"{(forced > 0 ? $", and force-installs {forced} extension(s) that can't be removed: on a home PC, check each one, as adware uses this" : "")}. {browser}'s policy page (edge://policy, chrome://policy) lists them.");
        }

        return findings;
    }
}
