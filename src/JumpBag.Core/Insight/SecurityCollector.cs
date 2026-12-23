using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using JumpBag.Core.Accounts;
using JumpBag.Core.Network;
using JumpBag.Core.Sharing;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record AntivirusProduct(string Name, bool? Enabled, bool? UpToDate);

public sealed record FirewallProduct(string Name, bool? Enabled);

public sealed record DefenderStatus(bool? AntivirusEnabled, bool? RealTimeProtection, bool? TamperProtected, int? SignatureAgeDays, int? QuickScanAgeDays);

public sealed record LastUpdate(DateTime Installed, string Title);

public sealed record SecurityReport
{
    public bool RunningElevated { get; init; }
    public bool UserIsAdministrator { get; init; }
    public List<AntivirusProduct> Antivirus { get; init; } = [];
    public DefenderStatus? Defender { get; init; }

    /// <summary>Firewall apps registered with Security Center. One that is on does the job when Windows Firewall is off.</summary>
    public List<FirewallProduct> FirewallProducts { get; init; } = [];

    /// <summary>Without its service the firewall is off, whatever its settings say.</summary>
    public string? FirewallService { get; init; }

    public Dictionary<string, bool?> FirewallEnabled { get; init; } = [];
    public bool? SecureBoot { get; init; }
    public string? BitLockerSystemDrive { get; init; }
    public bool? TpmPresent { get; init; }
    public bool? UacEnabled { get; init; }
    public bool? RemoteDesktopEnabled { get; init; }
    public LastUpdate? LastWindowsUpdate { get; init; }

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Reports security posture. It only reads settings; it never changes them.</summary>
public static partial class SecurityCollector
{
    public static SecurityReport Collect()
    {
        var notes = new List<string>();
        var firewall = FirewallRules.State(notes);
        var report = new SecurityReport
        {
            RunningElevated = Elevation.IsElevated(),
            UserIsAdministrator = Elevation.UserIsAdministrator(),
            Antivirus = [.. Wmi.Query(Wmi.SecurityCenter, "SELECT displayName, productState FROM AntiVirusProduct", notes, "Antivirus products").Select(Product).Select(p => new AntivirusProduct(p.Name, p.Enabled, p.UpToDate))],
            Defender = Defender(notes),
            FirewallProducts = ReadFirewallProducts(notes),
            FirewallService = firewall.Service,
            FirewallEnabled = firewall.On,
            SecureBoot = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled") switch
            {
                1 => true,
                0 => false,
                _ => null,
            },
            BitLockerSystemDrive = BitLocker(notes),
            TpmPresent = Tpm(notes),
            // EnableLUA is often absent; Windows treats a missing value as UAC on.
            UacEnabled = (Reg.Int(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA") ?? 1) != 0,
            RemoteDesktopEnabled = SharingCollector.RemoteDesktop().On,
            LastWindowsUpdate = LastUpdateInstalled(notes),
            Notes = notes.Distinct().ToList(),
        };
        return report with { Problems = Problems(report), Findings = Findings(report, DateTime.Now) };
    }

    /// <summary>Protections against malware and the network that are off now.</summary>
    internal static List<string> Problems(SecurityReport r)
    {
        var problems = new List<string>();

        // Windows Server has no Security Center to list the products, so there Defender's own state counts.
        var off = r.Antivirus.Count > 0 ? r.Antivirus.All(a => a.Enabled == false) : r.Defender?.RealTimeProtection == false;
        if (off)
            problems.Add($"No antivirus is on{(r.Antivirus.Count > 0 ? $" ({string.Join(", ", r.Antivirus.Select(a => a.Name))}: off)" : "")}. Turn real-time protection on in Windows Security > Virus & threat protection. If it turns off again, a policy or another program does that: get_policies.");

        if (AnotherFirewallIsOn(r))
            return problems;

        var profiles = r.FirewallEnabled.Where(p => p.Value == false).Select(p => p.Key).ToList();
        if (FirewallServiceOff(r) is { } serviceOff)
            problems.Add(serviceOff);
        else if (profiles.Count > 0)
            problems.Add($"Windows Firewall is off for {string.Join(" and ", profiles)} networks, so nothing there blocks connections to this PC. Windows Security > Firewall & network protection turns it on. Another firewall app can have turned it off to do the same job.");
        return problems;
    }

    private static List<FirewallProduct> ReadFirewallProducts(List<string> notes) =>
        [.. Wmi.Query(Wmi.SecurityCenter, "SELECT displayName, productState FROM FirewallProduct", notes, "Firewall products").Select(Product).Select(p => new FirewallProduct(p.Name, p.Enabled))];

    /// <summary>The other firewall app that's on, when Windows Firewall is off for some kind of network. Null when there's none, or when it can't be told.</summary>
    internal static string? OtherFirewall(IReadOnlyDictionary<string, bool?> windowsFirewall, List<string> notes) =>
        windowsFirewall.Values.Contains(false) ? OtherFirewall(ReadFirewallProducts(notes)) : null;

    private static bool AnotherFirewallIsOn(SecurityReport r) => OtherFirewall(r.FirewallProducts) is not null;

    /// <summary>Windows Firewall isn't another firewall, should Security Center list it too.</summary>
    internal static string? OtherFirewall(List<FirewallProduct> products) =>
        products.FirstOrDefault(p => p.Enabled == true && !p.Name.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase) && !p.Name.StartsWith("Microsoft Defender", StringComparison.OrdinalIgnoreCase))?.Name;

    private static string? FirewallServiceOff(SecurityReport r) => r.FirewallService is "stopped" or "disabled"
        ? $"Windows Firewall's service (mpssvc) {(r.FirewallService == "disabled" ? "is disabled" : "isn't running")}, so the firewall blocks nothing, although its settings can still say that it's on. Often a tuning tool did this. Set Start to 2 under HKLM\\SYSTEM\\CurrentControlSet\\Services\\mpssvc with registry.machine-value.set (it asks for a yes first), then restart."
        : null;

    /// <summary>What else Windows turns on and is off or old now. What's a choice, such as no BitLocker, is only in the report.</summary>
    internal static List<string> Findings(SecurityReport r, DateTime now)
    {
        var findings = new List<string>();

        int? old = r.Defender is { RealTimeProtection: true, SignatureAgeDays: > 7 and var days } ? days : null;
        foreach (var product in r.Antivirus.Where(a => a.Enabled == true && (a.UpToDate == false || (old is not null && IsDefender(a)))))
            findings.Add($"{product.Name}'s virus definitions are out of date{(old is not null && IsDefender(product) ? $" ({old} days old)" : "")}, so it misses newer malware. Update them in the app itself{(IsDefender(product) ? " (Windows Security > Virus & threat protection > Protection updates)" : "")}.");
        if (r.Defender is { RealTimeProtection: true, TamperProtected: false })
            findings.Add("Tamper protection is off, so a program with administrator rights can turn Defender off. Windows Security > Virus & threat protection > Manage settings turns it on.");

        // Another firewall app can work without this service, but Windows' own rules don't.
        if (AnotherFirewallIsOn(r) && FirewallServiceOff(r) is { } serviceOff)
            findings.Add(serviceOff);
        if (r.UacEnabled == false)
            findings.Add(AccountsCollector.UacOff);
        if (r.SecureBoot == false)
            findings.Add("Secure Boot is off. It stops malware that loads before Windows, and some games ask for it. It's a setting in the PC's firmware, for PCs that start Windows in UEFI mode.");
        if (r.BitLockerSystemDrive == "suspended")
            findings.Add("BitLocker is suspended on the system drive, so its encryption protects nothing until it resumes. After an update or a firmware change, a restart resumes it. Otherwise: Control Panel > BitLocker Drive Encryption > Resume protection.");
        if (r.LastWindowsUpdate is { } last && (now - last.Installed).TotalDays is > 60 and var age)
            findings.Add($"The last Windows update was installed {age:0} days ago ({last.Title}). Security fixes come every month: look in Settings > Windows Update, and get_repair_status explains failed ones.");

        return findings;
    }

    private static bool IsDefender(AntivirusProduct product) => product.Name.Contains("Defender", StringComparison.OrdinalIgnoreCase);

    /// <summary>A product registered with Security Center, antivirus or firewall.</summary>
    private static (string Name, bool? Enabled, bool? UpToDate) Product(ManagementBaseObject product)
    {
        // productState packs flags as hex: digits 3-4 are "10"/"11" when on, digits 5-6 are "00" when up to date.
        var hex = Wmi.Long(product, "productState")?.ToString("X6", CultureInfo.InvariantCulture);
        return (
            Wmi.Str(product, "displayName") ?? "unknown",
            hex is null ? null : hex.Substring(2, 2) is "10" or "11",
            hex is null ? null : hex.Substring(4, 2) == "00");
    }

    private static DefenderStatus? Defender(List<string> notes)
    {
        var status = Wmi.Query(Wmi.Defender, "SELECT AntivirusEnabled, RealTimeProtectionEnabled, IsTamperProtected, AntivirusSignatureAge, QuickScanAge FROM MSFT_MpComputerStatus", notes, "Microsoft Defender").FirstOrDefault();
        if (status is null)
            return null;

        var quickScanAge = Wmi.Int(status, "QuickScanAge");
        return new DefenderStatus(
            Wmi.Bool(status, "AntivirusEnabled"),
            Wmi.Bool(status, "RealTimeProtectionEnabled"),
            Wmi.Bool(status, "IsTamperProtected"),
            Wmi.Int(status, "AntivirusSignatureAge"),
            quickScanAge is >= 0 and < 65535 ? quickScanAge : null);
    }

    private static string? BitLocker(List<string> notes)
    {
        var drive = (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\');
        try
        {
            // The shell exposes BitLocker state without administrator rights.
            var code = Com.RunSta<object?>(() =>
            {
                dynamic? shell = Com.Create("Shell.Application");
                dynamic? item = shell?.NameSpace(17)?.ParseName(drive);
                return item?.ExtendedProperty("System.Volume.BitLockerProtection");
            });

            return code switch
            {
                null => "not available",
                1 => "on",
                2 => "off",
                3 => "encrypting",
                4 => "decrypting",
                5 => "suspended",
                6 => "on (locked)",
                _ => $"unknown (code {code})",
            };
        }
        catch (COMException)
        {
            notes.Add("BitLocker status could not be read.");
            return null;
        }
    }

    private static bool? Tpm(List<string> notes)
    {
        var tpm = Wmi.Query(Wmi.Tpm, "SELECT IsEnabled_InitialValue FROM Win32_Tpm", notes, "TPM");
        if (tpm.Count > 0)
            return true;

        return Elevation.IsElevated() ? false : null;
    }

    private static LastUpdate? LastUpdateInstalled(List<string> notes)
    {
        try
        {
            dynamic? session = Com.Create("Microsoft.Update.Session");
            if (session is null)
                return null;

            dynamic searcher = session.CreateUpdateSearcher();
            int total = searcher.GetTotalHistoryCount();
            if (total == 0)
                return null;

            // Newest first. Definition updates alone can fill weeks of it, so look further back until one is found.
            const int page = 100;
            for (var start = 0; start < Math.Min(total, 10 * page); start += page)
            {
                dynamic history = searcher.QueryHistory(start, Math.Min(total - start, page));
                int count = history.Count;
                for (var i = 0; i < count; i++)
                {
                    dynamic entry = history.Item(i);
                    int result = entry.ResultCode;
                    int operation = entry.Operation;
                    string title = entry.Title;
                    if (result == 2 && operation == 1 && UpdatesWindows(title)) // succeeded installation
                    {
                        DateTime date = entry.Date;
                        return new LastUpdate(date.ToLocalTime(), title);
                    }
                }
            }
        }
        catch (COMException)
        {
            notes.Add("Windows Update history could not be read.");
        }

        return null;
    }

    /// <summary>
    /// Whether an installed update says that Windows itself is current. Titles are in the display language, so this goes
    /// by the parts that aren't: "Windows 11", or the build in brackets. Drivers, Store apps, .NET, and what Defender
    /// and the security platform get on their own say nothing about it.
    /// </summary>
    internal static bool UpdatesWindows(string title) =>
        WindowsOrBuild().IsMatch(title) && !title.Contains(".NET", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\bWindows 1\d\b|\(\d{5}\.\d+\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsOrBuild();
}
