using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace JumpBag.Core.Safety;

/// <summary>
/// What no JumpBag tool returns, in one place for every reader: secrets (passwords, tokens, keys, environment
/// variables), Wi-Fi network names, hardware addresses and serial numbers, and the lists of files and commands a
/// person used. Readers ask here before returning a key, a property or a value. Like the safety rules, changing
/// this needs a maintainer vote (see docs/SAFETY.md).
/// </summary>
public static partial class NeverCollect
{
    /// <summary>The note a hidden value carries in place of its data.</summary>
    public const string HiddenValue = "(not shown: may hold a secret, a Wi-Fi name or something that identifies this PC)";

    /// <summary>
    /// Registry keys never read, at or under these paths. HKCU patterns also apply under every HKU\&lt;account&gt;;
    /// control sets are matched as CurrentControlSet and the 32-bit view as the 64-bit one.
    /// </summary>
    private static readonly (RegistryHive Hive, Regex Path, string Why)[] RefusedKeys =
    [
        (RegistryHive.LocalMachine, Key(@"SAM"), "the SAM hive holds account password hashes"),
        (RegistryHive.LocalMachine, Key(@"SECURITY"), "the SECURITY hive holds system secrets"),
        (RegistryHive.LocalMachine, Key(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList"), "it holds the names of Wi-Fi networks this PC joined, which JumpBag never collects"),
        (RegistryHive.LocalMachine, Key(@"SOFTWARE\Microsoft\WlanSvc"), "it holds Wi-Fi profiles"),
        (RegistryHive.LocalMachine, Key(@"SOFTWARE\Policies\Microsoft\Windows\WiFi"), "it holds Wi-Fi network names"),
        (RegistryHive.LocalMachine, Key(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"), "environment variables hold tokens and passwords"),
        (RegistryHive.LocalMachine, Key(@"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters"), "it holds Bluetooth device addresses, names and pairing keys"),
        (RegistryHive.CurrentUser, Key(@"Environment"), "environment variables hold tokens and passwords"),
        (RegistryHive.CurrentUser, Key(@"Volatile Environment"), "it holds the signed-in account's names and paths"),
        (RegistryHive.CurrentUser, Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer\(RecentDocs|RunMRU|TypedPaths|WordWheelQuery|ComDlg32|UserAssist)"), "it lists files, searches and commands this person used"),
    ];

    private static Regex Key(string path) =>
        new("^" + Regex.Escape(path).Replace(@"\(", "(", StringComparison.Ordinal).Replace(@"\)", ")", StringComparison.Ordinal).Replace(@"\|", "|", StringComparison.Ordinal) + @"(\\|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// A registry path as the registry itself opens it: empty segments dropped (.NET collapses "\\"), each segment
    /// trimmed. Readers open this normalized path, so what is checked is what is read.
    /// </summary>
    public static string NormalizeRegistryPath(string subPath) =>
        string.Join('\\', subPath.Replace('/', '\\').Split('\\').Select(s => s.Trim()).Where(s => s.Length > 0));

    /// <summary>Why this registry key isn't read, or null when it may be.</summary>
    public static string? WhyRegistryKeyRefused(RegistryHive hive, string subPath)
    {
        var path = NormalizeRegistryPath(subPath);
        path = Wow6432().Replace(path, "$1").TrimEnd('\\');
        path = ControlSet().Replace(path, @"SYSTEM\CurrentControlSet");

        var asUser = hive switch
        {
            RegistryHive.CurrentUser => path,
            // HKU\<account>\X is that account's HKCU\X.
            RegistryHive.Users when path.IndexOf('\\') is > 0 and var slash => path[(slash + 1)..],
            _ => null,
        };

        foreach (var (refusedHive, pattern, why) in RefusedKeys)
        {
            var target = refusedHive == RegistryHive.CurrentUser ? asUser : hive == refusedHive ? path : null;
            if (target is not null && pattern.IsMatch(target))
                return $"Not read: {why}.";
        }

        return null;
    }

    /// <summary>
    /// Event providers whose events name Wi-Fi networks (SSID, profile name, network name) or the account a network
    /// sign-in (802.1X) used. Their messages are rebuilt from the event's data without those fields, wherever the
    /// event is read.
    /// </summary>
    public static bool IsNetworkEventProvider(string? provider) =>
        provider is not null && (provider.Contains("WLAN-AutoConfig", StringComparison.OrdinalIgnoreCase)
            || provider.Contains("Wired-AutoConfig", StringComparison.OrdinalIgnoreCase)
            || provider.Contains("OneX", StringComparison.OrdinalIgnoreCase)
            || provider.Contains("NetworkProfile", StringComparison.OrdinalIgnoreCase)
            || provider.Contains("WiFiNetworkManager", StringComparison.OrdinalIgnoreCase)
            || provider.Contains("NlaSvc", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// An event data field that names a network, identifies a device or names a network sign-in's account: left out
    /// of a rebuilt message.
    /// </summary>
    public static bool IsHiddenEventField(string name) => IsHiddenName(name) || HiddenEventFields().IsMatch(name);

    /// <summary>
    /// An event data field, from any provider, whose value is removed from the event's message wherever it appears:
    /// named like a secret, a Wi-Fi name or a hardware address (DHCP's NetworkHintString, NetworkHint and HWAddress,
    /// Bluetooth's BtAddress, Group Policy's NetworkName). A field that only gives such a value's length, count or
    /// type isn't one: its number would be removed from everywhere in the text.
    /// </summary>
    public static bool IsHiddenEventValue(string name) => IsHiddenName(name) && !SizeOrKind().IsMatch(name);

    /// <summary>
    /// The text with each value removed wherever it appears, in any letter case, longest first. Values shorter than
    /// three characters are left alone: they'd match inside ordinary words and numbers.
    /// </summary>
    public static string RemoveValues(string text, IEnumerable<string> values)
    {
        foreach (var value in values.Select(v => v.Trim()).Where(v => v.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(v => v.Length))
            text = text.Replace(value, "(not shown)", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    /// <summary>
    /// Any event message, from any provider: lines that label a Wi-Fi name or a hardware address keep their label
    /// without the value, hardware addresses written with separators and this PC's own adapter addresses in any form
    /// are replaced, and so are token-like strings.
    /// </summary>
    public static string RedactMessage(string text)
    {
        text = LabelledLine().Replace(text, "${label}: (not shown)");
        text = InlineHardwareAddress().Replace(text, "(hardware address)");
        text = ScrubAddresses(text);
        return InlineToken().Replace(text, "(not shown)");
    }

    /// <summary>
    /// Hardware addresses inside longer text, which a whole-value check can't see: Bluetooth addresses in device IDs
    /// (the radio's SWD\RADIO\BLUETOOTH_&lt;address&gt;, BTHLE\DEV_&lt;address&gt;, BTHENUM\...&amp;0&amp;&lt;address&gt;_C00000000,
    /// BTHLEDEVICE\..._&lt;address&gt;\) and this PC's own adapter addresses in any form, also where a GUID ends in
    /// one. The query tools apply it to every value, name and path, and the JSON layer to everything every tool returns.
    /// </summary>
    public static string ScrubAddresses(string text)
    {
        text = BluetoothDeviceAddress().Replace(text, "(hardware address)");
        return OwnHardwareAddresses() is { } own ? own.Replace(text, "(hardware address)") : text;
    }

    [GeneratedRegex(@"(?<=(BLUETOOTH_|\bDEV_|&0&|_REV&[0-9A-F]{4}_|\}_))[0-9A-F]{12}(?![0-9A-F])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BluetoothDeviceAddress();

    private sealed record AddressCache(DateTime At, Regex? Pattern);

    private static AddressCache? addressCache;

    /// <summary>
    /// This PC's adapter addresses in any form: AA-BB-.., AA:BB:.., AABB.., 0xAABB.., and as the last part of a GUID
    /// or device ID, where some events carry them. Read again every few minutes, since adapters come and go.
    /// </summary>
    internal static Regex? OwnHardwareAddresses()
    {
        var cache = Volatile.Read(ref addressCache);
        if (cache is null || DateTime.UtcNow - cache.At > TimeSpan.FromMinutes(5))
        {
            cache = new AddressCache(DateTime.UtcNow, AddressPattern(AdapterAddresses()));
            Volatile.Write(ref addressCache, cache);
        }

        return cache.Pattern;
    }

    /// <summary>A pattern for these 6-byte addresses, with or without separators, never part of a longer hex run.</summary>
    internal static Regex? AddressPattern(IEnumerable<byte[]> addresses)
    {
        var alternatives = addresses
            .Where(a => a.Length == 6 && a.Any(b => b != 0) && a.Any(b => b != 0xFF))
            .Select(a => string.Join("[:-]?", a.Select(b => b.ToString("X2", CultureInfo.InvariantCulture))))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return alternatives.Count == 0
            ? null
            : new Regex($"(?<![0-9A-Fa-f])({string.Join('|', alternatives)})(?![0-9A-Fa-f])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// This PC's addresses: every network adapter's, and every Bluetooth radio's. The radio's comes from its device ID,
    /// not from the Bluetooth network adapter that also carries it, since that adapter may be removed or never
    /// installed while device container IDs still end in the radio's address.
    /// </summary>
    private static List<byte[]> AdapterAddresses()
    {
        var addresses = new List<byte[]>();
        try
        {
            addresses.AddRange(NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetPhysicalAddress().GetAddressBytes()));
        }
        catch (NetworkInformationException)
        {
            // no adapters to read; the radios still are
        }

        addresses.AddRange(BluetoothRadioAddresses());
        return addresses;
    }

    /// <summary>The Bluetooth radios' addresses, from their device IDs' keys (Enum\SWD\RADIO\BLUETOOTH_&lt;address&gt;).</summary>
    internal static List<byte[]> BluetoothRadioAddresses()
    {
        try
        {
            using var radios = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\SWD\RADIO");
            return [.. (radios?.GetSubKeyNames() ?? []).Select(RadioAddress).OfType<byte[]>()];
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return [];
        }
    }

    /// <summary>The address in a radio's device ID part (BLUETOOTH_0A1B2C3D4E5F); null for anything else.</summary>
    internal static byte[]? RadioAddress(string name) =>
        RadioName().Match(name) is { Success: true } match ? Convert.FromHexString(match.Groups[1].Value) : null;

    [GeneratedRegex(@"^BLUETOOTH_([0-9A-F]{12})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RadioName();

    // Identity, User and Domain: the account an 802.1X (enterprise Wi-Fi or wired) sign-in used.
    [GeneratedRegex(@"(Profile|Mac$|Mac[A-Z]|Name$|Description$|Peer|Identity|^User$|^Domain$)", RegexOptions.CultureInvariant)]
    private static partial Regex HiddenEventFields();

    [GeneratedRegex(@"(Len|Length|Count|Size|Type)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SizeOrKind();

    [GeneratedRegex(@"(?im)^[ \t]*(?<label>SSID|BSSID|Profile ?Name|Network ?Name|Network|Description|(Peer|Local) ?MAC ?Address|MAC ?Address)[ \t]*:[ \t]*[^\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex LabelledLine();

    [GeneratedRegex(@"\b([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex InlineHardwareAddress();

    [GeneratedRegex(@"\b(sk-|sk_live_|ghp_|gho_|ghs_|github_pat_|glpat-|xox[abprs]-|AKIA|AIza|eyJ)[A-Za-z0-9_\-.]{16,}", RegexOptions.CultureInvariant)]
    private static partial Regex InlineToken();

    /// <summary>A registry value or CIM property whose name says it holds a secret, a Wi-Fi name or an identifier.</summary>
    public static bool IsHiddenName(string name) => HiddenNames().IsMatch(name);

    /// <summary>Text that is itself a secret or an identifier whatever it's called: a hardware address or a well-known token format.</summary>
    public static bool IsHiddenText(string text)
    {
        var t = text.Trim();
        return HardwareAddress().IsMatch(t) || TokenLike().IsMatch(t);
    }

    // MacAddr, Mac, HWAddress, BtAddr: hardware addresses as event fields name them (MacAddr, LocalMac, PeerMac,
    // SwitchMAC, HWAddress, BtAddress). "Mac" counts alone or as a word at the end of a name, not inside one
    // (Hmac, UseHMAC are about message authentication): LocalMac, SwitchMAC, local_mac, and all-caps LOCALMAC, except
    // the codes HMAC, CMAC and GMAC. LinkLayerAddress: a neighbor's (the router's) address in MSFT_NetNeighbor.
    // ProfileName, NetworkName: a Wi-Fi network's name (WLAN, Group Policy).
    [GeneratedRegex(@"(MACAddress|MacAddr|^mac$|(?-i:(?<=[a-z0-9_])(Mac|MAC)$)|(?-i:_mac$)|(?-i:^(?![A-Z0-9_]*[HCG]MAC$)[A-Z0-9_]{2,}MAC$)|HWAddress|HardwareAddress|BtAddr|LinkLayerAddress|PermanentAddress|NetworkAddress|BSSID|SSID|NetworkHint|ProfileName|NetworkName|Serial|UUID|IdentifyingNumber|ProcessorId|ProductKey|RecoveryKey|Passw(or)?d|Pwd|Secret|Token|Credential|Api[_-]?Key|Access[_-]?Key|Private[_-]?Key|ConnectionString|CommandLine|VariableValue|SID$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HiddenNames();

    /// <summary>A MAC address, written with or without separators (as an adapter's NetworkAddress override is).</summary>
    [GeneratedRegex(@"^([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}$|^[0-9A-Fa-f]{12}$", RegexOptions.CultureInvariant)]
    public static partial Regex HardwareAddress();

    [GeneratedRegex(@"\b(sk-|sk_live_|ghp_|gho_|ghs_|github_pat_|glpat-|xox[abprs]-|AKIA|AIza|eyJ)[A-Za-z0-9_\-.]{16,}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenLike();

    [GeneratedRegex(@"(^|\\)WOW6432Node(\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Wow6432();

    [GeneratedRegex(@"^SYSTEM\\ControlSet\d{3}(?=\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ControlSet();
}
