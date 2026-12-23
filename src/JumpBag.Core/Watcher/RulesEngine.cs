using System.Globalization;
using System.Text.RegularExpressions;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Watcher;

/// <summary>
/// Turns stored events into findings. Deterministic and cheap: it runs only when a matching event arrives,
/// looks at the store, and never calls the model or changes the PC.
/// </summary>
/// <param name="physicalDisks">The numbers of the disks in the PC now, without virtual ones. Null when they can't be read.</param>
public sealed partial class RulesEngine(IReadOnlyList<WatchRule> rules, WatchStore store, Func<IReadOnlySet<int>?>? physicalDisks = null)
{
    /// <summary>How long after a boot's timing event the "what slowed it" events can still arrive.</summary>
    private static readonly TimeSpan BootDetailWindow = TimeSpan.FromMinutes(15);

    public IReadOnlyList<WatchRule> Rules => rules;

    public static bool Matches(WatchRule rule, WatchEvent e)
    {
        var events = rule.Events;
        return events.Log.Equals(e.Log, StringComparison.OrdinalIgnoreCase)
            && (events.Provider is null || events.Provider.Equals(e.Provider, StringComparison.OrdinalIgnoreCase))
            && events.Ids.Contains(e.Id)
            && !events.UnlessMessage.Any(words => e.Message?.Contains(words, StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>Stores the event and evaluates the rules it matches. Returns new or updated findings.</summary>
    public List<Finding> Process(WatchEvent e)
    {
        var matched = rules.Where(r => Matches(r, e)).ToList();
        if (matched.Count == 0 || FromVirtualDisk(e) || !store.Add(e))
            return [];

        var results = new List<Finding>();
        foreach (var rule in matched)
        {
            var finding = rule.Kind switch
            {
                "events" => EvaluateEvents(rule, e),
                "boot_regression" => EvaluateBoot(rule, e),
                _ => null,
            };
            if (finding is not null)
            {
                store.Put(finding);
                results.Add(finding);
            }
        }

        return results;
    }

    [GeneratedRegex(@"\\Device\\Harddisk(\d+)")]
    private static partial Regex DiskNumber();

    private (DateTime Until, IReadOnlySet<int>? Numbers) disks;

    /// <summary>
    /// Windows writes disk 51 (a paging error) when the virtual disk of a VM, Windows Sandbox or a mounted image goes
    /// away. That says nothing about the PC's own drive. Bad blocks (7) and retries (153) always count.
    /// </summary>
    private bool FromVirtualDisk(WatchEvent e)
    {
        if (e.Id != 51 || !e.Provider.Equals("disk", StringComparison.OrdinalIgnoreCase) || DiskNumber().Match(e.Message ?? "") is not { Success: true } match)
            return false;
        if (disks.Until < DateTime.UtcNow) // a failing drive writes thousands of these
            disks = (DateTime.UtcNow.AddSeconds(5), (physicalDisks ?? PhysicalDisks)());
        return disks.Numbers is { } numbers && !numbers.Contains(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    private static HashSet<int>? PhysicalDisks()
    {
        var notes = new List<string>();
        var found = Wmi.Query(Wmi.Storage, "SELECT Number, BusType FROM MSFT_Disk", notes, "Disks")
            .Where(d => SystemCollector.BusTypeName(Wmi.Int(d, "BusType")) != "virtual").Select(d => Wmi.Int(d, "Number")).OfType<int>().ToHashSet();
        return notes.Count > 0 || found.Count == 0 ? null : found;
    }

    private Finding? EvaluateEvents(WatchRule rule, WatchEvent e)
    {
        var when = rule.When!;
        var window = TimeSpan.FromHours(when.WithinHours);
        var recent = store.Events.Where(x => Matches(rule, x) && x.Time > e.Time - window && x.Time <= e.Time).OrderBy(x => x.Time).ToList();
        if (recent.Count < when.Count)
            return null;

        // One finding per window: a burst of the same events doesn't repeat it.
        if (store.Findings.Any(f => f.Rule == rule.Id && f.Time > e.Time - window && f.Time <= e.Time))
            return null;

        var text = (rule.Explain ?? "")
            .Replace("{count}", recent.Count.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{window}", Window(when.WithinHours), StringComparison.Ordinal)
            .Replace("{last}", e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{provider}", e.Provider, StringComparison.Ordinal)
            .Replace("{crash}", Crash(e), StringComparison.Ordinal);
        return new Finding
        {
            Key = $"{rule.Id}@{e.Time:O}",
            Rule = rule.Id,
            Pack = rule.Pack,
            Title = rule.Title,
            Severity = rule.Severity,
            Time = e.Time,
            Explanation = text.Trim(),
            Evidence = recent.TakeLast(5).Select(Describe).ToList(),
            Next = rule.Next?.Trim(),
        };
    }

    private Finding? EvaluateBoot(WatchRule rule, WatchEvent e)
    {
        // A boot is judged from its timing event (100); the details that follow (101-110) re-explain it.
        var timing = e.Id == 100
            ? e
            : store.Events.Where(x => x.Log.Equals(WatchRule.BootLog, StringComparison.OrdinalIgnoreCase) && x.Id == 100 && x.Time <= e.Time && x.Time >= e.Time - BootDetailWindow)
                .OrderByDescending(x => x.Time).FirstOrDefault();
        if (timing is null)
            return null;

        var settings = rule.Boot ?? new RuleBoot();
        var earlier = store.Events
            .Where(x => x.Log.Equals(WatchRule.BootLog, StringComparison.OrdinalIgnoreCase) && x.Id == 100 && x.Time < timing.Time)
            .OrderByDescending(x => x.Time)
            .Take(settings.BaselineBoots)
            .ToList();
        if (earlier.Count < Math.Min(settings.BaselineBoots, 5))
            return null; // not enough history to know what's usual

        var boot = Seconds(timing, "BootTime");
        var usual = Median(earlier.Select(x => Seconds(x, "BootTime")));
        if (boot < usual * settings.Factor || boot - usual < settings.MinExtraSeconds)
            return null;

        var main = Seconds(timing, "MainPathBootTime");
        var post = Seconds(timing, "BootPostBootTime");
        var usualMain = Median(earlier.Select(x => Seconds(x, "MainPathBootTime")));
        var usualPost = Median(earlier.Select(x => Seconds(x, "BootPostBootTime")));

        var lines = new List<string>
        {
            $"This boot took {boot:0} seconds; usually it takes {usual:0} (the median of the {earlier.Count} boots before).",
            $"Before sign-in: {main:0} s (usually {usualMain:0}). After sign-in, until the desktop settles: {post:0} s (usually {usualPost:0}).",
            main - usualMain >= post - usualPost
                ? "Most of the extra time was before sign-in: drivers, services, devices or Windows applying updates."
                : "Most of the extra time was after sign-in: startup apps and services competing for the disk and CPU.",
        };

        var slowed = store.Events
            .Where(x => x.Log.Equals(WatchRule.BootLog, StringComparison.OrdinalIgnoreCase) && x.Id is > 100 and <= 110 && x.Time >= timing.Time && x.Time <= timing.Time + BootDetailWindow)
            .Select(x => (Kind: BootCollector.KindOf(x.Id), Name: Name(x), Delay: Seconds(x, "DegradationTime")))
            .OrderByDescending(x => x.Delay)
            .Take(6)
            .ToList();
        if (slowed.Count > 0)
            lines.Add("Windows says these slowed it: " + string.Join("; ", slowed.Select(s => $"{s.Name} ({s.Kind}, +{s.Delay:0} s)")) + ".");

        var previous = earlier[0].Time;
        var changes = store.Events
            .Where(x => x.Time > previous && x.Time <= timing.Time && rules.Any(r => r.Kind == "change" && Matches(r, x)))
            .OrderBy(x => x.Time)
            .ToList();
        lines.Add(changes.Count > 0
            ? $"Changed since the boot before ({previous.ToLocalTime():yyyy-MM-dd HH:mm}): " + string.Join("; ", changes.Take(8).Select(x => Describe(x).TrimEnd('.'))) + (changes.Count > 8 ? $"; and {changes.Count - 8} more" : "") + "."
            : "Nothing the watcher records as a change (drivers, services, apps, updates, Windows features) happened since the boot before.");

        return new Finding
        {
            Key = $"{rule.Id}@{timing.Time:O}",
            Rule = rule.Id,
            Pack = rule.Pack,
            Title = rule.Title,
            Severity = rule.Severity,
            Time = timing.Time,
            Explanation = string.Join(" ", lines),
            Evidence = [Describe(timing), .. earlier.Take(3).Select(Describe)],
            Next = rule.Next?.Trim(),
        };
    }

    /// <summary>What Windows wrote about an unclean restart (Kernel-Power 41): a blue screen that left no dump has its code only there.</summary>
    private static string Crash(WatchEvent e)
    {
        var crash = CrashCollector.FromKernelPower(e.Time, e.Data);
        return crash.BugCheck is null ? crash.Detail ?? crash.Kind : $"{crash.Kind} {crash.BugCheck} {crash.BugCheckName}".TrimEnd();
    }

    private static string Window(int hours) => hours % 24 == 0 && hours >= 48 ? $"{hours / 24} days" : hours == 24 ? "24 hours" : $"{hours} hours";

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
    }

    private static double Seconds(WatchEvent e, string name) =>
        e.Data.TryGetValue(name, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? ms / 1000 : 0;

    private static string Name(WatchEvent e) =>
        e.Data.GetValueOrDefault("FriendlyName") is { Length: > 0 } friendly ? friendly : e.Data.GetValueOrDefault("Name") ?? $"event {e.Id}";

    internal static string Describe(WatchEvent e)
    {
        var when = e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (e.Log.Equals(WatchRule.BootLog, StringComparison.OrdinalIgnoreCase) && e.Id == 100)
            return $"{when} boot {Seconds(e, "BootTime"):0} s";
        var message = string.IsNullOrWhiteSpace(e.Message) ? "" : $": {e.Message}";
        return $"{when} {ShortProvider(e.Provider)} {e.Id}{message}";
    }

    private static string ShortProvider(string provider) => provider.StartsWith("Microsoft-Windows-", StringComparison.Ordinal) ? provider["Microsoft-Windows-".Length..] : provider;
}
