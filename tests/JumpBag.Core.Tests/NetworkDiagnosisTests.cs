using JumpBag.Core.Network;

namespace JumpBag.Core.Tests;

public class DnsProbeTests
{
    [Theory]
    [InlineData("1.1.1.1,8.8.8.8\0\0\0\0\0\0\0\0\0", "1.1.1.1|8.8.8.8")] // set together with IPv6 servers
    [InlineData("1.1.1.1 8.8.8.8", "1.1.1.1|8.8.8.8")] // written by hand, or by an older program
    [InlineData("2606:4700:4700::1111", "2606:4700:4700::1111")]
    [InlineData("", "")]
    public void ReadsTheServersOfAnAdapter(string value, string servers) =>
        Assert.Equal(servers, string.Join('|', NetworkDiagnoser.DnsList(value)));

    [Fact]
    public void BuildsAStandardQueryForAnARecord()
    {
        var packet = DnsProbe.BuildQuery(0x1234, "www.example.com");

        Assert.Equal(new byte[] { 0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 }, packet[..12]);
        Assert.Equal(3, packet[12]);
        Assert.Equal("www"u8.ToArray(), packet[13..16]);
        Assert.Equal(new byte[] { 0, 0, 1, 0, 1 }, packet[^5..]); // end of name, type A, class IN
    }

    [Theory]
    [InlineData("")]
    [InlineData("a..b")]
    [InlineData("exämple.com")]
    public void RefusesInvalidNames(string name) =>
        Assert.Throws<ArgumentException>(() => DnsProbe.BuildQuery(1, name));

    [Fact]
    public void ReadsTheReplyHeader()
    {
        // id 0x1234, response + recursion available, NXDOMAIN, one question, no answers
        var header = DnsProbe.ParseHeader([0x12, 0x34, 0x81, 0x83, 0, 1, 0, 0, 0, 0, 0, 0]);

        Assert.NotNull(header);
        Assert.True(header.Value.IsResponse);
        Assert.Equal(3, header.Value.ResponseCode);
        Assert.Equal("name does not exist", DnsProbe.ResultName(header.Value.ResponseCode));
        Assert.Null(DnsProbe.ParseHeader([1, 2, 3]));
    }

    [Fact]
    public void OnlyAnswersWithRecordsCountAsWorking()
    {
        Assert.True(new DnsAnswer("1.1.1.1", true, "ok", 2, 10).Works);
        Assert.False(new DnsAnswer("1.1.1.1", true, "refused", 0, 10).Works);
        Assert.False(new DnsAnswer("1.1.1.1", false, "no reply", 0, null).Works);
    }
}

public class ProxySettingsTests
{
    private static byte[] Settings(int flags, string server = "", string bypass = "", string script = "")
    {
        var bytes = new List<byte>();
        bytes.AddRange(BitConverter.GetBytes(0x46));
        bytes.AddRange(BitConverter.GetBytes(3));
        bytes.AddRange(BitConverter.GetBytes(flags));
        foreach (var text in new[] { server, bypass, script })
        {
            bytes.AddRange(BitConverter.GetBytes(text.Length));
            bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(text));
        }

        bytes.AddRange(new byte[32]);
        return [.. bytes];
    }

    [Fact]
    public void ParsesConnectionSettings()
    {
        var parsed = ProxySettings.ParseConnectionSettings(Settings(0x03, "127.0.0.1:9", "<local>", ""));

        Assert.NotNull(parsed);
        Assert.Equal(0x03, parsed.Flags);
        Assert.Equal("127.0.0.1:9", parsed.Server);
        Assert.Equal("<local>", parsed.Bypass);
        Assert.Null(parsed.ScriptUrl);
    }

    [Fact]
    public void SurvivesTruncatedSettings()
    {
        Assert.Null(ProxySettings.ParseConnectionSettings([1, 2, 3]));
        var parsed = ProxySettings.ParseConnectionSettings(Settings(0x05, "", "", "http://wpad/proxy.pac")[..20]);
        Assert.NotNull(parsed);
        Assert.Null(parsed.ScriptUrl);
    }
}

public class FirewallAndHostsTests
{
    [Theory]
    [InlineData("*", 443, true)]
    [InlineData("80,443", 443, true)]
    [InlineData("8000-8100", 8080, true)]
    [InlineData("80,8080", 443, false)]
    [InlineData("RPC", 135, false)]
    public void ReadsPortLists(string ports, int port, bool covered) =>
        Assert.Equal(covered, FirewallRules.CoversPort(ports, port));

    [Fact]
    public void FindsHostsEntriesThatBreakConnectivityChecks()
    {
        var report = HostsFile.Parse(
        [
            "# comment",
            "127.0.0.1 localhost",
            "0.0.0.0 ads.example.com tracker.example.com",
            "0.0.0.0 www.msftconnecttest.com # added by a privacy script",
            "192.168.1.5 nas",
        ]);

        Assert.Equal(4, report.Entries);
        Assert.Equal(3, report.Blocking);
        Assert.Equal(["www.msftconnecttest.com -> 0.0.0.0"], report.AffectsChecks);
    }

    [Theory]
    [InlineData("192.168.1.10", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.20.1.1", true)]
    [InlineData("100.100.1.1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2606:4700::1111", false)]
    public void TellsLocalFromInternetAddresses(string address, bool local) =>
        Assert.Equal(local, ConnectionsCollector.IsLocal(address));
}

public class PacketCountersTests
{
    private const string Flows = """
        [ { "Group": "Ethernet adapter", "Components": [
            { "Name": "Ethernet adapter", "Id": 15, "Counters": [
              { "Name": "Upper", "Type": "Flows", "Inbound": { "Packets": 120, "Bytes": 9000 }, "Outbound": { "Packets": 80, "Bytes": 4000 } } ] },
            { "Name": "WFP Native Filter", "Id": 38, "Counters": [
              { "Name": "Lower", "Type": "Flows", "Inbound": { "Packets": 120, "Bytes": 9000 }, "Outbound": { "Packets": 80, "Bytes": 4000 } } ] } ] } ]
        """;

    private const string Drops = """
        [ { "Group": "Ethernet adapter", "Components": [
            { "Name": "WFP Native Filter", "Id": 38, "Counters": [
              { "Name": "Upper", "Type": "Drops", "Inbound": { "Packets": 0 }, "Outbound": { "Packets": 42, "DropReason": "Filtered by WFP" } } ] } ] } ]
        """;

    [Fact]
    public void SummarizesTrafficAndDropsWithoutPacketContents()
    {
        var report = PacketCounters.Parse(Flows, Drops);

        var adapter = Assert.Single(report.Adapters);
        Assert.Equal((120, 80), (adapter.Received, adapter.Sent));
        var drop = Assert.Single(report.Drops);
        Assert.Equal(("WFP Native Filter", "out", "Filtered by WFP", 42L), (drop.Component, drop.Direction, drop.Reason, drop.Packets));
        Assert.Contains(PacketCounters.Findings(report), f => f.Contains("Windows Filtering Platform", StringComparison.Ordinal));
    }

    [Fact]
    public void ReportsACleanStack()
    {
        var report = PacketCounters.Parse(Flows, "[]");

        Assert.Empty(report.Drops);
        Assert.Contains(PacketCounters.Findings(report), f => f.StartsWith("No packets were dropped", StringComparison.Ordinal));
        Assert.Contains("could not be read", Assert.Single(PacketCounters.Parse("not json", "[]").Notes), StringComparison.Ordinal);
    }
}

public class WifiTests
{
    [Theory]
    [InlineData(2412, "2.4 GHz", 1)]
    [InlineData(2437, "2.4 GHz", 6)]
    [InlineData(2484, "2.4 GHz", 14)]
    [InlineData(5180, "5 GHz", 36)]
    [InlineData(5825, "5 GHz", 165)]
    [InlineData(5955, "6 GHz", 1)]
    [InlineData(6115, "6 GHz", 33)]
    public void MapsFrequencyToBandAndChannel(int mhz, string band, int channel)
    {
        Assert.Equal(band, WifiCollector.Band(mhz));
        Assert.Equal(channel, WifiCollector.Channel(mhz));
    }

    [Fact]
    public void CountsOverlapOn24GhzButOnlySameChannelOn5Ghz()
    {
        (string, int)[] others = [("2.4 GHz", 1), ("2.4 GHz", 3), ("2.4 GHz", 6), ("2.4 GHz", 11), ("5 GHz", 36), ("5 GHz", 40)];

        Assert.Equal(2, WifiCollector.Competing(others, "2.4 GHz", 1));   // 1 and 3 overlap channel 1
        Assert.Equal(1, WifiCollector.Competing(others, "5 GHz", 36));
        Assert.Equal(11, WifiCollector.LeastCrowded24([("2.4 GHz", 1), ("2.4 GHz", 2), ("2.4 GHz", 6), ("2.4 GHz", 7)]));
    }

    [Fact]
    public void ExplainsWeakSignalCongestionAndDriverDisconnects()
    {
        var link = new WifiLink("Wi-Fi", 30, -80, "2.4 GHz", 6, "802.11n (Wi-Fi 4)", 72, 72, "WPA2-Personal");
        var history = new WifiHistory(7, 21, 2, [new ReasonCount("The network is disconnected by the driver.", 18)], []);

        var findings = WifiCollector.Findings(link, competing: 9, fasterBand: true, history, powerSaving: true);

        Assert.Contains(findings, f => f.StartsWith("Weak signal", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("faster, less crowded band", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("9 other access points", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("disconnected 21 times", StringComparison.Ordinal) && f.Contains("power", StringComparison.Ordinal));
    }

    [Fact]
    public void SaysNothingAboutAHealthyLink()
    {
        var link = new WifiLink("Wi-Fi", 90, -45, "5 GHz", 36, "802.11ax (Wi-Fi 6/6E)", 1200, 1200, "WPA3-Personal");
        Assert.Empty(WifiCollector.Findings(link, competing: 1, fasterBand: null, new WifiHistory(7, 1, 0, [], []), powerSaving: true));
    }
}

public class NetworkLadderTests
{
    private static NetworkAdapter Adapter(
        string name = "Wi-Fi", string kind = "wifi", bool connected = true, bool primary = true, bool? dhcp = true,
        string[]? ipv4 = null, string[]? gateways = null, string[]? dns = null, string[]? staticDns = null, string[]? automaticDns = null, bool enabled = true)
    {
        var addresses = (ipv4 ?? ["192.168.1.20"]).ToList();
        return new NetworkAdapter(name, $"{name} adapter", kind, enabled, connected, 866, dhcp, addresses, addresses.Any(NetworkDiagnoser.IsApipa), false,
            (gateways ?? ["192.168.1.1"]).ToList(), (dns ?? ["192.168.1.1"]).ToList(), (staticDns ?? []).ToList(), (automaticDns ?? ["192.168.1.1"]).ToList(), null, null, primary);
    }

    private static readonly DnsAnswer Good = new("192.168.1.1", true, "ok", 2, 12);
    private static readonly HttpCheck WebOk = new("ok", null, 60);

    private static NetworkDiagnoser.Observations Healthy(NetworkAdapter? adapter = null) => new(
        [adapter ?? Adapter()],
        new WifiLink("Wi-Fi", 85, -50, "5 GHz", 36, "802.11ac (Wi-Fi 5)", 866, 866, "WPA2-Personal"),
        new PingSummary("192.168.1.1", 4, 4, 2, 3),
        new DnsChecks([Good], [], [new("1.1.1.1", true, "ok", 2, 8), new("8.8.8.8", true, "ok", 2, 9)], true, 15),
        new InternetChecks(true, WebOk, null, null, null),
        new ProxyReport { User = new UserProxy(false, null, null, false, null, true) },
        new FirewallReport { Enabled = new() { ["private"] = true }, ActiveProfiles = ["private"] },
        new HostsReport(0, 0, []),
        AddressConflicts: 0);

    private static LayerResult Layer(List<LayerResult> layers, string name) => layers.Single(l => l.Layer == name);

    private static LayerResult FirstBroken(List<LayerResult> layers) => layers.First(l => l.Status == "failed");

    [Fact]
    public void AHealthyNetworkPassesEveryLayer()
    {
        var layers = NetworkDiagnoser.Evaluate(Healthy());

        Assert.Equal(NetworkDiagnoser.LayerOrder, layers.Select(l => l.Layer));
        Assert.All(layers, l => Assert.Equal("ok", l.Status));
        Assert.Equal("The network works: no problems found.", NetworkDiagnoser.Summarize(layers));
    }

    [Fact]
    public void NoConnectionStopsAtTheAdapterAndSaysWhy()
    {
        var o = Healthy() with { Adapters = [Adapter(connected: false, primary: false), Adapter("Ethernet", "ethernet", enabled: false, connected: false, primary: false)] };

        var layers = NetworkDiagnoser.Evaluate(o);

        Assert.Equal("adapter", FirstBroken(layers).Layer);
        Assert.Contains(Layer(layers, "adapter").Findings, f => f.Contains("not connected to a network", StringComparison.Ordinal));
        Assert.Contains(Layer(layers, "adapter").Findings, f => f.Contains("turned off in Windows", StringComparison.Ordinal));
        Assert.All(layers.Skip(1), l => Assert.Equal("skipped", l.Status));
    }

    [Fact]
    public void AdaptersTurnedOffInWindowsAreListed()
    {
        NetworkDiagnoser.AdapterInfo[] all =
        [
            new("Wi-Fi", "Intel(R) Wi-Fi 6 AX201 160MHz", State: 3, Virtual: false, "22.160.0.4", "2022-08-14", "54-6C-EB-2A-F4-BD"),
            new("Ethernet", "Realtek PCIe GbE Family Controller", State: 2, Virtual: false, "10.77", "2025-08-07", null), // on, and shown already
            new("Ethernet 2", "USB GbE", State: 3, Virtual: false, null, null, null),                                     // off, but shown already
            new("Local Area Connection* 3", "Microsoft Wi-Fi Direct Virtual Adapter #3", State: 3, Virtual: true, null, null, null),
        ];

        var off = Assert.Single(NetworkDiagnoser.TurnedOff(all, ["ethernet", "ethernet 2"]));

        Assert.Equal(("Wi-Fi", "wifi", false, "22.160.0.4"), (off.Name, off.Kind, off.Enabled, off.DriverVersion));
        Assert.Equal("54-6C-EB-2A-F4-BD", off.MacAddress);
    }

    /// <summary>On this PC: .NET also lists adapters that were unplugged long ago, and turned-off ones like any other.</summary>
    [Fact]
    public void OnlyAdaptersThatAreThereAreListed()
    {
        var gone = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.NotPresent).Select(n => n.Name).ToList();
        var states = JumpBag.Core.Insight.Wmi.Query(@"root\StandardCimv2", "SELECT Name, State FROM MSFT_NetAdapter", [], "Network adapters")
            .DistinctBy(a => JumpBag.Core.Insight.Wmi.Str(a, "Name") ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(a => JumpBag.Core.Insight.Wmi.Str(a, "Name") ?? "", a => JumpBag.Core.Insight.Wmi.Int(a, "State"), StringComparer.OrdinalIgnoreCase);

        var adapters = NetworkDiagnoser.Adapters([]);

        Assert.All(adapters, a => Assert.False(gone.Contains(a.Name, StringComparer.OrdinalIgnoreCase) && !states.ContainsKey(a.Name), $"{a.Name} isn't there"));
        Assert.All(adapters.Where(a => states.ContainsKey(a.Name)), a => Assert.Equal(states[a.Name] != 3, a.Enabled));
    }

    [Fact]
    public void UnpluggedAdaptersArentThereAndTurnedOffOnesArentEnabled()
    {
        NetworkDiagnoser.AdapterInfo State(int state) => new("Ethernet", "USB GbE", state, Virtual: false, null, null, null);
        var down = System.Net.NetworkInformation.OperationalStatus.Down;

        Assert.Equal((true, true), NetworkDiagnoser.Presence(down, State(2)));
        Assert.Equal((true, true), NetworkDiagnoser.Presence(down, null));
        Assert.Equal((true, false), NetworkDiagnoser.Presence(down, State(3)));
        Assert.False(NetworkDiagnoser.Presence(System.Net.NetworkInformation.OperationalStatus.NotPresent, null).There);
    }

    [Theory]
    [InlineData("546CEB2AF4BD", "54-6C-EB-2A-F4-BD")]
    [InlineData("000000000000", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("not an address", null)]
    public void AnAddressWithoutSeparatorsIsRead(string? text, string? expected) =>
        Assert.Equal(expected, JumpBag.Core.Insight.HardwareAddress.Parse(text));

    [Fact]
    public void DhcpFailureSuggestsReconnecting()
    {
        var o = Healthy(Adapter(ipv4: ["169.254.10.20"], gateways: []));

        var broken = FirstBroken(NetworkDiagnoser.Evaluate(o));

        Assert.Equal("ip", broken.Layer);
        Assert.Equal("network.adapter.restart", Assert.Single(broken.Fixes).Action);
    }

    [Fact]
    public void AFixedApipaAddressSuggestsSwitchingToAutomatic()
    {
        var o = Healthy(Adapter(dhcp: false, ipv4: ["169.254.77.77"], gateways: []));

        var fix = Assert.Single(FirstBroken(NetworkDiagnoser.Evaluate(o)).Fixes);

        Assert.Equal("network.ip.automatic", fix.Action);
        Assert.Equal("jumpbag run network.ip.automatic adapter=Wi-Fi", fix.Command);
    }

    [Fact]
    public void ARouterThatIgnoresPingsIsNotAProblemWhenTrafficPasses()
    {
        var o = Healthy() with { Gateway = new PingSummary("192.168.1.1", 4, 0, null, null) };

        var gateway = Layer(NetworkDiagnoser.Evaluate(o), "gateway");

        Assert.Equal("ok", gateway.Status);
        Assert.Contains("doesn't answer pings", gateway.Findings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ARouterThatOnlyAnswersArpIsThereEvenWhenNothingPastItAnswers()
    {
        var o = Healthy() with
        {
            Gateway = new PingSummary("192.168.1.1", 4, 0, null, null, AnswersArp: true),
            Dns = new DnsChecks([new("192.168.1.1", false, "no reply", 0, null)], [], [new("1.1.1.1", false, "no reply", 0, null)], false, null),
            Internet = new InternetChecks(false, new HttpCheck("failed", "timed out", null), null, null, null),
        };

        var layers = NetworkDiagnoser.Evaluate(o);

        Assert.Equal("ok", Layer(layers, "gateway").Status);
        Assert.Equal("internet", FirstBroken(layers).Layer);
    }

    [Fact]
    public void ADeadRouterFailsTheGateway()
    {
        var o = Healthy() with
        {
            Gateway = new PingSummary("192.168.1.1", 4, 0, null, null),
            Dns = new DnsChecks([new("192.168.1.1", false, "no reply", 0, null)], [], [new("1.1.1.1", false, "no reply", 0, null)], false, null),
            Internet = new InternetChecks(false, new HttpCheck("failed", "timed out", null), null, null, null),
        };

        Assert.Equal("gateway", FirstBroken(NetworkDiagnoser.Evaluate(o)).Layer);
    }

    [Fact]
    public void BrokenFixedDnsSuggestsGoingBackToTheRoutersDns()
    {
        var o = Healthy(Adapter(dns: ["192.0.2.53"], staticDns: ["192.0.2.53"])) with
        {
            Dns = new DnsChecks([new("192.0.2.53", false, "no reply", 0, null)], [Good], [new("1.1.1.1", true, "ok", 2, 8)], false, null),
            Internet = new InternetChecks(true, new HttpCheck("failed", "NameResolutionError", null), null, null, null),
        };

        var layers = NetworkDiagnoser.Evaluate(o);
        var broken = FirstBroken(layers);

        Assert.Equal("dns", broken.Layer);
        Assert.Equal("network.dns.automatic", Assert.Single(broken.Fixes).Action);
        Assert.Equal("skipped", Layer(layers, "internet").Status); // a consequence of DNS, not its own problem
    }

    [Fact]
    public void NeverSuggestsPublicServersThatDidntAnswer()
    {
        // Fixed DNS servers are set, and neither those, the router's own, nor the public ones answer.
        var o = Healthy(Adapter(staticDns: ["192.0.2.53"])) with
        {
            Dns = new DnsChecks([new("192.0.2.53", false, "no reply", 0, null)], [new("192.168.1.1", false, "no reply", 0, null)], [new("1.1.1.1", false, "no reply", 0, null)], false, null),
        };

        Assert.Empty(FirstBroken(NetworkDiagnoser.Evaluate(o)).Fixes);
    }

    [Fact]
    public void SaysThatPublicServersWorkOnlyWhenTheyAnswered()
    {
        var o = Healthy() with
        {
            Dns = new DnsChecks([new("192.168.1.1", false, "no reply", 0, null)], [], [new("1.1.1.1", false, "no reply", 0, null)], false, null),
        };

        var finding = Assert.Single(FirstBroken(NetworkDiagnoser.Evaluate(o)).Findings, f => f.Contains("don't work", StringComparison.Ordinal));

        Assert.DoesNotContain("Public DNS servers do,", finding, StringComparison.Ordinal);
        Assert.Contains("Public DNS servers don't answer either", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void BrokenRouterDnsSuggestsPublicServers()
    {
        var o = Healthy() with
        {
            Dns = new DnsChecks([new("192.168.1.1", true, "server failure", 0, 30)], [], [new("1.1.1.1", true, "ok", 2, 8)], false, null),
        };

        var fix = Assert.Single(FirstBroken(NetworkDiagnoser.Evaluate(o)).Fixes);

        Assert.Equal("network.dns.servers.set", fix.Action);
        Assert.Equal("1.1.1.1,8.8.8.8", fix.Parameters["servers"]);
    }

    [Fact]
    public void NothingPastTheRouterIsAnInternetProblemNotADnsOne()
    {
        var o = Healthy() with
        {
            Dns = new DnsChecks([new("192.168.1.1", true, "server failure", 0, 30)], [], [new("1.1.1.1", false, "no reply", 0, null)], false, null),
            Internet = new InternetChecks(false, new HttpCheck("failed", "timed out", null), null, null, null),
        };

        var layers = NetworkDiagnoser.Evaluate(o);

        Assert.Equal("skipped", Layer(layers, "dns").Status);
        Assert.Equal("internet", FirstBroken(layers).Layer);
        Assert.Contains("internet provider", FirstBroken(layers).Findings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void RecognizesASignInPortal()
    {
        var o = Healthy() with { Internet = new InternetChecks(true, new HttpCheck("captive-portal", "HTTP 302", 40), null, null, null) };

        Assert.Contains("sign-in", FirstBroken(NetworkDiagnoser.Evaluate(o)).Findings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void BlamesAFirewallRuleThatBlocksTheWebAndOffersToTurnItOff()
    {
        var rule = new FirewallRule("agent-test-block", "Block web", "TCP", null, null, "*", "80,443", null, AppliesToAllPrograms: true, BlocksWeb: true, BlocksDns: false);
        var o = Healthy() with
        {
            Internet = new InternetChecks(false, new HttpCheck("failed", "TimedOut", null), null, null, null),
            Firewall = new FirewallReport { Enabled = new() { ["private"] = true }, ActiveProfiles = ["private"], OutboundBlockRules = [rule] },
        };

        var broken = FirstBroken(NetworkDiagnoser.Evaluate(o));

        Assert.Equal("internet", broken.Layer);
        Assert.Contains("\"Block web\"", NetworkDiagnoser.Summarize(NetworkDiagnoser.Evaluate(o)), StringComparison.Ordinal);
        var fix = Assert.Single(broken.Fixes);
        Assert.Equal("network.firewall.block-rule.disable", fix.Action);
        Assert.Equal("agent-test-block", fix.Parameters["rule"]);
    }

    [Theory]
    [InlineData(null, "warning")] // none, or not known
    [InlineData("Another Firewall", "ok")]
    public void WindowsFirewallOffIsFineWhenAnotherOneIsOn(string? other, string status)
    {
        var o = Healthy() with { Firewall = new FirewallReport { Enabled = new() { ["private"] = false }, OtherFirewall = other } };

        Assert.Equal(status, NetworkDiagnoser.Evaluate(o)[^1].Status);
    }

    [Fact]
    public void ABrokenProxyIsFoundWhenDirectConnectionsWork()
    {
        var o = Healthy() with
        {
            Proxy = new ProxyReport { User = new UserProxy(true, "127.0.0.1:9", null, false, null, true) },
            Internet = new InternetChecks(true, WebOk, new HttpCheck("failed", "ConnectionRefused", null), null, null),
        };

        var broken = FirstBroken(NetworkDiagnoser.Evaluate(o));

        Assert.Equal("apps", broken.Layer);
        Assert.Equal("network.proxy.disable", Assert.Single(broken.Fixes).Action);
    }

    [Fact]
    public void AWorkingProxyIsOnlyMentioned()
    {
        var o = Healthy() with
        {
            Proxy = new ProxyReport { User = new UserProxy(true, "proxy.corp:8080", null, false, null, true) },
            Internet = new InternetChecks(true, WebOk, WebOk, null, null),
        };

        Assert.Equal("ok", Layer(NetworkDiagnoser.Evaluate(o), "apps").Status);
    }

    [Fact]
    public void QuotesParametersWithSpaces()
    {
        var fix = new SuggestedFix("network.dns.automatic", new() { ["adapter"] = "Ethernet 2" }, "why");
        Assert.Equal("jumpbag run network.dns.automatic \"adapter=Ethernet 2\"", fix.Command);
    }

    [Fact]
    public void CheckupTakesOnlyALayersProblemsEachWithItsOwnFix()
    {
        // The DNS layer as on the clean VM: an OK line, then a warning with a fix.
        var o = Healthy() with { Dns = Healthy().Dns with { SystemResolver = false, SystemResolverMs = null } };
        var diagnosis = new NetworkDiagnosis { Layers = NetworkDiagnoser.Evaluate(o) };
        var json = System.Text.Json.Nodes.JsonNode.Parse(JumpBag.Core.Insight.InsightJson.Serialize(diagnosis))!;
        var source = new Checkup.Checkup.Source("network", "diagnose_network", TimeSpan.FromSeconds(5), () => new object());

        var report = Checkup.Checkup.Build([(source, json)], [], [], DateTimeOffset.Now, 1);

        var finding = Assert.Single(report.Findings, f => f.Area == "network");
        Assert.StartsWith("Windows' DNS client fails", finding.Text, StringComparison.Ordinal);
        Assert.Equal("warning", finding.Severity);
        Assert.Equal(["network.dns.flush"], finding.Actions);
        Assert.StartsWith("DNS works", Layer(diagnosis.Layers, "dns").Findings[0], StringComparison.Ordinal); // diagnose_network still says it
    }

    [Fact]
    public void CheckupKeepsTheNotesThatExplainAProblem()
    {
        // Wi-Fi turned off: the adapter layer fails, and a note after the failure says why.
        var o = Healthy() with { Adapters = [Adapter(enabled: false, connected: false, primary: false)] };
        var diagnosis = new NetworkDiagnosis { Layers = NetworkDiagnoser.Evaluate(o) };
        var json = System.Text.Json.Nodes.JsonNode.Parse(JumpBag.Core.Insight.InsightJson.Serialize(diagnosis))!;
        var source = new Checkup.Checkup.Source("network", "diagnose_network", TimeSpan.FromSeconds(5), () => new object());

        var report = Checkup.Checkup.Build([(source, json)], [], [], DateTimeOffset.Now, 1);

        var finding = Assert.Single(report.Findings, f => f.Area == "network");
        Assert.StartsWith("No network connection", finding.Text, StringComparison.Ordinal);
        Assert.Contains("is turned off in Windows", finding.Text, StringComparison.Ordinal);
        Assert.Equal("problem", finding.Severity);
    }

    [Fact]
    public async Task ASingleMissedLookupIsTriedOnceMore()
    {
        var limits = new List<TimeSpan>();
        var answers = new Queue<(bool?, double?)>([(false, null), (true, 40)]);

        var result = await NetworkDiagnoser.ResolveWithRetryAsync(limit =>
        {
            limits.Add(limit);
            return Task.FromResult(answers.Dequeue());
        });

        Assert.Equal((true, 40), result);
        Assert.Equal([TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(3)], limits);
    }

    [Fact]
    public async Task TwoMissedLookupsFailAndAnAnswerIsntAskedAgain()
    {
        var calls = 0;
        Assert.Equal((false, null), await NetworkDiagnoser.ResolveWithRetryAsync(_ =>
        {
            calls++;
            return Task.FromResult<(bool?, double?)>((false, null));
        }));
        Assert.Equal(2, calls);

        calls = 0;
        Assert.Equal((true, 12), await NetworkDiagnoser.ResolveWithRetryAsync(_ =>
        {
            calls++;
            return Task.FromResult<(bool?, double?)>((true, 12));
        }));
        Assert.Equal(1, calls);
    }
}
