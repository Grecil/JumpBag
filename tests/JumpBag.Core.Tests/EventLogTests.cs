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
    public void ReadsTheSecurityLogAndRefusesUnknownLogs()
    {
        // Elevated, the Security log is read; otherwise its note says it needs administrator rights.
        var security = EventLogCollector.Query("security", ["all"], days: 1, max: 5);
        Assert.Equal("Security", security.Log);
        Assert.True(JumpBag.Core.Insight.Elevation.IsElevated() || security.Notes.Any(n => n.Contains("administrator", StringComparison.Ordinal)));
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

    // ----- everything comes back as written -----

    [Fact]
    public void AMessageComesBackAsWritten()
    {
        var message = EventLogCollector.Describe(
            "Connected.\r\n  SSID: FakeWifiName-7c1e\r\n  Peer MAC Address: AA-BB-CC-DD-EE-FF\r\nKey ghp_FAKEfakeFAKEfakeFAKEfake1234 rejected from 11:22:33:44:55:66.", []);

        Assert.Contains("SSID: FakeWifiName-7c1e", message, StringComparison.Ordinal);
        Assert.Contains("AA-BB-CC-DD-EE-FF", message, StringComparison.Ordinal);
        Assert.Contains("ghp_FAKEfakeFAKEfakeFAKEfake1234", message, StringComparison.Ordinal);
        Assert.Contains("11:22:33:44:55:66", message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutMessageTextEveryFieldComesBack()
    {
        var message = EventLogCollector.Describe(null,
        [
            ("SSID", "FakeWifiName-7c1e"), ("PeerMac", "AA:BB:CC:DD:EE:FF"), ("Identity", "fake.person-7c1e"), ("Reason", "The network is disconnected by the user."),
        ]);

        Assert.Equal("(no message text) SSID=FakeWifiName-7c1e; PeerMac=AA:BB:CC:DD:EE:FF; Identity=fake.person-7c1e; Reason=The network is disconnected by the user.", message);
    }

    [Fact]
    public void LongMessagesAreShortenedAtTheCap()
    {
        var message = EventLogCollector.Describe(new string('x', EventLogCollector.MaxMessage + 50), []);

        Assert.Equal(EventLogCollector.MaxMessage, message!.Length);
        Assert.EndsWith("…", message, StringComparison.Ordinal);
    }

    // On this PC's real Wi-Fi log: the network names its events hold come back, and the contains filter finds them.
    [Fact]
    public void TheRealWifiLogReturnsNetworkNames()
    {
        const string wifi = "Microsoft-Windows-WLAN-AutoConfig/Operational";
        var names = Harvest(wifi);
        if (names.Count == 0)
            return; // no Wi-Fi history on this machine

        var json = InsightJson.Serialize(EventLogCollector.Query(wifi, ["all"], days: 365, max: 1000, group: false));
        Assert.Contains(names, n => json.Contains(n, StringComparison.Ordinal));
        Assert.True(EventLogCollector.Query(wifi, ["all"], days: 365, contains: names.First()).Matched > 0);
    }

    // The Wi-Fi names a log's events hold, from their data fields.
    private static HashSet<string> Harvest(string log)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery(log, System.Diagnostics.Eventing.Reader.PathType.LogName) { ReverseDirection = true });
            for (var (record, n) = (reader.ReadEvent(), 0); record is not null && n < 500; (record, n) = (reader.ReadEvent(), n + 1))
            {
                using (record)
                {
                    foreach (var data in System.Xml.Linq.XDocument.Parse(record.ToXml()).Descendants().Where(e => e.Name.LocalName == "Data"))
                    {
                        if ((string?)data.Attribute("Name") is "SSID" && data.Value.Trim() is { Length: >= 3 } value)
                            names.Add(value);
                    }
                }
            }
        }
        catch (System.Diagnostics.Eventing.Reader.EventLogException)
        {
            // no such log on this machine
        }

        return names;
    }
}
