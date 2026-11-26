using Microsoft.Win32;

namespace JumpBag.Core.Settings;

/// <summary>
/// Whether an organisation's policy decides where this PC's updates come from, and whether component store
/// repair (DISM RestoreHealth) may download from Windows Update. Read from the policy keys Group Policy and
/// MDM write; nothing here changes anything.
/// </summary>
public sealed record UpdateManagement
{
    /// <summary>A WSUS server is set and in use (WUServer with UseWUServer=1).</summary>
    public bool Wsus { get; init; }

    /// <summary>Windows Update for Business: deferrals or a target version.</summary>
    public bool ForBusiness { get; init; }

    public bool AutomaticUpdatesOff { get; init; }

    public bool InternetLocationsBlocked { get; init; }

    /// <summary>"Specify settings for optional component installation and component repair": download repair content from Windows Update instead of WSUS.</summary>
    public bool RepairFromWindowsUpdate { get; init; }

    /// <summary>The same policy: never download repair content from Windows Update.</summary>
    public bool RepairDownloadsBlocked { get; init; }

    /// <summary>The same policy names a repair source (a mounted image or a share).</summary>
    public bool RepairSourceSet { get; init; }

    /// <summary>Some of this comes from MDM (Intune or another device manager) rather than Group Policy.</summary>
    public bool Mdm { get; init; }

    public bool Managed => Wsus || ForBusiness || AutomaticUpdatesOff || InternetLocationsBlocked;

    /// <summary>DISM RestoreHealth will probably fail to fetch files: nothing allows Windows Update and no other source is set.</summary>
    public bool RepairLikelyBlocked =>
        !RepairSourceSet && (RepairDownloadsBlocked || ((Wsus || InternetLocationsBlocked) && !RepairFromWindowsUpdate));

    private const string Policies = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    /// <summary>
    /// Where MDM (Intune's update rings and the Update policy CSP) stores its update policies; Intune doesn't write
    /// the Group Policy key. Not yet checked on an Intune-enrolled PC: the value names are the CSP's.
    /// </summary>
    private const string MdmUpdate = @"SOFTWARE\Microsoft\PolicyManager\current\device\Update";
    private const string Servicing = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Servicing";

    public static UpdateManagement Read() => Read((path, name) =>
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.GetValue(name);
    });

    /// <summary>From a lookup of HKLM values by key path and value name (tests pass a dictionary).</summary>
    internal static UpdateManagement Read(Func<string, string, object?> value)
    {
        int? Int(string path, string name) => value(path, name) switch
        {
            int i => i,
            string text when int.TryParse(text, out var n) => n, // MDM may store numbers as text
            _ => null,
        };
        bool Has(string path, string name) => !string.IsNullOrWhiteSpace(value(path, name)?.ToString());
        var au = Policies + @"\AU";

        // The Update CSP's names: deferrals, pauses and a target version are Windows Update for Business;
        // AllowAutoUpdate 5 turns automatic updates off; UpdateServiceUrl names a WSUS server (its default is
        // Microsoft's); AllowUpdateService 0 blocks Microsoft's update service.
        var mdmUrl = value(MdmUpdate, "UpdateServiceUrl")?.ToString();
        var mdmWsus = !string.IsNullOrWhiteSpace(mdmUrl) && !mdmUrl.Contains("update.microsoft.com", StringComparison.OrdinalIgnoreCase);
        var mdmBusiness = Has(MdmUpdate, "DeferFeatureUpdatesPeriodInDays") || Has(MdmUpdate, "DeferQualityUpdatesPeriodInDays")
            || Has(MdmUpdate, "TargetReleaseVersion") || Has(MdmUpdate, "ProductVersion")
            || Int(MdmUpdate, "PauseFeatureUpdates") == 1 || Int(MdmUpdate, "PauseQualityUpdates") == 1;
        var mdmAutoOff = Int(MdmUpdate, "AllowAutoUpdate") == 5;
        var mdmBlocked = Int(MdmUpdate, "AllowUpdateService") == 0;

        return new UpdateManagement
        {
            Wsus = (Int(au, "UseWUServer") == 1 && Has(Policies, "WUServer")) || mdmWsus,
            ForBusiness = Int(Policies, "DeferFeatureUpdates") == 1 || Int(Policies, "DeferQualityUpdates") == 1
                || Has(Policies, "DeferFeatureUpdatesPeriodInDays") || Has(Policies, "DeferQualityUpdatesPeriodInDays")
                || Int(Policies, "TargetReleaseVersion") == 1 || Has(Policies, "TargetReleaseVersionInfo") || mdmBusiness,
            AutomaticUpdatesOff = Int(au, "NoAutoUpdate") == 1 || mdmAutoOff,
            InternetLocationsBlocked = Int(Policies, "DoNotConnectToWindowsUpdateInternetLocations") == 1 || mdmBlocked,
            Mdm = mdmWsus || mdmBusiness || mdmAutoOff || mdmBlocked,
            RepairFromWindowsUpdate = Int(Servicing, "RepairContentServerSource") == 2,
            RepairDownloadsBlocked = Int(Servicing, "UseWindowsUpdate") == 2,
            RepairSourceSet = Has(Servicing, "LocalSourcePath"),
        };
    }

    /// <summary>How updates are managed, in words, or null when they aren't.</summary>
    public string? Describe()
    {
        var parts = new List<string>();
        if (Wsus)
            parts.Add("updates come from a WSUS server");
        if (ForBusiness)
            parts.Add("Windows Update for Business delays updates or holds a version");
        if (AutomaticUpdatesOff)
            parts.Add("automatic updates are turned off by policy");
        if (InternetLocationsBlocked)
            parts.Add("Windows Update can't reach Microsoft's servers");
        if (parts.Count > 0 && Mdm)
            parts.Add("set through a device manager such as Intune");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>The warning for a Windows Update repair (cache reset, repair fix), or null.</summary>
    public string? UpdateRepairWarning() => Describe() is { } how
        ? $"Windows Update on this PC is managed by an organisation ({how}). A repair won't change that policy, and an update that doesn't arrive may be the policy working as intended: check with whoever manages this PC first."
        : null;

    /// <summary>The warning for DISM RestoreHealth, or null.</summary>
    public string? ComponentRepairWarning() => RepairLikelyBlocked
        ? "On this managed PC, DISM RestoreHealth probably can't download repair files from Windows Update: the policy \"Specify settings for optional component installation and component repair\" doesn't allow it. It would likely fail after a long wait with 0x800f081f, 0x800f0906 or 0x800f0907. Ask whoever manages this PC, or repair from a Windows image of the same version (DISM /Source)."
        : UpdateRepairWarning();
}
