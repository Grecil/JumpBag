using System.Dynamic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using JumpBag.Core.Network;

namespace JumpBag.Core.Tests;

/// <summary>Networks that work in an unusual way: a VPN without a router address, only a proxy, only encrypted DNS.</summary>
public sealed class NetworkUnusualTests
{
    private static NetworkAdapter Adapter(string name, string kind, bool primary, string ip = "10.8.0.2", string[]? gateways = null, bool? dhcp = false) =>
        new(name, $"{name} adapter", kind, true, true, 100, dhcp, [ip], NetworkDiagnoser.IsApipa(ip), false, [.. gateways ?? []], ["10.8.0.1"], ["10.8.0.1"], [], null, null, primary);

    private static readonly NetworkAdapter Vpn = Adapter("home-wg", "vpn", primary: true);
    private static readonly NetworkAdapter Wifi = Adapter("Wi-Fi", "wifi", primary: false, "192.168.1.20", ["192.168.1.1"], dhcp: true);

    private static readonly HttpCheck Ok = new("ok", null, 60);
    private static readonly HttpCheck TimedOut = new("failed", "timed out", null);
    private static readonly DnsAnswer Dead = new("10.8.0.1", false, "no reply", 0, null);
    private static readonly UserProxy NoProxy = new(false, null, null, false, null, true);
    private static readonly UserProxy Proxy = new(true, "proxy.corp:8080", null, false, null, false);

    private static NetworkDiagnoser.Observations Network(NetworkAdapter primary, DnsChecks dns, InternetChecks internet, UserProxy? proxy = null) => new(
        [primary, .. primary == Vpn ? new[] { Wifi } : []],
        null,
        null,
        dns,
        internet,
        new ProxyReport { User = proxy ?? NoProxy },
        new FirewallReport(),
        new HostsReport(0, 0, []),
        AddressConflicts: 0);

    private static readonly DnsChecks DnsWorks = new([new("10.8.0.1", true, "ok", 2, 12)], [], [new("1.1.1.1", true, "ok", 2, 8)], true, 15);
    private static readonly DnsChecks DnsDead = new([Dead], [], [new("1.1.1.1", false, "no reply", 0, null)], false, null);

    private static LayerResult Layer(List<LayerResult> layers, string name) => layers.Single(l => l.Layer == name);

    private static IEnumerable<string> Fixes(List<LayerResult> layers) => layers.SelectMany(l => l.Fixes).Select(f => f.Action);

    [Fact]
    public void AVpnWithoutARouterAddressWorks()
    {
        var layers = NetworkDiagnoser.Evaluate(Network(Vpn, DnsWorks, new InternetChecks(true, Ok, null, null, null)));

        Assert.DoesNotContain(layers, l => l.Status is "failed" or "warning");
        Assert.Contains("no router address, which is normal for a VPN", Layer(layers, "ip").Findings[0], StringComparison.Ordinal);
        Assert.Empty(Fixes(layers));
    }

    [Fact]
    public void ABrokenVpnIsNamedAndItsAdapterIsLeftAlone()
    {
        var layers = NetworkDiagnoser.Evaluate(Network(Vpn, DnsDead, new InternetChecks(false, TimedOut, null, null, null)));

        var broken = layers.First(l => l.Status == "failed");
        Assert.Equal("internet", broken.Layer);
        Assert.Contains(broken.Findings, f => f.Contains("Disconnect the VPN", StringComparison.Ordinal));
        Assert.Empty(Fixes(layers)); // restarting its adapter or changing its DNS would break the VPN's own setup

        var dns = NetworkDiagnoser.Evaluate(Network(Vpn, DnsDead with { Public = [new("1.1.1.1", true, "ok", 2, 8)] }, new InternetChecks(true, TimedOut, null, null, null)));
        Assert.Equal("dns", dns.First(l => l.Status == "failed").Layer);
        Assert.Empty(Fixes(dns));
        Assert.Contains(Layer(dns, "dns").Findings, f => f.Contains("in the VPN's own app", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAdapterWithoutARouterStillFailsWhenNothingAnswers()
    {
        var wired = Adapter("Ethernet", "ethernet", primary: true, "192.168.1.20");

        var broken = NetworkDiagnoser.Evaluate(Network(wired, DnsDead, new InternetChecks(false, TimedOut, null, null, null))).First(l => l.Status == "failed");
        Assert.Equal(("ip", "network.ip.automatic"), (broken.Layer, Assert.Single(broken.Fixes).Action));

        // A direct link, such as a phone or a modem that Windows dials: the internet answers, so nothing is broken.
        Assert.DoesNotContain(NetworkDiagnoser.Evaluate(Network(wired, DnsWorks, new InternetChecks(true, Ok, null, null, null))), l => l.Status == "failed");
    }

    [Fact]
    public void ANetworkWithOnlyAProxyWorks()
    {
        var office = Adapter("Ethernet", "ethernet", primary: true, "10.20.0.5", ["10.20.0.1"], dhcp: true);
        var dns = new DnsChecks([new("10.20.0.2", true, "name does not exist", 0, 3)], [], [new("1.1.1.1", false, "no reply", 0, null)], false, null);

        var layers = NetworkDiagnoser.Evaluate(Network(office, dns, new InternetChecks(false, TimedOut, Ok, null, null), Proxy));

        Assert.DoesNotContain(layers, l => l.Status == "failed");
        Assert.Contains("through the proxy (proxy.corp:8080)", Layer(layers, "internet").Findings[0], StringComparison.Ordinal);
        Assert.Contains("programs that don't use the proxy", Layer(layers, "internet").Findings[0], StringComparison.Ordinal);
        Assert.Contains("The proxy looks names up itself", Layer(layers, "dns").Findings[0], StringComparison.Ordinal);
        Assert.Empty(Fixes(layers));

        // When the proxy fails too, it's a real problem.
        Assert.Equal("internet", NetworkDiagnoser.Evaluate(Network(office, dns, new InternetChecks(false, TimedOut, TimedOut, null, null), Proxy)).First(l => l.Status == "failed").Layer);
    }

    [Fact]
    public void ANetworkWithOnlyEncryptedDnsWorks()
    {
        var home = Adapter("Ethernet", "ethernet", primary: true, "192.168.1.20", ["192.168.1.1"], dhcp: true);
        var plainBlocked = new DnsChecks([new("1.1.1.1", false, "no reply", 0, null)], [], [new("1.1.1.1", false, "no reply", 0, null)], true, 15);
        var internet = new InternetChecks(true, Ok, null, null, null);

        var layers = NetworkDiagnoser.Evaluate(Network(home, plainBlocked with { WithoutCache = true }, internet) with { Doh = [new("1.1.1.1", "https://cloudflare-dns.com/dns-query", "encrypted only")] });
        Assert.Equal("ok", Layer(layers, "dns").Status);
        Assert.Contains("over HTTPS", Layer(layers, "dns").Findings[0], StringComparison.Ordinal);
        Assert.Empty(Fixes(layers));

        // Windows can still know an answer from before. Only a fresh lookup proves that names work.
        Assert.Equal("failed", Layer(NetworkDiagnoser.Evaluate(Network(home, plainBlocked with { WithoutCache = false }, internet)), "dns").Status);
    }

    [Theory]
    [InlineData("text/html; charset=klingon-8")]
    [InlineData("text/html; charset=\"windows-874\"")]
    [InlineData("text/html; charset=")]
    public async Task ASignInPageInAnyEncodingIsStillASignInPage(string contentType)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: 12\r\nConnection: close\r\n\r\n<html>?????>"));
        });

        var check = await NetworkDiagnoser.WebAsync(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/connecttest.txt"), useSystemProxy: false);

        await server;
        Assert.Equal("captive-portal", check!.Result);
    }

    [Fact]
    public async Task WindowsCanBeAskedWithoutItsCache()
    {
        Assert.False(await Task.Run(() => DnsProbe.ResolvesWithoutCache("no-such-name.invalid")));
    }

    private static dynamic Rule(Action<dynamic>? change = null)
    {
        dynamic rule = new ExpandoObject();
        (rule.Name, rule.ApplicationName, rule.serviceName, rule.Protocol) = ("Block", (string?)null, (string?)null, 256);
        (rule.RemoteAddresses, rule.RemotePorts, rule.LocalAddresses, rule.LocalPorts) = ("*", "*", "*", "*");
        (rule.Grouping, rule.LocalAppPackageId, rule.LocalUserAuthorizedList, rule.InterfaceTypes, rule.Interfaces) = ((string?)null, (string?)null, (string?)null, "All", null);
        change?.Invoke(rule);
        return rule;
    }

    [Fact]
    public void ARuleForOneStoreAppIsNotForAllPrograms()
    {
        FirewallRule everything = FirewallRules.Describe(Rule());
        Assert.True(everything is { AppliesToAllPrograms: true, BlocksWeb: true, BlocksDns: true });

        FirewallRule app = FirewallRules.Describe(Rule(r => r.LocalAppPackageId = "S-1-15-2-2434737943-167758768"));
        Assert.True(app is { AppliesToAllPrograms: false, BlocksWeb: false, BlocksDns: false });

        // Only for some traffic: one local address, one kind of adapter, or some users.
        FirewallRule partly = FirewallRules.Describe(Rule(r => r.InterfaceTypes = "Wireless"));
        FirewallRule address = FirewallRules.Describe(Rule(r => r.LocalAddresses = "10.0.0.5"));
        FirewallRule users = FirewallRules.Describe(Rule(r => r.LocalUserAuthorizedList = "O:LSD:(A;;CC;;;S-1-5-21-1-2-3-1001)"));
        Assert.False(partly.BlocksWeb || address.BlocksWeb || users.BlocksWeb);
    }

    [Fact]
    public async Task ASlowUploadCountsWhatWasSent()
    {
        // A line too slow to finish even one upload in the time.
        var content = new NetworkBenchmarker.CountedUpload(new byte[5_000_000]);
        using var stop = new CancellationTokenSource();
        await using var slow = new SlowStream(stop, after: 300_000);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => content.CopyToAsync(slow, stop.Token));

        Assert.InRange(content.Sent, 200_000, 400_000);
        Assert.Equal(5_000_000, content.Headers.ContentLength);
    }

    private sealed class SlowStream(CancellationTokenSource stop, int after) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Length >= after)
                stop.Cancel();
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
