using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace JumpBag.Core.Insight;

/// <summary>
/// Masks personal details before anything leaves the machine or reaches the model:
/// the user name and profile path, the computer name, and email addresses.
/// Serial numbers, MAC addresses and Wi-Fi network names are never collected in the first place; as a last line,
/// addresses inside longer strings (Bluetooth device IDs, this PC's adapters) are replaced here too.
/// </summary>
public sealed partial class Redactor
{
    public const string UserToken = "<user>";
    public const string ComputerToken = "<computer>";
    public const string EmailToken = "<email>";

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

        // Collectors leave hardware addresses out, but an address inside a longer string (a device ID, a GUID made
        // from an adapter's address) can still reach a tool's output: this catches it for every tool.
        return JumpBag.Core.Safety.NeverCollect.ScrubAddresses(text);
    }

    /// <summary>Replaces every string value in a JSON tree in place.</summary>
    public void Apply(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text))
                        obj[key] = Apply(text);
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

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailPattern();
}
