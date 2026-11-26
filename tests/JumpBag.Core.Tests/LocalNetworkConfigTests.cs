using JumpBag.Core.Network;

namespace JumpBag.Core.Tests;

/// <summary>Reserved ports, DNS over HTTPS and VPN routes: what the connectivity ladder didn't see.</summary>
public sealed class LocalNetworkConfigTests
{
    private static NetworkAdapter Adapter(string name, string kind, string ip = "192.168.1.20", bool primary = false) =>
        new(name, $"{name} adapter", kind, true, true, 866, true, [ip], false, false, ["192.168.1.1"], ["192.168.1.1"], [], ["192.168.1.1"], null, null, primary);

    private static NetworkDiagnoser.Observations Healthy(PortExclusions? ports = null, List<DohServer>? doh = null, RouteReport? routes = null, bool systemResolver = true) => new(
        [Adapter("Wi-Fi", "wifi", primary: true)],
        new WifiLink("Wi-Fi", 85, -50, "5 GHz", 36, "802.11ac (Wi-Fi 5)", 866, 866, "WPA2-Personal"),
        new PingSummary("192.168.1.1", 4, 4, 2, 3),
        new DnsChecks([new("192.168.1.1", true, "ok", 2, 12)], [], [new("1.1.1.1", true, "ok", 2, 8)], systemResolver, 15),
        new InternetChecks(true, new HttpCheck("ok", null, 60), null, null, null),
        new ProxyReport { User = new UserProxy(false, null, null, false, null, true) },
        new FirewallReport { Enabled = new() { ["private"] = true }, ActiveProfiles = ["private"] },
        new HostsReport(0, 0, []),
        AddressConflicts: 0,
        Ports: ports,
        Doh: doh,
        Routes: routes);

    private static List<string> Apps(NetworkDiagnoser.Observations o) => NetworkDiagnoser.Evaluate(o).Single(l => l.Layer == "apps").Findings;

    // ----- ports -----

    private const string Excluded = """

        Protokoll tcp Portausschlussbereiche

        Startport    Endport
        ----------    --------
              2869        2869
              5357        5357
              4990        5089
             50000       50059     *

        * - Verwaltete Portausschlüsse.
        """;

    [Fact]
    public void ReadsReservedRangesInAnyLanguage()
    {
        var ports = LocalNetworkConfig.ParsePorts(Excluded, "Startport       : 1024\nAnzahl der Ports : 64511\n");

        Assert.Equal(4, ports.Ranges.Count);
        Assert.True(ports.Ranges[^1].Administered);
        Assert.Equal(1024, ports.DynamicStart);
        Assert.Equal([5000, 5001], ports.ReservedCommonPorts);
    }

    [Fact]
    public void ExplainsReservedDevPortsAndALoweredDynamicRange()
    {
        var findings = Apps(Healthy(ports: LocalNetworkConfig.ParsePorts(Excluded, "Start Port : 1024\nNumber of Ports : 64511\n")));

        Assert.Contains(findings, f => f.Contains("5000, 5001", StringComparison.Ordinal) && f.Contains("10013", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("starts at 1024", StringComparison.Ordinal));
    }

    // ----- DNS over HTTPS -----

    private static readonly Dictionary<string, (string Template, bool Auto, bool Fallback)> Templates = new()
    {
        ["1.1.1.1"] = ("https://cloudflare-dns.com/dns-query", false, false),
        ["8.8.8.8"] = ("https://dns.google/dns-query", true, true),
        ["9.9.9.9"] = ("https://dns.quad9.net/dns-query", false, false),
    };

    [Fact]
    public void DohCountsOnlyWhenTurnedOn()
    {
        // 9.9.9.9 has a template but nothing turns it on; 1.1.1.1 is on in the adapter's Settings.
        var doh = LocalNetworkConfig.DohFor(["1.1.1.1", "8.8.8.8", "9.9.9.9", "192.168.1.1"], Templates, new HashSet<string> { "1.1.1.1" });

        Assert.Equal(["1.1.1.1 encrypted only", "8.8.8.8 encrypted, plain allowed"], doh.Select(d => $"{d.Server} {d.Mode}"));
    }

    [Fact]
    public void EncryptedOnlyDohExplainsWindowsLookupsFailingWhilePlainDnsWorks()
    {
        var dns = NetworkDiagnoser.Evaluate(Healthy(doh: [new DohServer("1.1.1.1", "https://cloudflare-dns.com/dns-query", "encrypted only")], systemResolver: false))
            .Single(l => l.Layer == "dns");

        Assert.Contains(dns.Findings, f => f.Contains("only over HTTPS", StringComparison.Ordinal));
        Assert.DoesNotContain(dns.Fixes, f => f.Action == "network.dns.flush"); // flushing the cache wouldn't help
    }

    // ----- routes -----

    private static readonly List<NetworkAdapter> HomeAndVpn = [Adapter("Wi-Fi", "wifi", primary: true), Adapter("WireGuard", "vpn", ip: "10.8.0.2")];
    private static readonly Dictionary<string, int> Metrics = new() { ["Wi-Fi"] = 35, ["WireGuard"] = 5, ["Ethernet"] = 25 };
    private static readonly List<(string Alias, string Address, int Length)> Addresses = [("Wi-Fi", "192.168.1.20", 24), ("WireGuard", "10.8.0.2", 24)];

    [Theory]
    [InlineData("192.168.1.0/24", true)] // the same network: the VPN takes it over
    [InlineData("192.168.1.128/25", true)] // part of it, more specific: the VPN wins there
    [InlineData("192.168.0.0/16", false)] // wider: the LAN's own route is more specific and still wins
    [InlineData("10.20.0.0/16", false)] // elsewhere
    public void FlagsVpnRoutesThatTakeOverTheLocalNetwork(string vpnPrefix, bool overlaps)
    {
        var report = LocalNetworkConfig.AnalyseRoutes(HomeAndVpn, [("0.0.0.0/0", "Wi-Fi", 0), (vpnPrefix, "WireGuard", 0)], Metrics, Addresses);

        Assert.Equal(overlaps, report.Overlaps.Count == 1);
    }

    [Fact]
    public void SeesAFullTunnelMadeOfTwoHalfRoutes()
    {
        var report = LocalNetworkConfig.AnalyseRoutes(HomeAndVpn, [("0.0.0.0/0", "Wi-Fi", 0), ("0.0.0.0/1", "WireGuard", 0), ("128.0.0.0/1", "WireGuard", 0)], Metrics, Addresses);

        Assert.Equal(["WireGuard"], report.FullTunnelVpns);
        Assert.Empty(report.Overlaps); // /1 routes are wider than the LAN
        Assert.Contains(Apps(Healthy(routes: report)), f => f.Contains("All internet traffic goes through the VPN (WireGuard)", StringComparison.Ordinal));
    }

    [Fact]
    public void WarnsWhenTwoVpnsFightOverTheDefaultRoute()
    {
        List<NetworkAdapter> adapters = [.. HomeAndVpn, Adapter("Zscaler", "vpn", ip: "100.64.0.2")];
        var report = LocalNetworkConfig.AnalyseRoutes(adapters, [("0.0.0.0/0", "Wi-Fi", 0), ("0.0.0.0/0", "Zscaler", 1), ("0.0.0.0/1", "WireGuard", 0), ("128.0.0.0/1", "WireGuard", 0)], Metrics, Addresses);

        Assert.Contains(Apps(Healthy(routes: report)), f => f.Contains("2 VPNs each try to carry all traffic", StringComparison.Ordinal));
    }

    [Fact]
    public void WarnsWhenWifiBeatsPluggedInEthernet()
    {
        List<NetworkAdapter> adapters = [Adapter("Wi-Fi", "wifi", primary: true), Adapter("Ethernet", "ethernet", ip: "192.168.1.21")];
        var metrics = new Dictionary<string, int> { ["Wi-Fi"] = 5, ["Ethernet"] = 25 };
        var report = LocalNetworkConfig.AnalyseRoutes(adapters, [("0.0.0.0/0", "Wi-Fi", 0), ("0.0.0.0/0", "Ethernet", 0)], metrics, []);

        Assert.Equal(["Wi-Fi", "Ethernet"], report.DefaultRoutes.Select(r => r.Adapter));
        Assert.Contains(Apps(Healthy(routes: report)), f => f.Contains("Ethernet (Ethernet) is plugged in", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOrdinaryHomeNetworkSaysNothing()
    {
        var report = LocalNetworkConfig.AnalyseRoutes([Adapter("Wi-Fi", "wifi", primary: true)], [("0.0.0.0/0", "Wi-Fi", 0), ("192.168.1.0/24", "Wi-Fi", 256)], Metrics, Addresses);
        var findings = Apps(Healthy(ports: LocalNetworkConfig.ParsePorts("      50000       50059     *", "Start Port : 49152\nNumber of Ports : 16384"), routes: report));

        Assert.Equal(["No proxy, VPN or firewall rule is in the way."], findings);
    }
}
