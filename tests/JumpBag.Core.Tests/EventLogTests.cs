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

    // ----- never collected: Wi-Fi names, hardware addresses, tokens -----

    [Fact]
    public void AWifiEventIsRebuiltWithoutTheNetworkName()
    {
        var message = EventLogCollector.Describe("Microsoft-Windows-WLAN-AutoConfig", "WLAN AutoConfig service has successfully connected to a wireless network. SSID: FakeWifiName-7c1e",
        [
            ("InterfaceGuid", "{1234}"), ("InterfaceDescription", "Fake Adapter"), ("ConnectionMode", "Automatic connection with a profile"),
            ("ProfileName", "FakeWifiName-7c1e"), ("SSID", "FakeWifiName-7c1e"), ("BSSType", "Infrastructure"),
            ("PeerMac", "AA:BB:CC:DD:EE:FF"), ("Reason", "The network is disconnected by the user."),
        ]);

        Assert.DoesNotContain("FakeWifiName-7c1e", message, StringComparison.Ordinal);
        Assert.DoesNotContain("AA:BB:CC", message, StringComparison.Ordinal);
        Assert.Contains("Reason=The network is disconnected by the user.", message, StringComparison.Ordinal);
    }

    [Fact]
    public void NetworkProfileEventsDontNameTheNetwork()
    {
        var message = EventLogCollector.Describe("Microsoft-Windows-NetworkProfile", null, [("Name", "FakeWifiName-7c1e"), ("Description", "FakeWifiName-7c1e"), ("Category", "1")]);

        Assert.DoesNotContain("FakeWifiName-7c1e", message, StringComparison.Ordinal);
        Assert.Contains("Category=1", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnyMessageLosesLabelledWifiNamesAddressesAndTokens()
    {
        var message = EventLogCollector.Describe("Some-Other-Provider",
            "Connected.\r\n  SSID: FakeWifiName-7c1e\r\n  Profile Name: FakeWifiName-7c1e\r\n  Peer MAC Address: AA-BB-CC-DD-EE-FF\r\nKey ghp_FAKEfakeFAKEfakeFAKEfake1234 rejected from 11:22:33:44:55:66.", []);

        Assert.DoesNotContain("FakeWifiName-7c1e", message, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", message, StringComparison.Ordinal);
        Assert.DoesNotContain("11:22:33", message, StringComparison.Ordinal);
        Assert.DoesNotContain("AA-BB-CC", message, StringComparison.Ordinal);
        Assert.Contains("SSID: (not shown)", message, StringComparison.Ordinal);
    }

    // On this PC's real Wi-Fi log: no network name the events hold may come back, whatever the filter. Names are
    // compared, never printed.
    [Fact]
    public void TheRealWifiLogReturnsNoNetworkNames()
    {
        const string log = "Microsoft-Windows-WLAN-AutoConfig/Operational";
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
                        if (((string?)data.Attribute("Name")) is "SSID" or "ProfileName" && data.Value.Trim().Length >= 3)
                            names.Add(data.Value.Trim());
                    }
                }
            }
        }
        catch (System.Diagnostics.Eventing.Reader.EventLogException)
        {
            return; // no Wi-Fi log on this machine
        }

        foreach (var group in new[] { true, false })
        {
            var json = InsightJson.Serialize(EventLogCollector.Query(log, ["all"], days: 90, max: 200, group: group));
            Assert.False(names.Any(name => json.Contains(name, StringComparison.Ordinal)), "a Wi-Fi network name came back from query_event_log");
        }

        foreach (var name in names.Take(5))
            Assert.True(EventLogCollector.Query(log, ["all"], days: 90, contains: name).Matched == 0, "the contains filter matched a hidden Wi-Fi name");
    }
}
