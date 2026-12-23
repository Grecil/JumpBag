using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace JumpBag.Core.Checkup;

public sealed record UpdateReport(string Version, List<string> Findings, List<string> Notes);

/// <summary>
/// Whether GitHub has a newer JumpBag than this one. The request carries only the program's name; GitHub sees the
/// address it comes from, as with any web request. Nothing is downloaded or installed.
/// </summary>
public static class UpdateCheck
{
    private const string Releases = "https://api.github.com/repos/Grecil/JumpBag/releases?per_page=20";

    public static UpdateReport Collect()
    {
        var version = (typeof(UpdateCheck).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("JumpBag");
            using var response = client.Send(new HttpRequestMessage(HttpMethod.Get, Releases));
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(response.Content.ReadAsStream());
            return new(version, Newer(reader.ReadToEnd(), version) is { } newer
                ? [$"JumpBag {newer} is out, and this PC has {version}. Get it from https://github.com/Grecil/JumpBag/releases, unzip it and run 'jumpbag.exe setup' from its folder. Undo and settings are kept, but read its release notes first."]
                : [], []);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            var why = ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex is OperationCanceledException ? "no answer in time" : "no usable answer";
            return new(version, [], [$"The list of newer versions couldn't be read from GitHub ({why})."]);
        }
    }

    /// <summary>The newest release above <paramref name="current"/>, or null. Only a beta is told about other betas.</summary>
    internal static string? Newer(string releasesJson, string current)
    {
        using var releases = JsonDocument.Parse(releasesJson);
        return releases.RootElement.EnumerateArray()
            .Select(r => r.GetProperty("tag_name").GetString()?.TrimStart('v') ?? "")
            .Where(v => TryParse(v, out _, out var label) && (label.Length == 0 || current.Contains('-', StringComparison.Ordinal)))
            .Append(current)
            .MaxBy(v => v, Comparer<string>.Create(Compare)) is { } newest && Compare(newest, current) > 0 ? newest : null;
    }

    /// <summary>Semantic versioning's order: beta.10 is after beta.9, and 1.0.0 after 1.0.0-beta.</summary>
    internal static int Compare(string a, string b)
    {
        if (!TryParse(a, out var numbers, out var label) || !TryParse(b, out var otherNumbers, out var otherLabel))
            return 0;
        if (numbers.CompareTo(otherNumbers) is not 0 and var byNumber)
            return byNumber;
        if (label.Length == 0 || otherLabel.Length == 0)
            return otherLabel.Length.CompareTo(label.Length);
        return string.Compare(label, otherLabel, CultureInfo.InvariantCulture, CompareOptions.NumericOrdering);
    }

    private static bool TryParse(string version, [NotNullWhen(true)] out Version? numbers, out string label)
    {
        var parts = version.Split('-', 2);
        label = parts.Length > 1 ? parts[1] : "";
        return Version.TryParse(parts[0], out numbers) && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
    }
}
