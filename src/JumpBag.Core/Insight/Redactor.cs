using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

/// <summary>
/// Hides personal details in output a person is about to post in public (jumpbag snapshot --redact): the names
/// of the PC, its accounts, networks and volumes, account IDs, IP and hardware addresses, emails and serial
/// numbers. The same thing gets the same placeholder throughout, so the report still makes sense. Best effort, and
/// opt-in: what the tools return to the agent is never masked. docs/insight.md lists what it covers.
/// </summary>
public sealed partial class Redactor
{
    private const string User = "user";
    private const string Computer = "computer";
    private const string Domain = "domain";
    private const string Address = "address";

    /// <summary>Profile folders and account domains that every PC has.</summary>
    private static readonly HashSet<string> SharedProfiles = new(StringComparer.OrdinalIgnoreCase) { "Public", "Default", "Default User", "All Users" };

    private static readonly HashSet<string> CommonDomains = new(StringComparer.OrdinalIgnoreCase) { "AzureAD", "MicrosoftAccount", "WORKGROUP", "NT AUTHORITY", "BUILTIN" };

    private readonly Dictionary<string, string> placeholders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> counts = [];
    private readonly List<(Regex Pattern, MatchEvaluator Replace)> names = [];

    /// <param name="otherProfiles">The profile folders of the PC's other accounts.</param>
    /// <param name="maker">The PC's brand and model: a user called "Lenovo" must not hide the laptop's maker.</param>
    public Redactor(string userName, string profilePath, string computerName, string? domainName = null, IEnumerable<string>? otherProfiles = null, string? maker = null)
    {
        var profiles = new[] { profilePath }.Concat(otherProfiles ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.TrimEnd('\\')).ToList();
        foreach (var name in profiles.Select(p => Path.GetFileName(p)).Where(n => !SharedProfiles.Contains(n)))
            Placeholder(User, name);

        // The account and its folder can have different names.
        if (!string.IsNullOrWhiteSpace(userName))
            placeholders[Key(User, userName)] = $"<{User}>";

        // Names that are known can hold spaces. One that isn't known ends at the first character a name rarely has.
        var known = string.Join('|', profiles.Select(p => Path.GetFileName(p)).Append(userName).Concat(SharedProfiles)
            .Where(n => !string.IsNullOrWhiteSpace(n)).OrderByDescending(n => n.Length).Select(Regex.Escape));
        const string inName = @"[^\\/\s""'<>|:*?;,\[\]()]";
        var account = $"(?:(?:{known})(?!{inName})|{inName}+)";

        Add($@"(?<=[\\/]Users[\\/]+){account}", m => SharedProfiles.Contains(m.Value) ? m.Value : Placeholder(User, m.Value));
        foreach (var path in profiles.Where(p => !"Users".Equals(Path.GetFileName(Path.GetDirectoryName(p)), StringComparison.OrdinalIgnoreCase)))
            Add($"{Regex.Escape(path)}(?!{inName})", _ => Path.Combine(Path.GetDirectoryName(path) ?? "", Placeholder(User, Path.GetFileName(path))));

        var domains = new[] { computerName, domainName }.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).OfType<string>().ToList();
        if (domains.Count > 0)
        {
            Add($@"(?<![\\\w])(?<domain>{string.Join('|', domains.Select(Regex.Escape))})\\(?<name>{account})", m =>
                $@"{DomainName(m.Groups["domain"].Value, computerName)}\{Placeholder(User, m.Groups["name"].Value)}");
        }

        foreach (var domain in domains.Where(d => !CommonDomains.Contains(d)))
            AddWord(domain, DomainName(domain, computerName));
        if (!string.IsNullOrWhiteSpace(userName) && maker?.Contains(userName, StringComparison.OrdinalIgnoreCase) != true)
            AddWord(userName, $"<{User}>");
    }

    private static string DomainName(string domain, string computerName) =>
        domain.Equals(computerName, StringComparison.OrdinalIgnoreCase) ? $"<{Computer}>" : CommonDomains.Contains(domain) ? domain : $"<{Domain}>";

    public static Redactor ForCurrentUser() => new(
        Environment.UserName,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.MachineName,
        Environment.UserDomainName,
        Profiles(),
        $"{Reg.Str(RegistryHive.LocalMachine, Bios, "SystemManufacturer")} {Reg.Str(RegistryHive.LocalMachine, Bios, "SystemFamily")}");

    private const string Bios = @"HARDWARE\DESCRIPTION\System\BIOS";

    /// <summary>The profile folder of every account that has signed in to this PC.</summary>
    private static List<string> Profiles()
    {
        using var list = Reg.Open(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        var profiles = new List<string>();
        foreach (var sid in list?.GetSubKeyNames().Where(s => AccountId().IsMatch(s)) ?? [])
        {
            if (Reg.Str(RegistryHive.LocalMachine, $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", "ProfileImagePath") is { } path)
                profiles.Add(Environment.ExpandEnvironmentVariables(path));
        }

        return profiles;
    }

    /// <summary>"&lt;kind&gt;" for the first thing of its kind, "&lt;kind 2&gt;" for the next, and the same one each time it comes back.</summary>
    private string Placeholder(string kind, string value)
    {
        if (!placeholders.TryGetValue(Key(kind, value), out var placeholder))
        {
            var number = counts[kind] = counts.GetValueOrDefault(kind) + 1;
            placeholders[Key(kind, value)] = placeholder = number == 1 ? $"<{kind}>" : $"<{kind} {number}>";
        }

        return placeholder;
    }

    private static string Key(string kind, string value) => $"{kind}|{value}";

    public string Apply(string text) => Apply(text, version: false);

    private string Apply(string text, bool version)
    {
        text = EmailPattern().Replace(text, m => Placeholder("email", m.Value));
        text = SeparatedAddress().Replace(text, m => HardwarePlaceholder(m.Value));
        text = BluetoothDeviceAddress().Replace(text, m => HardwarePlaceholder(m.Value));
        text = OwnAddresses()?.Replace(text, m => HardwarePlaceholder(m.Value)) ?? text;
        text = AccountId().Replace(text, m => Placeholder("sid", m.Value));
        if (!version)
            text = Ipv6().Replace(Ipv4().Replace(text, m => IpPlaceholder(m.Value)), m => IpPlaceholder(m.Value));
        foreach (var (pattern, replace) in names)
            text = pattern.Replace(text, replace);
        return text;
    }

    private string HardwarePlaceholder(string value) =>
        Placeholder(Address, value.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal));

    /// <summary>Public DNS servers that many people use: they say nothing about who does.</summary>
    private static readonly HashSet<IPAddress> KnownServers =
    [
        .. new[]
        {
            "1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4", "9.9.9.9", "149.112.112.112", "208.67.222.222", "208.67.220.220", "94.140.14.14", "94.140.15.15",
            "4.2.2.1", "4.2.2.2", "4.2.2.3", "4.2.2.4", "4.2.2.5", "4.2.2.6",
            "2606:4700:4700::1111", "2606:4700:4700::1001", "2001:4860:4860::8888", "2001:4860:4860::8844", "2620:fe::fe", "2620:fe::9",
        }.Select(IPAddress.Parse),
    ];

    /// <summary>Says what kind of address it was, because that's what explains a network. Addresses that every PC has stay.</summary>
    private string IpPlaceholder(string text)
    {
        if (!IPAddress.TryParse(text, out var ip))
            return text; // a time, or a version with a number over 255

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            ip = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : new IPAddress(ip.GetAddressBytes()); // without the adapter's number
        if (KnownServers.Contains(ip) || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return text;

        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 16)
        {
            return ip.IsIPv6Multicast || ip.IsIPv6SiteLocal ? text
                : Placeholder(ip.IsIPv6LinkLocal ? "link-local ip" : ip.IsIPv6UniqueLocal ? "private ip" : "public ip", ip.ToString());
        }

        return bytes switch
        {
            [0, ..] or [>= 224, ..] => text, // masks, multicast and broadcast
            [169, 254, ..] => Placeholder("link-local ip", ip.ToString()),
            [10, ..] or [192, 168, ..] or [172, >= 16 and < 32, ..] or [100, >= 64 and < 128, ..] => Placeholder("private ip", ip.ToString()),
            _ => Placeholder("public ip", ip.ToString()),
        };
    }

    /// <summary>
    /// Properties whose whole value identifies this PC, its network or its owner, whatever it looks like: serial
    /// numbers, Wi-Fi network names and access point addresses, adapter and Bluetooth addresses, account emails.
    /// </summary>
    private static readonly Dictionary<string, string> MaskedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["serialNumber"] = "serial",
        ["uuid"] = "serial",
        ["identifyingNumber"] = "serial",
        ["ssid"] = "network",
        ["networkName"] = "network",
        ["bssid"] = Address,
        ["macAddress"] = Address,
        ["address"] = Address,
        ["email"] = "email",
    };

    /// <summary>Replaces every string value in a JSON tree in place, and the whole value of the identifying properties.</summary>
    public void Apply(JsonNode? node) => Apply(node, "");

    private void Apply(JsonNode? node, string list)
    {
        switch (node)
        {
            case JsonObject obj:
                // An app's name often holds its version, which can look like an address.
                var ownVersion = obj["version"] is JsonValue v && v.TryGetValue<string>(out var known) ? known : "";
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text))
                        obj[key] = Property(list, key, text, ownVersion);
                    else
                        Apply(obj[key], key);
                }

                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text))
                        array[i] = Apply(text);
                    else
                        Apply(array[i], list);
                }

                break;
        }
    }

    private string Property(string list, string name, string text, string ownVersion)
    {
        if (MaskedProperties.TryGetValue(name, out var kind))
            return kind == Address ? IPAddress.TryParse(text, out _) ? Apply(text) : HardwarePlaceholder(text) : Placeholder(kind, text);
        if (list.Equals("volumes", StringComparison.OrdinalIgnoreCase) && name.Equals("label", StringComparison.OrdinalIgnoreCase))
            return Placeholder("volume", text);

        // People name their VPNs and adapters. A VPN that Windows itself makes repeats the name as its description.
        if (list.Equals("networkAdapters", StringComparison.OrdinalIgnoreCase)
            && ((name.Equals("name", StringComparison.OrdinalIgnoreCase) && !WindowsAdapterName().IsMatch(text)) || placeholders.ContainsKey(Key("adapter", text))))
            return Placeholder("adapter", text);

        return Apply(text, version: name.Contains("version", StringComparison.OrdinalIgnoreCase) || (ownVersion.Length > 0 && text.Contains(ownVersion, StringComparison.Ordinal)));
    }

    private void Add(string pattern, MatchEvaluator replace) =>
        names.Add((new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), replace));

    private void AddWord(string word, string replacement)
    {
        // Very short names would match inside ordinary text, so they're only hidden as the name of a PC on the network.
        var escaped = Regex.Escape(word);
        Add(word.Length < 4 ? $@"(?<=\\\\){escaped}(?=\\|$)" : $@"(?<![\p{{L}}\p{{N}}]){escaped}(?![\p{{L}}\p{{N}}])", _ => replacement);
    }

    private static Regex? ownAddresses;

    /// <summary>This PC's adapter and Bluetooth radio addresses in any form (AA-BB-.., AA:BB:.., AABB..), read once.</summary>
    private static Regex? OwnAddresses() => ownAddresses ??= AddressPattern(AdapterAddresses());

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

    private static List<byte[]> AdapterAddresses()
    {
        var addresses = new List<byte[]>();
        try
        {
            addresses.AddRange(NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetPhysicalAddress().GetAddressBytes()));
        }
        catch (NetworkInformationException)
        {
            // no adapters to read
        }

        try
        {
            using var radios = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\SWD\RADIO");
            foreach (var name in radios?.GetSubKeyNames() ?? [])
            {
                if (RadioName().Match(name) is { Success: true } match)
                    addresses.Add(Convert.FromHexString(match.Groups[1].Value));
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // no radios to read
        }

        return addresses;
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\b([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SeparatedAddress();

    [GeneratedRegex(@"(?<=(BLUETOOTH_|\bDEV_|&0&|_REV&[0-9A-F]{4}_|\}_))[0-9A-F]{12}(?![0-9A-F])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BluetoothDeviceAddress();

    /// <summary>The ID of a person's account or group: local, domain or Entra. Windows' own, such as S-1-5-18, are the same on every PC.</summary>
    [GeneratedRegex(@"S-1-(5-21|12-1)(-[0-9]+)+", RegexOptions.CultureInvariant)]
    private static partial Regex AccountId();

    /// <summary>Four numbers are a version after the word or a "v", or as a folder's name.</summary>
    [GeneratedRegex(@"(?<![\d.]|\bversion[:= ]{0,2}|\bv|[^\\]\\)[0-9]{1,3}(\.[0-9]{1,3}){3}(?!\.?[0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"(?<![\w:.])([0-9A-F]{0,4}:){2,7}([0-9A-F]{1,4}|[0-9]{1,3}(\.[0-9]{1,3}){3})?(%[0-9A-Z]+)?(?![\w:])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6();

    /// <summary>The names that Windows gives to adapters. In other languages some differ, and are hidden.</summary>
    [GeneratedRegex(@"^(Wi-Fi|WLAN|Ethernet|Local Area Connection\*?|Bluetooth Network Connection|vEthernet \((Default Switch|WSL.*|nat)\))( [0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsAdapterName();

    [GeneratedRegex(@"^BLUETOOTH_([0-9A-F]{12})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RadioName();
}
