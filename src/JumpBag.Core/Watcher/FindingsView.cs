using System.Globalization;
using System.Text;
using System.Text.Json;

namespace JumpBag.Core.Watcher;

/// <summary>
/// What the tray shows: which findings are new to this user, how bad the worst new one is, and the text
/// handed to Claude. Pure functions over the service's findings, so they're tested without a desktop.
/// </summary>
public static class FindingsView
{
    /// <summary>ok when nothing new, else the worst new finding's severity.</summary>
    public static string State(IEnumerable<Finding> findings, IReadOnlySet<string> seen)
    {
        var unseen = Unseen(findings, seen).ToList();
        return unseen.Count == 0 ? "ok"
            : unseen.Any(f => f.Severity == "critical") ? "critical"
            : unseen.Any(f => f.Severity == "warning") ? "warning"
            : "info";
    }

    /// <summary>Findings this user hasn't marked as seen, newest first.</summary>
    public static IEnumerable<Finding> Unseen(IEnumerable<Finding> findings, IReadOnlySet<string> seen) =>
        findings.Where(f => !seen.Contains(f.Key)).OrderByDescending(f => f.Time);

    /// <summary>A one-line summary for the tray tooltip (Windows cuts tooltips at 127 characters).</summary>
    public static string Tooltip(IEnumerable<Finding> findings, IReadOnlySet<string> seen, bool serviceInstalled)
    {
        if (!serviceInstalled)
            return "JumpBag watcher: the service isn't installed";
        var unseen = Unseen(findings, seen).ToList();
        var text = unseen.Count switch
        {
            0 => "JumpBag watcher: nothing new",
            1 => $"JumpBag watcher: {unseen[0].Title}",
            _ => $"JumpBag watcher: {unseen.Count} new findings",
        };
        return text.Length > 127 ? text[..124] + "..." : text;
    }

    /// <summary>A prompt that gives Claude the finding and asks for the next step.</summary>
    public static string PromptFor(Finding finding)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"The Windows watcher on my PC reported this ({finding.Severity}, {finding.Time.ToLocalTime():yyyy-MM-dd HH:mm}):");
        text.AppendLine();
        text.AppendLine(finding.Title);
        text.AppendLine(finding.Explanation);
        if (finding.Evidence.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Evidence:");
            foreach (var line in finding.Evidence)
                text.AppendLine(CultureInfo.InvariantCulture, $"- {line}");
        }

        if (finding.Next is { Length: > 0 } next)
        {
            text.AppendLine();
            text.AppendLine(CultureInfo.InvariantCulture, $"Suggested next: {next}");
        }

        text.AppendLine();
        text.Append("Look into it with the agent tools and tell me whether I need to do anything.");
        return text.ToString();
    }

    /// <summary>The keys this user has seen, kept in %LOCALAPPDATA%\JumpBag\tray-seen.json.</summary>
    public static HashSet<string> LoadSeen(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    /// <summary>Saves the seen keys that still match a finding, so the file doesn't grow forever.</summary>
    public static void SaveSeen(string path, IEnumerable<string> seen, IEnumerable<Finding> findings)
    {
        var current = findings.Select(f => f.Key).ToHashSet();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(seen.Where(current.Contains).ToList()));
    }
}
