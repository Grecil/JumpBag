using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

/// <summary>
/// Masks personal details in output a person is about to post in public (jumpbag snapshot --redact): the user
/// name and profile path, the computer name, email addresses and this PC's hardware addresses. Best effort, and
/// opt-in: what the tools return to the agent is never masked.
/// </summary>
public sealed partial class Redactor
{
    public const string UserToken = "<user>";
    public const string ComputerToken = "<computer>";
    public const string EmailToken = "<email>";
    public const string AddressToken = "<address>";

    private readonly List<(Regex Pattern, string Replacement)> rules = [];

    public Redactor(string userName, string profilePath, string computerName, string? domainName = null)
    {
        // The user name is only masked where it appears as an identity: in the profile path and in
        // DOMAIN\user form. Masking it as a bare word would also hit real words; a user named "Lenovo"
        // would hide the laptop's manufacturer.
        if (!string.IsNullOrWhiteSpace(profilePath))
        {
            var profileRoot = Path.GetDirectoryName(profilePath) ?? "";
            AddLiteral(profilePath, Path.Combine(profileRoot, UserToken));
            AddLiteral(profilePath.Replace('\\', '/'), Path.Combine(profileRoot, UserToken).Replace('\\', '/'));
        }

        if (!string.IsNullOrWhiteSpace(userName))
        {
            foreach (var domain in new[] { computerName, domainName }.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase))
                AddLiteral($@"{domain}\{userName}", $@"{ComputerToken}\{UserToken}");
        }

        AddWord(computerName, ComputerToken);
        rules.Add((EmailPattern(), EmailToken));
    }

    public static Redactor ForCurrentUser { get; } = new(
        Environment.UserName,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.MachineName,
        Environment.UserDomainName);

    public string Apply(string text)
    {
        foreach (var (pattern, replacement) in rules)
            text = pattern.Replace(text, replacement);

        text = SeparatedAddress().Replace(text, AddressToken);
        text = BluetoothDeviceAddress().Replace(text, AddressToken);
        return OwnAddresses() is { } own ? own.Replace(text, AddressToken) : text;
    }

    /// <summary>
    /// Properties whose whole value identifies this PC, its network or its owner, whatever it looks like: serial
    /// numbers, Wi-Fi network names and access point addresses, adapter and Bluetooth addresses, account emails.
    /// </summary>
    private static readonly Dictionary<string, string> MaskedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["serialNumber"] = "<serial>",
        ["uuid"] = "<serial>",
        ["identifyingNumber"] = "<serial>",
        ["ssid"] = "<network>",
        ["networkName"] = "<network>",
        ["bssid"] = AddressToken,
        ["macAddress"] = AddressToken,
        ["address"] = AddressToken,
        ["email"] = EmailToken,
    };

    /// <summary>Replaces every string value in a JSON tree in place, and the whole value of the identifying properties.</summary>
    public void Apply(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text))
                        obj[key] = MaskedProperties.TryGetValue(key, out var token) ? token : Apply(text);
                    else
                        Apply(obj[key]);
                }

                break;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var text))
                        array[i] = Apply(text);
                    else
                        Apply(array[i]);
                }

                break;
        }
    }

    private void AddLiteral(string literal, string replacement) =>
        rules.Add((new Regex(Regex.Escape(literal), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), replacement));

    private void AddWord(string? word, string replacement)
    {
        // Very short names would match inside ordinary words, so they are left alone.
        if (string.IsNullOrWhiteSpace(word) || word.Length < 4)
            return;

        var pattern = $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])";
        rules.Add((new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), replacement));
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

    [GeneratedRegex(@"^BLUETOOTH_([0-9A-F]{12})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RadioName();
}
