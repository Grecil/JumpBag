using System.Globalization;
using Microsoft.Win32;

namespace JumpBag.Core.Settings;

/// <summary>Windows Update restart and pause settings.</summary>
public sealed record UpdateSettings
{
    /// <summary>Active hours (0-23): Windows doesn't restart for updates between these hours.</summary>
    public int? ActiveHoursStart { get; init; }

    public int? ActiveHoursEnd { get; init; }

    /// <summary>"Adjust active hours automatically" based on use.</summary>
    public bool ActiveHoursAutomatic { get; init; }

    /// <summary>"Notify me when a restart is required to finish updating".</summary>
    public bool RestartNotifications { get; init; }

    /// <summary>When paused, the date updates resume (UTC, as Windows stores it).</summary>
    public string? PausedUntil { get; init; }

    /// <summary>The NoAutoRebootWithLoggedOnUsers policy: no automatic restart while someone is signed in.</summary>
    public bool NoAutoRestartWhileSignedIn { get; init; }

    /// <summary>An update is installed and waiting for a restart.</summary>
    public bool RestartPending { get; init; }

    /// <summary>Windows Update policies set on this PC (value names), which make Settings say "managed by your organization".</summary>
    public List<string> Policies { get; init; } = [];
}

public sealed record TimeSettings
{
    public string TimeZone { get; init; } = "";
    public string TimeZoneName { get; init; } = "";
    public string UtcOffset { get; init; } = "";

    /// <summary>"Set time zone automatically" (the tzautoupdate service). Needs location access.</summary>
    public bool AutomaticTimeZone { get; init; }

    /// <summary>"Set time automatically" (Windows Time syncs with an internet time server).</summary>
    public bool AutomaticTime { get; init; }

    public string? TimeServer { get; init; }

    /// <summary>Location access for the PC ("Allow" or "Deny"); automatic time zone needs it.</summary>
    public string? LocationAccess { get; init; }
}

/// <summary>A keyboard layout as Windows names it: "0409:00020409" is United States-International for English (United States).</summary>
public sealed record KeyboardLayout(string Id, string? Name);

public sealed record InputLanguage(string Tag, string? Name, List<KeyboardLayout> Layouts);

public sealed record KeyboardSettings
{
    /// <summary>The Print Screen key opens the Snipping Tool (Windows 11's default) instead of copying the screen.</summary>
    public bool PrintScreenOpensSnipping { get; init; }

    /// <summary>False when the setting has never been changed and Windows' default applies.</summary>
    public bool PrintScreenSetExplicitly { get; init; }

    /// <summary>Languages in preference order (the first is the preferred display language) and their keyboards.</summary>
    public List<InputLanguage> Languages { get; init; } = [];

    /// <summary>Layouts matching a search, with the id to pass to keyboard.layout.add.</summary>
    public List<KeyboardLayout>? Matches { get; init; }
}

public sealed record EverydaySettingsReport
{
    public UpdateSettings Updates { get; init; } = new();
    public TimeSettings Time { get; init; } = new();
    public KeyboardSettings Keyboard { get; init; } = new();
    public List<string> Findings { get; init; } = [];
}

/// <summary>
/// Single settings people often ask about: Windows Update restarts and pausing, the time zone and clock
/// sync, the Print Screen key and keyboard layouts. Read-only.
/// </summary>
public static class EverydaySettingsCollector
{
    private const string UxSettings = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
    private const string UpdatePolicies = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";

    public static EverydaySettingsReport Collect(string? findLayout = null)
    {
        var updates = Updates();
        var time = Time();
        var keyboard = Keyboard() with { Matches = string.IsNullOrWhiteSpace(findLayout) ? null : FindLayouts(findLayout) };
        return new EverydaySettingsReport { Updates = updates, Time = time, Keyboard = keyboard, Findings = Findings(updates, time, keyboard) };
    }

    public static UpdateSettings Updates()
    {
        using var ux = Registry.LocalMachine.OpenSubKey(UxSettings);
        var policies = new List<string>();
        foreach (var path in new[] { UpdatePolicies, UpdatePolicies + @"\AU" })
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            if (key is not null)
                policies.AddRange(key.GetValueNames().Where(n => n.Length > 0));
        }

        using var au = Registry.LocalMachine.OpenSubKey(UpdatePolicies + @"\AU");
        using var pending = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
        return new UpdateSettings
        {
            ActiveHoursStart = ux?.GetValue("ActiveHoursStart") as int?,
            ActiveHoursEnd = ux?.GetValue("ActiveHoursEnd") as int?,
            ActiveHoursAutomatic = ux?.GetValue("SmartActiveHoursState") is 1,
            RestartNotifications = ux?.GetValue("RestartNotificationsAllowed2") is 1,
            PausedUntil = PausedUntil(ux?.GetValue("PauseUpdatesExpiryTime") as string),
            NoAutoRestartWhileSignedIn = au?.GetValue("NoAutoRebootWithLoggedOnUsers") is 1,
            RestartPending = pending is not null,
            Policies = policies.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    /// <summary>A pause that has already ended isn't reported.</summary>
    internal static string? PausedUntil(string? expiry, DateTime? now = null) =>
        DateTime.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var until)
        && until > (now ?? DateTime.UtcNow)
            ? until.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
            : null;

    public static TimeSettings Time()
    {
        var zone = TimeZoneInfo.Local;
        var offset = zone.GetUtcOffset(DateTime.Now);
        using var tz = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\tzautoupdate");
        using var w32 = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\W32Time\Parameters");
        using var location = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location");
        var server = w32?.GetValue("NtpServer") as string;
        return new TimeSettings
        {
            TimeZone = zone.Id,
            TimeZoneName = zone.DisplayName,
            UtcOffset = (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            AutomaticTimeZone = tz?.GetValue("Start") is 3,
            AutomaticTime = w32?.GetValue("Type") is string type && !type.Equals("NoSync", StringComparison.OrdinalIgnoreCase),
            TimeServer = server?.Split(',')[0],
            LocationAccess = location?.GetValue("Value") as string,
        };
    }

    public static KeyboardSettings Keyboard()
    {
        using var keyboard = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
        var snipping = keyboard?.GetValue("PrintScreenKeyForSnippingEnabled") as int?;
        return new KeyboardSettings
        {
            PrintScreenOpensSnipping = snipping is { } value ? value == 1 : Environment.OSVersion.Version.Build >= 22000,
            PrintScreenSetExplicitly = snipping is not null,
            Languages = Languages(),
        };
    }

    /// <summary>The user's language list as Settings shows it, from HKCU\Control Panel\International\User Profile.</summary>
    public static List<InputLanguage> Languages()
    {
        using var profile = Registry.CurrentUser.OpenSubKey(@"Control Panel\International\User Profile");
        if (profile?.GetValue("Languages") is not string[] tags)
            return [];

        var languages = new List<InputLanguage>();
        foreach (var tag in tags)
        {
            using var key = profile.OpenSubKey(tag);
            var layouts = (key?.GetValueNames() ?? [])
                .Where(IsLayoutId)
                .OrderBy(n => key!.GetValue(n) as int? ?? int.MaxValue)
                .Select(id => new KeyboardLayout(id, LayoutName(id)))
                .ToList();
            languages.Add(new InputLanguage(tag, LanguageName(tag), layouts));
        }

        return languages;
    }

    /// <summary>"0409:00020409": a language id and a keyboard layout id. Input methods (IMEs) use other forms and are listed as given.</summary>
    internal static bool IsLayoutId(string name) =>
        name.Length >= 9 && name[4] == ':' && name[..4].All(Uri.IsHexDigit);

    internal static string? LayoutName(string id)
    {
        var klid = id.Length == 13 ? id[5..] : null;
        if (klid is null || !klid.All(Uri.IsHexDigit))
            return null;
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts\{klid}");
        return key?.GetValue("Layout Text") as string;
    }

    private static string? LanguageName(string tag)
    {
        try
        {
            return CultureInfo.GetCultureInfo(tag).EnglishName;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keyboard layouts installed with Windows whose name contains <paramref name="query"/>. Each id pairs
    /// the layout with the language it belongs to by default; any layout can be added to any language.
    /// </summary>
    public static List<KeyboardLayout> FindLayouts(string query)
    {
        using var layouts = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts");
        if (layouts is null)
            return [];
        var found = new List<KeyboardLayout>();
        foreach (var klid in layouts.GetSubKeyNames().Where(k => k.Length == 8 && k.All(Uri.IsHexDigit)))
        {
            using var key = layouts.OpenSubKey(klid);
            if (key?.GetValue("Layout Text") is string name && name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
                found.Add(new KeyboardLayout($"{klid[4..].ToUpperInvariant()}:{klid.ToUpperInvariant()}", name));
        }

        return found.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Take(40).ToList();
    }

    internal static List<string> Findings(UpdateSettings updates, TimeSettings time, KeyboardSettings keyboard)
    {
        var findings = new List<string>();
        if (updates.RestartPending)
        {
            findings.Add(updates.RestartNotifications
                ? "An update is waiting for a restart. Restart when convenient; Windows restarts on its own outside active hours."
                : "An update is waiting for a restart, and restart notifications are off, so Windows may restart outside active hours without warning. updates.restart-notifications.enable shows a reminder first.");
        }

        if (updates.PausedUntil is { } until)
            findings.Add($"Updates are paused until {until}. Security fixes wait too; undoing the pause resumes them.");
        if (updates.Policies.Count > 0)
            findings.Add($"Windows Update policies are set on this PC ({string.Join(", ", updates.Policies)}), so Settings > Windows Update says some settings are managed by your organization.");
        if (updates.ActiveHoursAutomatic)
            findings.Add("Active hours adjust automatically from when the PC is used. Setting them with updates.active-hours.set turns that off.");

        if (time.AutomaticTimeZone && time.LocationAccess is "Deny")
            findings.Add("Set time zone automatically is on, but location access is off, so Windows can't tell where it is and the time zone won't change on its own. Turn location on, or set the zone with time.zone.set after time.auto-zone.disable.");
        if (!time.AutomaticTime)
            findings.Add("Set time automatically is off, so the clock drifts. Turn it on in Settings > Time & language > Date & time, then time.sync.now.");

        var all = keyboard.Languages.SelectMany(l => l.Layouts).ToList();
        if (all.Count > 1)
            findings.Add($"{all.Count} keyboards are installed; Win+Space or Left Alt+Shift switches between them, which is how typed characters change by accident. keyboard.layout.remove removes one that isn't needed.");
        return findings;
    }
}
