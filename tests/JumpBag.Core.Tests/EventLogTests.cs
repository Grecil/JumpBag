using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

public class EventLogTests
{
    [Fact]
    public void BuildsTheFilterFromLevelsSourcesAndIds()
    {
        var xpath = EventLogCollector.XPath(["error", "critical"], "Service Control Manager", [7000, 7023], 2);

        Assert.Equal("*[System[(Level=1 or Level=2) and Provider[@Name='Service Control Manager'] and (EventID=7000 or EventID=7023) and TimeCreated[timediff(@SystemTime) <= 172800000]]]", xpath);
    }

    [Fact]
    public void InformationIncludesLevelZeroAndAllHasNoLevelFilter()
    {
        Assert.Contains("(Level=0 or Level=4)", EventLogCollector.XPath(["info"], null, null, 1), StringComparison.Ordinal);
        Assert.DoesNotContain("Level=", EventLogCollector.XPath(["all"], null, null, 1), StringComparison.Ordinal);
    }

    [Fact]
    public void QuotesProviderNamesSafely()
    {
        Assert.Contains("Provider[@Name=\"Bob's app\"]", EventLogCollector.XPath(["error"], "Bob's app", null, 1), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => EventLogCollector.XPath(["error"], "a'b\"c", null, 1));
        Assert.Throws<ArgumentException>(() => EventLogCollector.XPath(["loud"], null, null, 1));
    }

    [Fact]
    public void RefusesTheSecurityLogAndUnknownLogs()
    {
        Assert.Contains("Security log isn't read", Assert.Throws<ArgumentException>(() => EventLogCollector.Query("security")).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => EventLogCollector.Query("No-Such-Log/Operational"));
    }

    [Fact]
    public void GroupsRepeatsMostFrequentFirstWithTheLatestMessage()
    {
        var t = new DateTime(2026, 11, 24, 12, 0, 0);
        List<EventEntry> events =
        [
            new(t, "A", 1, "error", "newest A1"),
            new(t.AddHours(-1), "B", 2, "error", "B2"),
            new(t.AddHours(-2), "A", 1, "error", "older A1"),
        ];

        var groups = EventLogCollector.Group(events).ToList();

        Assert.Equal(("A", 1, 2, "newest A1"), (groups[0].Provider, groups[0].Id, groups[0].Count, groups[0].Message));
        Assert.Equal(t.AddHours(-2), groups[0].First);
        Assert.Equal("B", groups[1].Provider);
    }

    [Fact]
    public void FlattensAndShortensMessages()
    {
        Assert.Equal("one two three", EventLogCollector.Shorten("  one\r\n  two\tthree ", 100));
        Assert.Equal("abcd…", EventLogCollector.Shorten("abcdefgh", 5));
    }

    [Fact]
    public void ReadsTheSystemLogCaseInsensitively()
    {
        var report = EventLogCollector.Query("system", ["all"], days: 1, max: 5);

        Assert.Equal("System", report.Log);
        Assert.True(report.Groups.Count <= 5);
        Assert.All(report.Groups, g => Assert.True(g.Count >= 1));
    }
}
