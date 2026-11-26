using System.Text.RegularExpressions;
using JumpBag.Core.Packs;

namespace JumpBag.Core.Watcher;

/// <summary>Which events a rule listens to: one event log, optionally one provider, and event ids.</summary>
public sealed class RuleEvents
{
    public string Log { get; set; } = "";
    public string? Provider { get; set; }
    public List<int> Ids { get; set; } = [];

    /// <summary>For events rules: how many matching events within the window raise a finding.</summary>
    public int Count { get; set; } = 1;

    public int WithinHours { get; set; } = 24;

    /// <summary>Events whose message contains any of these words don't count (for known harmless cases).</summary>
    public List<string> UnlessMessage { get; set; } = [];
}

/// <summary>Settings of a boot_regression rule.</summary>
public sealed class RuleBoot
{
    /// <summary>How many earlier boots make up the usual boot time (their median).</summary>
    public int BaselineBoots { get; set; } = 10;

    /// <summary>A boot this many times slower than usual is a regression...</summary>
    public double Factor { get; set; } = 1.5;

    /// <summary>...and only when it is also at least this many seconds slower, so short boots don't flap.</summary>
    public double MinExtraSeconds { get; set; } = 30;
}

/// <summary>
/// A watcher rule from a pack's rules folder. events: enough matching events in a window raise a finding.
/// boot_regression: a boot much slower than usual raises a finding explained by what slowed it and what
/// changed since the boot before. change: matching events are only recorded, as the "what changed" that
/// explains later findings. Rules never change anything; they describe.
/// </summary>
public sealed partial class WatchRule
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "events";
    public string Severity { get; set; } = "warning";
    public RuleEvents? When { get; set; }
    public RuleBoot? Boot { get; set; }

    /// <summary>Plain words for the finding. {count}, {window}, {last} and {provider} are filled in.</summary>
    public string? Explain { get; set; }

    /// <summary>What to look at or run next: a tool, skill or action.</summary>
    public string? Next { get; set; }

    /// <summary>The pack the rule came from (set when loaded).</summary>
    [YamlDotNet.Serialization.YamlIgnore]
    public string Pack { get; set; } = "";

    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal) { "events", "boot_regression", "change" };
    public static readonly IReadOnlySet<string> Severities = new HashSet<string>(StringComparer.Ordinal) { "info", "warning", "critical" };

    /// <summary>Diagnostics-Performance: 100 is a boot's timing, 101-110 what slowed it.</summary>
    public const string BootLog = "Microsoft-Windows-Diagnostics-Performance/Operational";

    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)+$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9 ./_-]{1,128}$")]
    private static partial Regex NamePattern();

    /// <summary>The events the rule needs from the log (a boot rule always reads 100 to 110).</summary>
    public RuleEvents Events => Kind == "boot_regression"
        ? new RuleEvents { Log = BootLog, Ids = [100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110] }
        : When!;

    public List<string> Problems(string packName)
    {
        var problems = new List<string>();
        if (!IdPattern().IsMatch(Id))
            problems.Add("id is lowercase words joined by dots, starting with the pack name, such as repair.unexpected-shutdown.");
        else if (!Id.StartsWith(packName + ".", StringComparison.Ordinal))
            problems.Add($"id must start with the pack name ({packName}.).");
        if (string.IsNullOrWhiteSpace(Title))
            problems.Add("title is required.");
        if (!Kinds.Contains(Kind))
            problems.Add("kind is events, boot_regression or change.");
        if (!Severities.Contains(Severity))
            problems.Add("severity is info, warning or critical.");

        if (Kind == "boot_regression")
        {
            if (When is not null)
                problems.Add("boot_regression rules read boot timing themselves; remove when.");
            var boot = Boot ?? new RuleBoot();
            if (boot.BaselineBoots is < 3 or > 50)
                problems.Add("boot.baseline_boots is 3 to 50.");
            if (boot.Factor is < 1.1 or > 10)
                problems.Add("boot.factor is 1.1 to 10.");
            if (boot.MinExtraSeconds is < 0 or > 600)
                problems.Add("boot.min_extra_seconds is 0 to 600.");
        }
        else if (When is null)
        {
            problems.Add("when is required: the log, the event ids and optionally the provider.");
        }
        else
        {
            if (!NamePattern().IsMatch(When.Log))
                problems.Add("when.log is an event log name such as System or Application.");
            if (When.Log.Equals("Security", StringComparison.OrdinalIgnoreCase))
                problems.Add("The Security log isn't watched: it holds sign-in records and personal details.");
            if (When.Provider is { } provider && !NamePattern().IsMatch(provider))
                problems.Add("when.provider is an event provider name such as Microsoft-Windows-Kernel-Power.");
            if (When.Ids.Count is 0 or > 20 || When.Ids.Any(id => id is < 0 or > 65535))
                problems.Add("when.ids lists 1 to 20 event ids (0 to 65535).");
            if (When.Count is < 1 or > 1000)
                problems.Add("when.count is 1 to 1000.");
            if (When.WithinHours is < 1 or > 24 * 30)
                problems.Add("when.within_hours is 1 to 720.");
            if (When.UnlessMessage.Count > 10 || When.UnlessMessage.Any(w => w.Trim().Length is < 3 or > 100))
                problems.Add("when.unless_message lists up to 10 phrases of 3 to 100 characters.");
        }

        if (Kind != "change" && string.IsNullOrWhiteSpace(Explain))
            problems.Add("explain is required: what the finding means, in plain words.");
        return problems;
    }

    /// <summary>The XPath that selects the rule's events.</summary>
    public string XPath(int? lastDays = null)
    {
        var events = Events;
        var ids = string.Join(" or ", events.Ids.Select(id => $"EventID={id}"));
        var provider = events.Provider is { } name ? $"Provider[@Name='{name}'] and " : "";
        var time = lastDays is { } days ? $" and TimeCreated[timediff(@SystemTime) <= {(long)days * 86_400_000}]" : "";
        return $"*[System[{provider}({ids}){time}]]";
    }

    /// <summary>Loads every rule in the packs' rules folders. Rules with problems are skipped and reported.</summary>
    public static List<WatchRule> LoadAll(string packsRoot, List<string> problems)
    {
        var rules = new List<WatchRule>();
        if (!Directory.Exists(packsRoot))
            return rules;
        foreach (var packDir in Directory.GetDirectories(packsRoot).Order(StringComparer.Ordinal))
        {
            var rulesDir = Path.Combine(packDir, "rules");
            if (!Directory.Exists(rulesDir))
                continue;
            var pack = Path.GetFileName(packDir);
            foreach (var file in Directory.GetFiles(rulesDir, "*.yaml").Order(StringComparer.Ordinal))
            {
                var issues = new List<ValidationIssue>();
                var rule = YamlLoader.Load<WatchRule>(file, issues);
                if (rule is null)
                {
                    problems.AddRange(issues.Select(i => $"{pack}/rules/{Path.GetFileName(file)}: {i.Message}"));
                    continue;
                }

                var ruleProblems = rule.Problems(pack);
                if (ruleProblems.Count > 0)
                {
                    problems.Add($"{pack}/rules/{Path.GetFileName(file)}: {string.Join(" ", ruleProblems)}");
                    continue;
                }

                if (rules.Any(r => r.Id == rule.Id))
                {
                    problems.Add($"{pack}/rules/{Path.GetFileName(file)}: the id {rule.Id} is used twice.");
                    continue;
                }

                rule.Pack = pack;
                rules.Add(rule);
            }
        }

        return rules;
    }
}
