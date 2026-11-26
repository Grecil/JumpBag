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

    // DHCP writes the network's name, the name in hex and the adapter's address into the sentence itself, so no
    // label or format rule finds them; the event's own fields say what they are.
    [Fact]
    public void ADhcpEventLosesTheNetworkNameItsHexAndTheAdapterAddress()
    {
        var message = EventLogCollector.Describe("Microsoft-Windows-Dhcp-Client",
            "DHCP has received a Service Set Identifier(SSID) FakeWifiName-7c1e(Hexadecimal value of SSID: 46616B6557696669) for the Network Card with the network address 0x0A1B2C3D4E5F",
            [("NetworkHintString", "FakeWifiName-7c1e"), ("NetworkHint", "46616B6557696669"), ("HWLength", "6"), ("HWAddress", "0A1B2C3D4E5F")]);

        Assert.DoesNotContain("FakeWifiName-7c1e", message, StringComparison.Ordinal);
        Assert.DoesNotContain("46616B6557696669", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0A1B2C3D4E5F", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DHCP has received a Service Set Identifier", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnyProvidersFieldsNamedLikeANetworkOrAnAddressAreHiddenButNotTheirLengths()
    {
        var message = EventLogCollector.Describe("Microsoft-Windows-GroupPolicy",
            "Machine role 2, network name FakeWifiName-7c1e, Bluetooth device 0a1b2c3d4e5f, 128 names.",
            [("MachineRole", "2"), ("NetworkName", "FakeWifiName-7c1e"), ("BtAddress", "0a1b2c3d4e5f"), ("SSIDCount", "128")]);

        Assert.DoesNotContain("FakeWifiName-7c1e", message, StringComparison.Ordinal);
        Assert.DoesNotContain("0a1b2c3d4e5f", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("128 names", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnterpriseWifiSignInDoesntNameTheAccount()
    {
        var message = EventLogCollector.Describe("Microsoft-Windows-WLAN-AutoConfig", null,
        [
            ("SSID", "FakeWifiName-7c1e"), ("Identity", "fake.person-7c1e"), ("User", "fake.person-7c1e"), ("Domain", "FAKEDOMAIN-7c1e"),
            ("ReasonText", "The authenticator is no longer present"),
        ]);

        Assert.DoesNotContain("fake.person-7c1e", message, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKEDOMAIN-7c1e", message, StringComparison.Ordinal);
        Assert.Contains("ReasonText=The authenticator is no longer present", message, StringComparison.Ordinal);
    }

    // Device IDs and some GUIDs end in an adapter's address, with no separators.
    [Fact]
    public void AnAddressIsFoundInAnyFormButNotInsideALongerNumber()
    {
        var pattern = Safety.NeverCollect.AddressPattern([[0x0A, 0x1B, 0x2C, 0x3D, 0x4E, 0x5F]]);

        Assert.NotNull(pattern);
        Assert.Equal(
            "{12345678-1234-1234-1234-X} 0xX X X Dev_X_C0",
            pattern.Replace("{12345678-1234-1234-1234-0A1B2C3D4E5F} 0x0a1b2c3d4e5f 0A-1B-2C-3D-4E-5F 0a:1b:2c:3d:4e:5f Dev_0A1B2C3D4E5F_C0", "X"));
        Assert.Equal("10A1B2C3D4E5F", pattern.Replace("10A1B2C3D4E5F", "X"));
        Assert.Null(Safety.NeverCollect.AddressPattern([[0, 0, 0, 0, 0, 0], [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], [1, 2, 3, 4, 5, 6, 7, 8]]));
    }

    [Fact]
    public void ThisPcsOwnAdapterAddressesAreHiddenInEveryMessage()
    {
        var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Select(n => n.GetPhysicalAddress().ToString())
            .FirstOrDefault(a => a.Length == 12 && a.Trim('0').Length > 0 && a != "FFFFFFFFFFFF");
        if (own is null)
            return; // no adapter with an address here

        var message = EventLogCollector.Describe("Some-Other-Provider", $"Device SWD\\X\\{{12345678-1234-1234-1234-{own}}} at 0x{own.ToLowerInvariant()} configured.", []);

        Assert.DoesNotContain(own, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("configured", message, StringComparison.Ordinal);
    }

    // On this PC's real logs: no Wi-Fi name and no hardware address the events hold may come back from the logs an
    // agent reads for network and device problems, whatever the filter. Names and addresses are compared, never printed.
    [Fact]
    public void TheRealLogsReturnNoNetworkNamesOrAddresses()
    {
        const string wifi = "Microsoft-Windows-WLAN-AutoConfig/Operational";
        const string dhcp = "Microsoft-Windows-Dhcp-Client/Admin";
        var names = new HashSet<string>(StringComparer.Ordinal);
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Harvest(wifi, names, addresses);
        Harvest(dhcp, names, addresses);
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            var address = nic.GetPhysicalAddress().ToString();
            if (address.Length == 12 && address.Trim('0').Length > 0 && address != "FFFFFFFFFFFF")
                addresses.Add(address);
        }

        // Wi-Fi names are looked for in the network logs only: elsewhere a short name may be an ordinary word.
        string[] networkLogs = [wifi, dhcp, "Microsoft-Windows-NetworkProfile/Operational", "Microsoft-Windows-NCSI/Operational", "Microsoft-Windows-Wcmsvc/Operational", "Microsoft-Windows-GroupPolicy/Operational"];
        string[] deviceLogs = ["System", "Microsoft-Windows-Kernel-PnP/Configuration", "Microsoft-Windows-DeviceSetupManager/Admin"];
        foreach (var log in networkLogs.Concat(deviceLogs))
        {
            foreach (var group in new[] { true, false })
            {
                string json;
                try
                {
                    json = InsightJson.Serialize(EventLogCollector.Query(log, ["all"], days: 30, max: 200, group: group));
                }
                catch (ArgumentException)
                {
                    break; // no such log on this machine
                }

                var flat = json.Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
                Assert.False(addresses.Any(a => flat.Contains(a, StringComparison.OrdinalIgnoreCase)), $"a hardware address came back from {log}");
                if (networkLogs.Contains(log))
                    Assert.False(names.Any(n => json.Contains(n, StringComparison.Ordinal)), $"a Wi-Fi network name came back from {log}");
            }
        }

        foreach (var name in names.Take(5))
        {
            Assert.True(EventLogCollector.Query(wifi, ["all"], days: 90, contains: name).Matched == 0, "the contains filter matched a hidden Wi-Fi name");
            Assert.True(EventLogCollector.Query(dhcp, ["all"], days: 90, contains: name).Matched == 0, "the contains filter matched a hidden Wi-Fi name");
        }
    }

    // The names and addresses a log's events hold, from their data fields.
    private static void Harvest(string log, HashSet<string> names, HashSet<string> addresses)
    {
        try
        {
            using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery(log, System.Diagnostics.Eventing.Reader.PathType.LogName) { ReverseDirection = true });
            for (var (record, n) = (reader.ReadEvent(), 0); record is not null && n < 500; (record, n) = (reader.ReadEvent(), n + 1))
            {
                using (record)
                {
                    foreach (var data in System.Xml.Linq.XDocument.Parse(record.ToXml()).Descendants().Where(e => e.Name.LocalName == "Data"))
                    {
                        var field = (string?)data.Attribute("Name") ?? "";
                        var value = data.Value.Trim();
                        if (field is "SSID" or "ProfileName" or "NetworkHintString" && value.Length >= 3)
                            names.Add(value);
                        var hex = new string([.. value.Where(char.IsAsciiHexDigit)]);
                        if (System.Text.RegularExpressions.Regex.IsMatch(field, "Mac|BSSID|HWAddress", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                            && hex.Length == 12 && hex.Trim('0').Length > 0 && !hex.Equals("FFFFFFFFFFFF", StringComparison.OrdinalIgnoreCase))
                            addresses.Add(hex);
                    }
                }
            }
        }
        catch (System.Diagnostics.Eventing.Reader.EventLogException)
        {
            // no such log on this machine
        }
    }
}
