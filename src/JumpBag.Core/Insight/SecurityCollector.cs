using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record AntivirusProduct(string Name, bool? Enabled, bool? UpToDate);

public sealed record DefenderStatus(bool? AntivirusEnabled, bool? RealTimeProtection, bool? TamperProtected, int? SignatureAgeDays, int? QuickScanAgeDays);

public sealed record LastUpdate(DateTime Installed, string Title);

public sealed record SecurityReport
{
    public bool RunningElevated { get; init; }
    public bool UserIsAdministrator { get; init; }
    public List<AntivirusProduct> Antivirus { get; init; } = [];
    public DefenderStatus? Defender { get; init; }
    public Dictionary<string, bool?> FirewallEnabled { get; init; } = [];
    public bool? SecureBoot { get; init; }
    public string? BitLockerSystemDrive { get; init; }
    public bool? TpmPresent { get; init; }
    public bool? UacEnabled { get; init; }
    public bool? RemoteDesktopEnabled { get; init; }
    public LastUpdate? LastWindowsUpdate { get; init; }
    public List<string> Notes { get; init; } = [];
}

/// <summary>Reports security posture. It only reads settings; it never changes them.</summary>
public static class SecurityCollector
{
    public static SecurityReport Collect()
    {
        var notes = new List<string>();
        return new SecurityReport
        {
            RunningElevated = Elevation.IsElevated(),
            UserIsAdministrator = Elevation.UserIsAdministrator(),
            Antivirus = Antivirus(notes),
            Defender = Defender(notes),
            FirewallEnabled = Firewall(),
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
            RemoteDesktopEnabled = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections") is { } deny ? deny == 0 : null,
            LastWindowsUpdate = LastUpdateInstalled(notes),
            Notes = notes.Distinct().ToList(),
        };
    }

    private static List<AntivirusProduct> Antivirus(List<string> notes) =>
        Wmi.Query(Wmi.SecurityCenter, "SELECT displayName, productState FROM AntiVirusProduct", notes, "Antivirus products")
            .Select(product =>
            {
                var state = Wmi.Long(product, "productState");

                // productState packs flags as hex: digits 3-4 are "10"/"11" when on, digits 5-6 are "00" when up to date.
                var hex = state?.ToString("X6", CultureInfo.InvariantCulture);
                return new AntivirusProduct(
                    Wmi.Str(product, "displayName") ?? "unknown",
                    hex is null ? null : hex.Substring(2, 2) is "10" or "11",
                    hex is null ? null : hex.Substring(4, 2) == "00");
            })
            .ToList();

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

    private static Dictionary<string, bool?> Firewall()
    {
        const string policy = @"SOFTWARE\Policies\Microsoft\WindowsFirewall";
        const string local = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
        (string Label, string Key)[] profiles = [("domain", "DomainProfile"), ("private", "StandardProfile"), ("public", "PublicProfile")];

        var result = new Dictionary<string, bool?>();
        foreach (var (label, key) in profiles)
        {
            // Group Policy wins over the local setting when it is set.
            var value = Reg.Int(RegistryHive.LocalMachine, $@"{policy}\{key}", "EnableFirewall")
                ?? Reg.Int(RegistryHive.LocalMachine, $@"{local}\{key}", "EnableFirewall");
            result[label] = value is null ? null : value == 1;
        }

        return result;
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

            dynamic history = searcher.QueryHistory(0, Math.Min(total, 50));
            int count = history.Count;
            for (var i = 0; i < count; i++)
            {
                dynamic entry = history.Item(i);
                int result = entry.ResultCode;
                int operation = entry.Operation;
                string title = entry.Title;
                if (result == 2 && operation == 1 && !IsDefinitionUpdate(title)) // succeeded installation
                {
                    DateTime date = entry.Date;
                    return new LastUpdate(date.ToLocalTime(), title);
                }
            }
        }
        catch (COMException)
        {
            notes.Add("Windows Update history could not be read.");
        }

        return null;
    }

    /// <summary>Antivirus definition updates arrive daily and say nothing about whether Windows itself is current.</summary>
    internal static bool IsDefinitionUpdate(string title) =>
        title.Contains("Security Intelligence Update", StringComparison.OrdinalIgnoreCase)
        || title.Contains("Definition Update", StringComparison.OrdinalIgnoreCase);
}
