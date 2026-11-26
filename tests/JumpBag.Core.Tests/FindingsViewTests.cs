using JumpBag.Core.Watcher;

namespace JumpBag.Core.Tests;

/// <summary>What the tray shows: new findings, the icon's state, the tooltip and the text for Claude.</summary>
public sealed class FindingsViewTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "jumpbag-tray-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    private static Finding F(string key, string severity, int day, string title = "Something") => new()
    {
        Key = key,
        Rule = "repair.x",
        Pack = "repair",
        Title = title,
        Severity = severity,
        Time = new DateTime(2026, 11, day, 10, 0, 0, DateTimeKind.Utc),
        Explanation = "What happened.",
        Evidence = ["2026-11-01 10:00 Kernel-Power 41"],
        Next = "get_crash_history",
    };

    [Fact]
    public void TheIconShowsTheWorstFindingNotYetSeen()
    {
        List<Finding> findings = [F("a", "warning", 1), F("b", "critical", 2), F("c", "info", 3)];

        Assert.Equal("critical", FindingsView.State(findings, new HashSet<string>()));
        Assert.Equal("warning", FindingsView.State(findings, new HashSet<string> { "b" }));
        Assert.Equal("info", FindingsView.State(findings, new HashSet<string> { "a", "b" }));
        Assert.Equal("ok", FindingsView.State(findings, new HashSet<string> { "a", "b", "c" }));
    }

    [Fact]
    public void ListsNewFindingsNewestFirst() =>
        Assert.Equal(["c", "a"], FindingsView.Unseen([F("a", "warning", 1), F("b", "warning", 2), F("c", "warning", 3)], new HashSet<string> { "b" }).Select(f => f.Key));

    [Fact]
    public void KeepsTheTooltipWithinWindowsLimit()
    {
        var tooltip = FindingsView.Tooltip([F("a", "warning", 1, new string('x', 200))], new HashSet<string>(), serviceInstalled: true);

        Assert.True(tooltip.Length <= 127);
        Assert.Equal("JumpBag watcher: 2 new findings", FindingsView.Tooltip([F("a", "warning", 1), F("b", "warning", 2)], new HashSet<string>(), true));
        Assert.Contains("isn't installed", FindingsView.Tooltip([], new HashSet<string>(), serviceInstalled: false), StringComparison.Ordinal);
    }

    [Fact]
    public void GivesClaudeTheFindingAndAsksWhatToDo()
    {
        var prompt = FindingsView.PromptFor(F("a", "critical", 1, "A blue screen"));

        Assert.Contains("A blue screen", prompt, StringComparison.Ordinal);
        Assert.Contains("- 2026-11-01 10:00 Kernel-Power 41", prompt, StringComparison.Ordinal);
        Assert.Contains("Suggested next: get_crash_history", prompt, StringComparison.Ordinal);
        Assert.EndsWith("whether I need to do anything.", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void RemembersSeenFindingsAndForgetsOnesThatAreGone()
    {
        var path = Path.Combine(folder, "seen.json");

        FindingsView.SaveSeen(path, ["a", "gone"], [F("a", "warning", 1), F("b", "warning", 2)]);

        Assert.Equal(["a"], FindingsView.LoadSeen(path));
        Assert.Empty(FindingsView.LoadSeen(Path.Combine(folder, "missing.json")));
    }
}
