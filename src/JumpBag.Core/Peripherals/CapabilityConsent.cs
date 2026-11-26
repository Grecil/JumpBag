using Microsoft.Win32;

namespace JumpBag.Core.Peripherals;

/// <summary>
/// Windows' privacy switches for a device capability (microphone, webcam) and which apps use it right now,
/// from CapabilityAccessManager's consent store. Read-only.
/// </summary>
public static class CapabilityConsent
{
    private const string Store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

    /// <summary>"allowed", "off for the PC" (HKLM) or "off for this user" (HKCU): the main switch.</summary>
    public static string Access(string capability)
    {
        if (Value(Registry.LocalMachine, Store + capability) == "Deny")
            return "off for the PC";
        return Value(Registry.CurrentUser, Store + capability) == "Deny" ? "off for this user" : "allowed";
    }

    /// <summary>
    /// "Let desktop apps access your camera/microphone": a separate switch. Off, Zoom, Teams (classic),
    /// browsers and other desktop programs can't use the device while Store apps such as Camera still can.
    /// </summary>
    public static bool DesktopAppsAllowed(string capability) =>
        Value(Registry.CurrentUser, Store + capability + @"\NonPackaged") != "Deny"
        && Value(Registry.LocalMachine, Store + capability + @"\NonPackaged") != "Deny";

    /// <summary>
    /// Apps using the device now: an app whose LastUsedTimeStart is set and LastUsedTimeStop is 0. Desktop
    /// apps sit under NonPackaged (their path with # for \); Store apps by package family name.
    /// </summary>
    public static List<string> InUseBy(string capability)
    {
        var users = new List<string>();
        using var store = Registry.CurrentUser.OpenSubKey(Store + capability);
        if (store is null)
            return users;

        void Check(RegistryKey parent, string subkey, bool desktop)
        {
            using var app = parent.OpenSubKey(subkey);
            if (app?.GetValue("LastUsedTimeStart") is long start && start > 0 && app.GetValue("LastUsedTimeStop") is long stop && stop == 0)
                users.Add(desktop ? Path.GetFileName(subkey.Replace('#', '\\')) : subkey.Split('_')[0]);
        }

        foreach (var name in store.GetSubKeyNames().Where(n => n != "NonPackaged"))
            Check(store, name, desktop: false);
        using (var desktopApps = store.OpenSubKey("NonPackaged"))
        {
            foreach (var name in desktopApps?.GetSubKeyNames() ?? [])
                Check(desktopApps!, name, desktop: true);
        }

        return users.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? Value(RegistryKey hive, string path)
    {
        using var key = hive.OpenSubKey(path);
        return key?.GetValue("Value") as string;
    }
}
