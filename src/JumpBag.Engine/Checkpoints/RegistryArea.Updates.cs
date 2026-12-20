using System.Text.RegularExpressions;

namespace JumpBag.Engine.Checkpoints;

/// <summary>
/// What an update leaves behind: Windows, Defender, a driver or an app replaced its own files and wrote their new paths
/// and versions, or a network adapter came or went. Nobody chose those values, and writing the old ones back would point
/// at a version that isn't in use any more.
/// </summary>
internal sealed partial class RegistryArea
{
    private const string NetworkAdapterClass = @"HKLM\SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
    private const string AdapterSettings = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";

    /// <summary>What happened to devices and network adapters between the two readings.</summary>
    private sealed class DeviceHistory
    {
        private readonly HashSet<string> adapters;
        private readonly HashSet<string> replaced = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> updated = new(StringComparer.OrdinalIgnoreCase);

        public DeviceHistory(RegistrySnapshot old, RegistrySnapshot now)
        {
            adapters = AdaptersIn(old);
            var current = AdaptersIn(now);

            // One reading without any (they couldn't be read, or weren't asked for) says nothing about who came or went.
            if (adapters.Count == 0 || current.Count == 0)
                adapters.Clear();
            else
                adapters.SymmetricExceptWith(current);

            foreach (var (key, before) in old.Keys.Where(k => DeviceInstance().IsMatch(k.Key)))
            {
                if (!now.Keys.TryGetValue(key, out var after))
                    continue;
                if (Adapter(before) is { } was && Adapter(after) is { } isNow && !was.Equals(isNow, StringComparison.OrdinalIgnoreCase))
                    replaced.Add(key);
                // Windows' own drivers get a new version with every Windows update.
                else if (before.GetValueOrDefault("DriverVersion") != after.GetValueOrDefault("DriverVersion") && !(IsMicrosoft(before) && IsMicrosoft(after)))
                    updated.Add(key);
            }
        }

        private static string? Adapter(Dictionary<string, RegValue> device) =>
            device.GetValueOrDefault("NetCfgInstanceId")?.Data is { } id && AdapterId().IsMatch(id) ? id : null;

        private static bool IsMicrosoft(Dictionary<string, RegValue> driver) =>
            "Microsoft".Equals(driver.GetValueOrDefault("ProviderName")?.Data, StringComparison.OrdinalIgnoreCase);

        private static HashSet<string> AdaptersIn(RegistrySnapshot snapshot) => snapshot.Keys.Keys
            .Where(k => Parent(k) is var parent && (parent.Equals(AdapterSettings, StringComparison.OrdinalIgnoreCase) || parent.Equals(NetworkAdapterClass, StringComparison.OrdinalIgnoreCase)))
            .Select(LastPart)
            .Where(name => AdapterId().IsMatch(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        private static string LastPart(string key) => key[(key.LastIndexOf('\\') + 1)..];

        private bool NamesAdapterThatCameOrWent(string text) => adapters.Count > 0 && AdapterId().Matches(text).Any(m => adapters.Contains(m.Value));

        /// <summary>A key that came or went with its network adapter, or belongs to a device that another one replaced.</summary>
        public bool CameOrWent(string key) =>
            (Under(key, @"HKLM\SYSTEM\CurrentControlSet") && NamesAdapterThatCameOrWent(LastPart(key))) || IsReplaced(key);

        public bool IsReplaced(string key) => DeviceOf(key) is { } device && replaced.Contains(device);

        public string? DriverUpdated(string key) => DeviceOf(key) is { } device && updated.Contains(device)
            ? "its driver was updated since the checkpoint. Rollback leaves drivers and their settings alone"
            : null;

        /// <summary>
        /// What a service or device is bound to is the same, apart from the network adapters that came or went. The order
        /// doesn't count: Windows changes it by itself and doesn't use it.
        /// </summary>
        public bool SameBindings(string key, RegValue before, RegValue after)
        {
            if (!LinkageKey().IsMatch(key) || before.Kind != after.Kind || before.Kind is not ("MultiString" or "String"))
                return false;
            HashSet<string> Bound(RegValue value) => value.Data.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(b => !NamesAdapterThatCameOrWent(b)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Bound(before).SetEquals(Bound(after));
        }

        private static string? DeviceOf(string key) => DeviceKey().Match(key) is { Success: true } match ? match.Value : null;
    }

    /// <summary>
    /// What a driver package writes about itself. Writing it back would make Windows name a driver it doesn't use. One
    /// row tells that the driver was updated: its version.
    /// </summary>
    private static bool IsDriverFact(string key, string name, bool driverUpdated) =>
        DeviceInstance().IsMatch(key) && DriverFact().IsMatch(name) && !(driverUpdated && name.Equals("DriverVersion", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A feature switch that Windows Update sent: it carries the id of its rollout, and a new one with each change. A
    /// switch that a tool sets has none, and one that a tool changes keeps it. The switches that come with a Windows
    /// build hold their state and no more, and change only with the build.
    /// </summary>
    private static bool IsRollout(string key, Dictionary<string, RegValue>? before, Dictionary<string, RegValue>? after, bool sameBuild)
    {
        if (!FeatureOverride().IsMatch(key))
            return false;
        return before?.GetValueOrDefault("FlightId") != after?.GetValueOrDefault("FlightId") || (!sameBuild && FromBuild(before) && FromBuild(after));

        static bool FromBuild(Dictionary<string, RegValue>? feature) =>
            feature is null || (feature.Count == 2 && feature.ContainsKey("EnabledState") && feature.GetValueOrDefault("EnabledStateOptions")?.Data == "0");
    }

    /// <summary>Windows sets its installer to start by itself while an update waits for a restart, and back afterwards.</summary>
    private static bool IsInstallerWaiting(string key, string name, RegValue before, RegValue after) =>
        IsStart(name) && key.Equals(Services + "TrustedInstaller", StringComparison.OrdinalIgnoreCase)
        && DWordValue(before) is 2 or 3 && DWordValue(after) is 2 or 3;

    /// <summary>Where Defender reports to: the list comes with its updates. A script that turns it off leaves something else there.</summary>
    private static bool IsCloudAddressList(string key, string name, RegValue before, RegValue after) =>
        name.Equals("SpyNetReportingLocation", StringComparison.OrdinalIgnoreCase)
        && key.Equals(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Spynet", StringComparison.OrdinalIgnoreCase)
        && before.Kind == after.Kind && CloudAddresses().IsMatch(before.Data) && CloudAddresses().IsMatch(after.Data);

    /// <summary>
    /// Firewall rules that an app deleted and made again as it updated: the same rule under a new id. Defender does it
    /// for each platform, in the rules for Windows' own services. Returns the ids on both sides that pair up.
    /// </summary>
    private static HashSet<string> RulesMadeAgain(string key, Dictionary<string, RegValue> before, Dictionary<string, RegValue> after)
    {
        var paired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Under(key, Firewall + @"\RestrictedServices") && !(Under(key, Firewall) && key.EndsWith(@"\FirewallRules", StringComparison.OrdinalIgnoreCase)))
            return paired;

        var added = after.Where(v => !before.ContainsKey(v.Key))
            .OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
            .GroupBy(v => Unversioned(v.Value.Data), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<string>(g.Select(v => v.Key)), StringComparer.OrdinalIgnoreCase);
        foreach (var (id, rule) in before.Where(v => !after.ContainsKey(v.Key)))
        {
            if (added.TryGetValue(Unversioned(rule.Data), out var again) && again.TryDequeue(out var other))
            {
                paired.Add(id);
                paired.Add(other);
            }
        }

        return paired;
    }

    /// <summary>A text without what an update changes in it: a Store app's version, and the folder Defender runs from.</summary>
    private static string Unversioned(string text) => DefenderFolder().Replace(StoreVersion().Replace(text, ""),
        match => match.Value[1] == ':' && !match.Value.StartsWith(SystemDrive, StringComparison.OrdinalIgnoreCase) ? match.Value : "<Defender>");

    private static readonly string SystemDrive = Environment.SystemDirectory[..2];

    /// <summary>The same file of the same program or driver, in the folder of another version.</summary>
    private static bool DiffersInVersionOnly(string before, string after) =>
        !before.Equals(after, StringComparison.OrdinalIgnoreCase)
        && VersionFolder().Replace(before, "<version>").Equals(VersionFolder().Replace(after, "<version>"), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\{[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdapterId();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\CurrentControlSet\\Control\\Class\\\{[^\\]+\}\\[0-9]{4}(?=\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceKey();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\CurrentControlSet\\(Services\\[^\\]+|Control\\Class\\\{[^\\]+\}\\[0-9]{4})\\Linkage$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkageKey();

    [GeneratedRegex(@"^(DriverVersion|DriverDate|DriverDateData|DriverDesc|InfPath|InfSection|InfSectionExt|IncludedInfs|MatchingDeviceId|ProviderName)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DriverFact();

    [GeneratedRegex(@"^HKLM\\SYSTEM\\CurrentControlSet\\Control\\FeatureManagement\\Overrides\\[0-9]+\\[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FeatureOverride();

    /// <summary>Defender runs from Program Files until its first platform update, and then from a folder per version in ProgramData.</summary>
    [GeneratedRegex(@"(([a-z]:\\ProgramData|%ProgramData%|\\Device\\HarddiskVolume[0-9]+\\ProgramData)\\Microsoft\\Windows Defender\\Platform\\[0-9]+(\.[0-9]+){3}-[0-9]+|([a-z]:\\Program Files|%ProgramFiles%)\\Windows Defender)(?=\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DefenderFolder();

    [GeneratedRegex(@"^([A-Z]+:https://([a-z0-9-]+\.)+microsoft\.com/[^\0\s;|]*(\0|$))+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CloudAddresses();

    /// <summary>
    /// A folder named for a version (158.0.4370.61, app-1.0.9271, or VS Code's 69047191fc), or the hash at the end of a
    /// driver package's folder. Not a version of two numbers (Python's 3.11 and 3.12 are there side by side, and one of
    /// them was chosen), and not the address of another computer.
    /// </summary>
    [GeneratedRegex(@"(?<=\\)(?<!(^|[""' ,=;:(\t])\\\\)(app-|v)?[0-9]+(\.[0-9]+){2,4}(-[0-9]+)?(?=\\)|(?<=\\)[0-9a-f]{10}(?=\\)|(?<=\\FileRepository\\[^\\]+_)[0-9a-f]{16}(?=\\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionFolder();
}
