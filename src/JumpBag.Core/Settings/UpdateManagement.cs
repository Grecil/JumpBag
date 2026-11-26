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

    public bool Managed => Wsus || ForBusiness || AutomaticUpdatesOff || InternetLocationsBlocked;

    /// <summary>DISM RestoreHealth will probably fail to fetch files: nothing allows Windows Update and no other source is set.</summary>
    public bool RepairLikelyBlocked =>
        !RepairSourceSet && (RepairDownloadsBlocked || ((Wsus || InternetLocationsBlocked) && !RepairFromWindowsUpdate));

    private const string Policies = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string Servicing = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Servicing";

    public static UpdateManagement Read() => Read((path, name) =>
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key?.GetValue(name);
    });

    /// <summary>From a lookup of HKLM values by key path and value name (tests pass a dictionary).</summary>
    internal static UpdateManagement Read(Func<string, string, object?> value)
    {
        int? Int(string path, string name) => value(path, name) is int i ? i : null;
        bool Has(string path, string name) => !string.IsNullOrWhiteSpace(value(path, name)?.ToString());
        var au = Policies + @"\AU";

        return new UpdateManagement
        {
            Wsus = Int(au, "UseWUServer") == 1 && Has(Policies, "WUServer"),
            ForBusiness = Int(Policies, "DeferFeatureUpdates") == 1 || Int(Policies, "DeferQualityUpdates") == 1
                || Has(Policies, "DeferFeatureUpdatesPeriodInDays") || Has(Policies, "DeferQualityUpdatesPeriodInDays")
                || Int(Policies, "TargetReleaseVersion") == 1 || Has(Policies, "TargetReleaseVersionInfo"),
            AutomaticUpdatesOff = Int(au, "NoAutoUpdate") == 1,
            InternetLocationsBlocked = Int(Policies, "DoNotConnectToWindowsUpdateInternetLocations") == 1,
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
