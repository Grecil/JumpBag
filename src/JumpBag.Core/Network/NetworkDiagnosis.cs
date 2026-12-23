using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Network;

/// <summary>A network adapter as the diagnosis sees it.</summary>
public sealed record NetworkAdapter(
    string Name,
    string Description,
    string Kind,
    bool Enabled,
    bool Connected,
    long? LinkSpeedMbps,
    bool? DhcpEnabled,
    List<string> Ipv4,
    bool Apipa,
    bool GlobalIpv6,
    List<string> Gateways,
    List<string> DnsServers,
    List<string> StaticDnsServers,
    List<string> AutomaticDnsServers,
    string? DriverVersion,
    string? DriverDate,
    bool Primary,
    string? MacAddress = null);

/// <summary>Pings to the router; when none come back, whether it still answers ARP on the local network.</summary>
public sealed record PingSummary(string Target, int Sent, int Received, double? AverageMs, double? MaxMs, bool? AnswersArp = null)
{
    public int LossPercent => Sent == 0 ? 0 : (int)Math.Round(100.0 * (Sent - Received) / Sent);
}

/// <summary>An HTTP check: ok, captive-portal (the network wants a sign-in), failed, or skipped.</summary>
public sealed record HttpCheck(string Result, string? Detail, double? Milliseconds);

public sealed record DnsChecks(List<DnsAnswer> Configured, List<DnsAnswer> AutomaticServers, List<DnsAnswer> Public, bool? SystemResolver, double? SystemResolverMs)
{
    /// <summary>Whether Windows' DNS client gets a fresh answer. Only asked when the DNS servers don't answer and Windows still does.</summary>
    public bool? WithoutCache { get; init; }
}

public sealed record InternetChecks(bool? TcpByAddress, HttpCheck Web, HttpCheck? WebThroughProxy, HttpCheck? Ipv6, int? PathMtu);

/// <summary>A fix the network pack can make. The model proposes it; the engine runs it as a transaction.</summary>
public sealed record SuggestedFix(string Action, Dictionary<string, string> Parameters, string Why)
{
    public string Command => string.Join(' ', new[] { "jumpbag run", Action }
        .Concat(Parameters.Select(p => p.Value.Contains(' ', StringComparison.Ordinal) ? $"\"{p.Key}={p.Value}\"" : $"{p.Key}={p.Value}")));
}

/// <summary>One rung of the ladder: ok, warning, failed, or skipped (a lower layer failed, or it doesn't apply).</summary>
public sealed record LayerResult(string Layer, string Status, List<string> Findings, List<SuggestedFix> Fixes)
{
    /// <summary>The findings that are problems (warnings and failures, not what was seen working), each with the actions that fix it.</summary>
    public List<LayerProblem> Problems { get; init; } = [];
}

/// <summary>One of a layer's findings that is a problem: warning or failed, and the actions suggested for it.</summary>
public sealed record LayerProblem(string Severity, string Text, List<string> Fixes)
{
    /// <summary>The notes that follow it in its layer and explain it (which adapter is off, a VPN, who manages a rule).</summary>
    public List<string> Details { get; init; } = [];
}

public sealed record NetworkDiagnosis
{
    public DateTimeOffset CollectedAt { get; init; }
    public string Summary { get; init; } = "";
    public string? FirstBrokenLayer { get; init; }
    public List<LayerResult> Layers { get; init; } = [];

    /// <summary>Fixes for the first broken layer. Make one change at a time, then diagnose again.</summary>
    public List<SuggestedFix> Fixes { get; init; } = [];

    public List<NetworkAdapter> Adapters { get; init; } = [];
    public WifiLink? Wifi { get; init; }
    public PingSummary? Gateway { get; init; }
    public DnsChecks? Dns { get; init; }
    public InternetChecks? Internet { get; init; }
    public ProxyReport? Proxy { get; init; }
    public FirewallReport? Firewall { get; init; }
    public HostsReport? Hosts { get; init; }
    public int AddressConflicts { get; init; }

    /// <summary>TCP port ranges Windows reserves for itself, and common dev ports among them.</summary>
    public PortExclusions? ReservedPorts { get; init; }

    /// <summary>The main adapter's DNS servers that Windows reaches over HTTPS.</summary>
    public List<DohServer> DnsOverHttps { get; init; } = [];

    /// <summary>Default routes with their effective metrics, and VPN routes covering a local network.</summary>
    public RouteReport? Routes { get; init; }

    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// The network diagnosis ladder: adapter, Wi-Fi link, IP address, gateway, DNS, internet, then proxy,
/// VPN and firewall. All checks are plain code and read-only; they send pings, DNS queries and HTTP
/// requests to the router, public DNS servers and Microsoft's connectivity check, and change nothing.
/// </summary>
public static partial class NetworkDiagnoser
{
    public static readonly string[] LayerOrder = ["adapter", "wifi", "ip", "gateway", "dns", "internet", "apps"];

    private static readonly Uri WebCheck = new("http://www.msftconnecttest.com/connecttest.txt");
    private static readonly Uri Ipv6Check = new("http://ipv6.msftconnecttest.com/connecttest.txt");
    private const string WebCheckBody = "Microsoft Connect Test";

    internal sealed record Observations(
        List<NetworkAdapter> Adapters,
        WifiLink? Wifi,
        PingSummary? Gateway,
        DnsChecks Dns,
        InternetChecks Internet,
        ProxyReport Proxy,
        FirewallReport Firewall,
        HostsReport Hosts,
        int AddressConflicts,
        PortExclusions? Ports = null,
        List<DohServer>? Doh = null,
        RouteReport? Routes = null);

    public static NetworkDiagnosis Run(bool deep = false)
    {
        var notes = new List<string>();
        var adapters = Adapters(notes);
        var primary = adapters.FirstOrDefault(a => a.Primary);
        var proxy = ProxySettings.Read();
        var firewall = FirewallRules.Read();
        notes.AddRange(firewall.Notes);
        var hosts = HostsFile.Read();
        var conflicts = AddressConflicts(days: 7, notes);
        var wifi = primary?.Kind == "wifi" ? WifiCollector.CurrentLink(notes) : null;

        var skipped = new HttpCheck("skipped", "no network connection", null);
        PingSummary? gateway = null;
        var dns = new DnsChecks([], [], [], null, null);
        var internet = new InternetChecks(null, skipped, null, null, null);

        if (primary is not null)
        {
            // IPv4 first: it's what most home routers answer on.
            var router = primary.Gateways.Select(IPAddress.Parse).OrderBy(g => g.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault();
            var gatewayTask = router is null ? Task.FromResult<PingSummary?>(null) : PingAsync(router, deep ? 10 : 4);
            var configuredTask = DnsProbe.QueryAllAsync(primary.DnsServers.Select(IPAddress.Parse));
            var automaticTask = primary.StaticDnsServers.Count > 0
                ? DnsProbe.QueryAllAsync(primary.AutomaticDnsServers.Select(IPAddress.Parse))
                : Task.FromResult(new List<DnsAnswer>());
            var publicTask = DnsProbe.QueryAllAsync(DnsProbe.PublicResolvers);
            var systemTask = SystemResolveAsync();
            var tcpTask = TcpByAddressAsync();
            var webTask = WebAsync(WebCheck, useSystemProxy: false);
            var proxiedTask = proxy.User?.Configured == true ? WebAsync(WebCheck, useSystemProxy: true) : Task.FromResult<HttpCheck?>(null);
            var ipv6Task = primary.GlobalIpv6 && primary.Gateways.Any(g => g.Contains(':', StringComparison.Ordinal))
                ? WebAsync(Ipv6Check, useSystemProxy: false)
                : Task.FromResult<HttpCheck?>(null);
            var mtuTask = deep ? PathMtuAsync(DnsProbe.PublicResolvers[0]) : Task.FromResult<int?>(null);

            Task.WaitAll(gatewayTask, configuredTask, automaticTask, publicTask, systemTask, tcpTask, webTask, proxiedTask, ipv6Task, mtuTask);

            gateway = gatewayTask.Result;
            dns = new DnsChecks(configuredTask.Result, automaticTask.Result, publicTask.Result, systemTask.Result.Ok, systemTask.Result.Ms);
            if (dns.SystemResolver == true && !dns.Configured.Any(a => a.Works))
                dns = dns with { WithoutCache = DnsProbe.ResolvesWithoutCache() };

            // A network can announce its proxy without any setting on this PC. Finding one takes time, so only when it matters.
            var proxied = proxiedTask.Result;
            if (proxied is null && proxy.User?.AutoDetect == true && webTask.Result!.Result != "ok")
                proxied = WebAsync(WebCheck, useSystemProxy: true).GetAwaiter().GetResult();
            internet = new InternetChecks(tcpTask.Result, webTask.Result!, proxied, ipv6Task.Result, mtuTask.Result);
        }

        var ports = LocalNetworkConfig.Ports(notes);
        var doh = LocalNetworkConfig.Doh(primary, notes);
        var routes = LocalNetworkConfig.Routes(adapters, notes);
        var observations = new Observations(adapters, wifi, gateway, dns, internet, proxy, firewall, hosts, conflicts, ports, doh, routes);
        var layers = Evaluate(observations);
        var firstBroken = layers.FirstOrDefault(l => l.Status == "failed");

        return new NetworkDiagnosis
        {
            CollectedAt = DateTimeOffset.Now,
            Summary = Summarize(layers),
            FirstBrokenLayer = firstBroken?.Layer,
            Layers = layers,
            Fixes = firstBroken?.Fixes ?? [],
            Adapters = adapters,
            Wifi = wifi,
            Gateway = gateway,
            Dns = dns,
            Internet = internet,
            Proxy = proxy,
            Firewall = firewall with { Notes = [] },
            Hosts = hosts,
            AddressConflicts = conflicts,
            ReservedPorts = ports,
            DnsOverHttps = doh,
            Routes = routes,
            Notes = notes.Distinct().ToList(),
        };
    }

    // ----- evaluation (pure: tests feed it observations) -----

    private sealed class Layer(string name)
    {
        private readonly List<string> findings = [];
        private readonly List<SuggestedFix> fixes = [];
        private readonly List<LayerProblem> problems = [];
        private int severity; // 0 ok, 1 warning, 2 failed, -1 skipped

        public bool Failed => severity == 2;

        public Layer Ok(string text)
        {
            findings.Add(text);
            return this;
        }

        public Layer Note(string text) => Ok(text);

        /// <summary>A note that says why the problem added last happened: checkup shows it with that problem.</summary>
        public Layer Explain(string text)
        {
            findings.Add(text);
            if (problems.Count > 0)
                problems[^1].Details.Add(text);
            return this;
        }

        public Layer Warn(string text)
        {
            findings.Add(text);
            problems.Add(new LayerProblem("warning", text, []));
            severity = Math.Max(severity, 1);
            return this;
        }

        public Layer Fail(string text)
        {
            findings.Add(text);
            problems.Add(new LayerProblem("failed", text, []));
            severity = 2;
            return this;
        }

        public Layer Skip(string text)
        {
            findings.Add(text);
            severity = -1;
            return this;
        }

        /// <summary>
        /// A fix for the problem added last: call it right after the Warn or Fail it fixes (Notes and Explains in
        /// between are fine), or checkup shows it beside the wrong problem.
        /// </summary>
        public Layer Fix(string action, string why, params (string Key, string Value)[] parameters)
        {
            fixes.Add(new SuggestedFix(action, parameters.ToDictionary(p => p.Key, p => p.Value), why));
            if (problems.Count > 0 && !problems[^1].Fixes.Contains(action))
                problems[^1].Fixes.Add(action); // a fix follows the problem it fixes
            return this;
        }

        public LayerResult Build() => new(name, severity switch { -1 => "skipped", 0 => "ok", 1 => "warning", _ => "failed" }, findings, fixes) { Problems = problems };
    }

    internal static List<LayerResult> Evaluate(Observations o)
    {
        var results = new List<LayerResult>();
        var primary = o.Adapters.FirstOrDefault(a => a.Primary);

        // 1. Adapter
        var adapter = new Layer("adapter");
        if (primary is null)
        {
            adapter.Fail("No network connection: no adapter is connected to a network.");
            var hardware = o.Adapters.Where(a => a.Kind is "wifi" or "ethernet" or "cellular").ToList();
            if (hardware.Count == 0)
                adapter.Explain("Windows sees no network hardware. The adapter or its driver may be missing: check Device Manager, Network adapters.");
            foreach (var a in hardware)
            {
                if (!a.Enabled)
                    adapter.Explain($"{a.Name} ({a.Description}) is turned off in Windows. Turn it on in Settings, Network & internet, Advanced network settings.");
                else if (!a.Connected)
                    adapter.Explain(a.Kind == "wifi"
                        ? $"{a.Name} is not connected to a network. Pick one from the Wi-Fi list, and check airplane mode and any Wi-Fi key or switch."
                        : $"{a.Name} has no link. Check the cable at both ends and that the router or switch is on.");
            }

            results.Add(adapter.Build());
            return SkipRest(results, "No adapter is connected.");
        }

        var speed = primary.LinkSpeedMbps is { } mbps ? $", {mbps} Mbps link" : "";
        adapter.Ok($"Connected through {primary.Name} ({primary.Description}{speed}).");
        if (primary.Kind == "vpn")
            adapter.Note("Internet traffic goes through a VPN adapter.");
        results.Add(adapter.Build());

        // 2. Wi-Fi link
        var wifi = new Layer("wifi");
        if (primary.Kind != "wifi")
            wifi.Skip("Not on Wi-Fi.");
        else if (o.Wifi is not { } link)
            wifi.Skip("Wi-Fi details were not available.");
        else
        {
            var where = link.Band is null ? $"channel {link.Channel}" : $"{link.Band} channel {link.Channel}";
            wifi.Ok(string.Create(CultureInfo.InvariantCulture, $"Signal {link.SignalPercent}% ({link.RssiDbm} dBm) on {where}, {link.Standard}, {link.ReceiveMbps:0.#} Mbps down and {link.TransmitMbps:0.#} Mbps up (link rates)."));
            if (link.SignalPercent < 40)
                wifi.Warn("The signal is weak, which causes slow speeds and drops. Move closer to the router or use a cable. get_wifi_details shows channel congestion and disconnect history.");
            else if (link.SignalPercent < 60)
                wifi.Note("The signal is fair: fine for browsing, borderline for video calls and games.");
        }

        results.Add(wifi.Build());

        // A company network can let only its proxy out. Then browsers and most apps work, and direct checks don't.
        var throughProxy = o.Internet.Web.Result != "ok" && o.Internet.WebThroughProxy?.Result == "ok";
        var beyondRouter = o.Internet.TcpByAddress == true || o.Dns.Public.Any(a => a.Works) || o.Internet.Web.Result == "ok" || throughProxy;

        // 3. IP address
        var ip = new Layer("ip");
        var usable = primary.Ipv4.Where(a => !IsApipa(a)).ToList();
        if (usable.Count == 0 && primary.Apipa && !primary.GlobalIpv6)
        {
            if (primary.DhcpEnabled == false)
            {
                AdapterFix(ip.Fail($"{primary.Name} has a fixed 169.254.x.x address, which can't reach the router."), primary,
                    "network.ip.automatic", "Switch the adapter back to getting its address from the router (DHCP). Undo restores the fixed address.");
            }
            else
            {
                AdapterFix(ip.Fail("The router gave no address: Windows asked for one (DHCP), got no answer, and fell back to a 169.254.x.x address. Restarting the router often fixes this."), primary,
                    "network.adapter.restart", "Reconnect the adapter, which asks the router for an address again.");
            }
        }
        else if (usable.Count == 0 && !primary.GlobalIpv6)
        {
            ip.Fail($"{primary.Name} has no IP address.");
            if (primary.DhcpEnabled == false)
                AdapterFix(ip, primary, "network.ip.automatic", "Get an address from the router (DHCP). Undo restores the previous settings.");
            else
                AdapterFix(ip, primary, "network.adapter.restart", "Reconnect the adapter, which asks the router for an address again.");
        }
        else if (primary.Gateways.Count == 0 && (primary.Kind == "vpn" || beyondRouter))
        {
            // A VPN or another direct link has one other end, so Windows needs no router address to use it.
            ip.Ok($"Address {(usable.Count > 0 ? string.Join(", ", usable) : "an IPv6 address")}, with no router address{(primary.Kind == "vpn" ? ", which is normal for a VPN" : ". The internet answers all the same")}.");
        }
        else if (primary.Gateways.Count == 0)
        {
            ip.Fail($"{primary.Name} has no default gateway (router address), so nothing outside the local network is reachable.");
            if (primary.DhcpEnabled == false)
                ip.Fix("network.ip.automatic", "A fixed address without a gateway is set; get the full settings from the router (DHCP). Undo restores them.", ("adapter", primary.Name));
            else
                ip.Fix("network.adapter.restart", "Reconnect the adapter, which asks the router for its settings again.", ("adapter", primary.Name));
        }
        else
        {
            var addresses = usable.Count > 0 ? string.Join(", ", usable) : "an IPv6 address";
            var source = primary.DhcpEnabled == false ? "fixed" : "from the router";
            ip.Ok($"Address {addresses} ({source}), gateway {string.Join(", ", primary.Gateways)}.");
        }

        if (o.AddressConflicts > 0)
            ip.Warn($"Windows saw {o.AddressConflicts} IP address conflict(s) in the last 7 days: another device used the same address. Usually a device with a fixed address inside the router's automatic range.");
        results.Add(ip.Build());
        if (ip.Failed)
            return SkipRest(results, "No usable IP address.");

        // 4. Gateway
        var gateway = new Layer("gateway");
        if (o.Gateway is not { } ping)
            gateway.Skip(primary.Gateways.Count == 0 ? "There is no router to test on this connection." : "The router was not tested.");
        else if (ping.Received == 0)
        {
            if (beyondRouter)
                gateway.Note($"The router ({ping.Target}) doesn't answer pings, but traffic passes through it. Some routers ignore pings; nothing to fix.");
            else if (ping.AnswersArp == true)
                gateway.Note($"The router ({ping.Target}) is there (it answers on the local network) but ignores pings.");
            else
            {
                AdapterFix(gateway.Fail($"The router ({ping.Target}) doesn't answer. Restart the router; on Wi-Fi, also check the signal."), primary,
                    "network.adapter.restart", "Reconnect the adapter to the router.");
            }
        }
        else
        {
            gateway.Ok(string.Create(CultureInfo.InvariantCulture, $"The router ({ping.Target}) answers in {ping.AverageMs:0.#} ms on average (up to {ping.MaxMs:0} ms)."));
            if (ping.LossPercent >= 10)
                gateway.Warn($"{ping.LossPercent}% of pings to the router were lost. The link is unstable: weak Wi-Fi, a bad cable, or an overloaded router.");
            var slow = primary.Kind == "wifi" ? 100 : 20;
            if (ping.AverageMs > slow)
                gateway.Warn($"The router is slow to answer (over {slow} ms). Something on the local network is saturating it, or the Wi-Fi link is poor.");
        }

        results.Add(gateway.Build());
        if (gateway.Failed)
            return SkipRest(results, "The router doesn't answer.");

        // 5. DNS
        var dns = new Layer("dns");
        var working = o.Dns.Configured.Where(a => a.Works).ToList();
        if (o.Hosts.AffectsChecks.Count > 0)
            dns.Fail($"The hosts file overrides names Windows uses to check connectivity ({string.Join(", ", o.Hosts.AffectsChecks)}). Remove those lines from C:\\Windows\\System32\\drivers\\etc\\hosts (as administrator); security tools and \"privacy\" scripts sometimes add them.");
        if (o.Dns.Configured.Count == 0)
        {
            dns.Fail($"{primary.Name} has no DNS server, so names can't be looked up.");
            DnsFix(dns, primary, o.Dns);
        }
        else if (working.Count == 0)
        {
            var failures = string.Join(", ", o.Dns.Configured.Select(a => $"{a.Server} ({a.Result})"));
            if (o.Dns.WithoutCache == true)
                dns.Ok($"Windows looks names up{(o.Doh is { Count: > 0 } doh ? $" over HTTPS (DNS over HTTPS, through {doh[0].Server})" : "")}, and that works. Plain DNS gets no answer ({failures}), because this network or a firewall blocks it. Only programs that ask a DNS server themselves notice.");
            else if (throughProxy)
                dns.Ok($"The proxy looks names up itself, so browsing works. The DNS server(s) in use don't know internet names ({failures}), which is usual on a network that lets only its proxy out.");
            else if (!beyondRouter)
                dns.Skip($"No DNS server answered ({failures}), but nothing past the router answers either; see the internet layer.");
            else
            {
                var publicWorks = o.Dns.Public.Any(a => a.Works);
                dns.Fail($"The DNS server(s) in use don't work: {failures}. {(publicWorks ? "Public DNS servers do, so" : "Public DNS servers don't answer either, so this network or a firewall may block DNS (port 53), and")} names can't be looked up although the internet is reachable.");
                DnsFix(dns, primary, o.Dns);
            }
        }
        else
        {
            var fastest = working.MinBy(a => a.Milliseconds ?? double.MaxValue)!;
            dns.Ok(string.Create(CultureInfo.InvariantCulture, $"DNS works: {fastest.Server} answered in {fastest.Milliseconds:0} ms."));
            foreach (var broken in o.Dns.Configured.Where(a => !a.Works))
                dns.Warn($"DNS server {broken.Server} doesn't work ({broken.Result}). Lookups wait for it before trying the next server, which makes browsing feel slow.");
            if (fastest.Milliseconds > 300)
                dns.Warn("DNS answers are slow (over 300 ms). A faster DNS server makes every new site open quicker.");
            if (o.Dns.SystemResolver == false && o.Doh?.FirstOrDefault(d => d.Mode == "encrypted only") is { } strict)
            {
                // The probes above use plain DNS, which works; Windows itself only uses DNS over HTTPS.
                dns.Warn($"Windows looks names up only over HTTPS (DNS over HTTPS, \"encrypted only\") through {strict.Server} ({strict.Template}), and that fails although plain DNS answers. Networks with a sign-in page, and school or office filters, often block it. In Settings, Network & internet, this adapter, DNS server assignment, choose \"encrypted preferred\" or turn encryption off.");
            }
            else if (o.Dns.SystemResolver == false)
            {
                dns.Warn("Windows' DNS client fails to look names up although the servers answer. Its cache may hold stale or failed answers.")
                    .Fix("network.dns.flush", "Clear Windows' DNS cache. Harmless: answers are fetched again.");
            }
        }

        results.Add(dns.Build());

        // 6. Internet
        var internet = new Layer("internet");
        var web = o.Internet.Web;
        var webRules = o.Firewall.OutboundBlockRules.Where(r => r.BlocksWeb).ToList();
        if (throughProxy)
        {
            var server = o.Proxy.User is { ManualProxy: true, Server: { } name } ? name : "which the network or a setup script names";
            internet.Ok($"The internet is reachable through the proxy ({server}). Direct connections don't get out, so programs that don't use the proxy can't connect.");
        }
        else if (o.Internet.TcpByAddress == false && web.Result != "ok")
        {
            if (o.Firewall.BlockOutboundByDefault.Count > 0)
                internet.Fail($"Windows Firewall blocks outgoing connections by default on the {string.Join(" and ", o.Firewall.BlockOutboundByDefault)} profile, so only programs with an allow rule get out. Undo that in Windows Defender Firewall with Advanced Security, or ask whoever manages this PC.");
            else if (webRules.Count > 0)
                FirewallFix(internet.Fail($"Connections to the internet fail because a firewall rule blocks web traffic for all programs ({RuleNames(webRules)})."), webRules);
            else
            {
                internet.Fail("Nothing past the router answers: the modem, the router's internet connection, or the internet provider has a problem. Restart the modem and router; if that doesn't help, check the provider's status page.");
                foreach (var vpn in o.Adapters.Where(a => a.Kind == "vpn" && a.Connected))
                    internet.Explain($"A VPN adapter is connected ({vpn.Description}). Disconnect the VPN to test without it.");
            }
        }
        else if (web.Result == "captive-portal")
            internet.Fail("This network wants a sign-in first (hotel, airport, café or guest Wi-Fi). Open a browser to see its sign-in page.");
        else if (web.Result != "ok")
        {
            if (webRules.Count > 0)
                FirewallFix(internet.Fail($"Web connections fail because a firewall rule blocks them for all programs ({RuleNames(webRules)})."), webRules);
            else if (results.Any(r => r.Layer == "dns" && r.Status == "failed"))
                internet.Skip("Web connections fail because names can't be looked up; fix DNS first.");
            else
                internet.Fail($"The internet is reachable, but web requests fail ({web.Detail}). Security software that inspects traffic, a VPN or the network may be blocking them.");
        }
        else
        {
            internet.Ok(string.Create(CultureInfo.InvariantCulture, $"The internet is reachable (web check answered in {web.Milliseconds:0} ms)."));
        }

        if (o.Internet.Ipv6 is { Result: not "ok" } v6)
            internet.Warn($"IPv6 is set up but doesn't work ({v6.Detail}). Apps may stall before falling back to IPv4. Usually the router or provider is at fault.");
        if (o.Internet.PathMtu is { } mtu && mtu < 1500)
        {
            var text = $"The largest packet that gets through unfragmented is {mtu} bytes (normally 1500). VPNs and some DSL lines lower it.";
            if (mtu < 1400)
                internet.Warn(text + " This low a value can make large downloads or some sites hang.");
            else
                internet.Note(text);
        }

        results.Add(internet.Build());

        // 7. Proxy, VPN and firewall
        results.Add(Apps(o, primary, web, webRules, internet.Failed).Build());
        return results;
    }

    private static Layer Apps(Observations o, NetworkAdapter primary, HttpCheck web, List<FirewallRule> webRules, bool internetFailed)
    {
        var apps = new Layer("apps");
        if (o.Proxy.User is { Configured: true } proxy)
        {
            var describe = string.Join(" and ", new[]
            {
                proxy.ManualProxy ? $"proxy {proxy.Server}" : null,
                proxy.SetupScript ? $"setup script {proxy.SetupScriptUrl}" : null,
            }.Where(s => s is not null));
            if (o.Internet.WebThroughProxy is { Result: not "ok" } through && web.Result == "ok")
            {
                apps.Fail($"The proxy settings for this user ({describe}) don't work: connections through them fail ({through.Detail}), while direct ones work. Leftovers from a VPN, ad blocker or malware often cause this.")
                    .Fix("network.proxy.disable", "Turn off the proxy and setup script in Settings, Network & internet, Proxy. Undo restores them.");
            }
            else
            {
                apps.Note($"Proxy settings are in use for this user: {describe}.");
            }
        }

        if (o.Proxy.MachineProxy is { } machine)
        {
            apps.Warn($"A machine-wide proxy is set for Windows services ({machine}). Windows Update and many services use it; if it's stale (left by a VPN or old corporate setup), it breaks updates and the Store.")
                .Fix("network.proxy.winhttp-reset", "Remove the machine-wide WinHTTP proxy (netsh winhttp reset proxy). Confirm tier: an employer may have set it on purpose. Undo restores it.");
        }
        if (o.Proxy.EnvironmentVariables.Count > 0)
            apps.Note($"Proxy environment variables are set ({string.Join(", ", o.Proxy.EnvironmentVariables.Keys)}). Command-line and developer tools follow them.");

        foreach (var vpn in o.Adapters.Where(a => a.Kind == "vpn" && a.Connected && !a.Primary))
            apps.Note($"A VPN adapter is connected: {vpn.Description}. Some apps send traffic through it.");

        LocalConfig(apps, o);

        var off = o.Firewall.Enabled.Where(p => p.Value == false).Select(p => p.Key).ToList();
        if (off.Count > 0 && o.Firewall.OtherFirewall is null)
            apps.Warn($"Windows Firewall is off for the {string.Join(" and ", off)} profile. Turn it back on in Windows Security, Firewall & network protection.");

        if (!internetFailed)
        {
            var broad = o.Firewall.OutboundBlockRules.Where(r => r.BlocksWeb || r.BlocksDns).ToList();
            if (broad.Count > 0)
                FirewallFix(apps.Warn($"A firewall rule blocks web or DNS traffic for all programs ({RuleNames(broad)})."), broad);
        }

        var specific = o.Firewall.OutboundBlockRules.Count(r => !r.AppliesToAllPrograms);
        if (specific > 0)
            apps.Note($"{specific} firewall rule(s) block specific programs from the network. That's normal; it matters only if one of those programs can't connect.");
        if (apps.Build().Findings.Count == 0)
            apps.Ok("No proxy, VPN or firewall rule is in the way.");
        return apps;
    }

    /// <summary>Routes and VPNs, DNS over HTTPS, and ports Windows reserves.</summary>
    private static void LocalConfig(Layer apps, Observations o)
    {
        if (o.Routes is { } routes)
        {
            var vpnDefaults = routes.DefaultRoutes.Where(r => r.Kind == "vpn").Select(r => r.Adapter).Concat(routes.FullTunnelVpns).Distinct().ToList();
            if (vpnDefaults.Count >= 2)
                apps.Warn($"{vpnDefaults.Count} VPNs each try to carry all traffic ({string.Join(", ", vpnDefaults)}). They fight over the default route, so connections drop or go the wrong way. Use one VPN at a time.");
            else if (routes.FullTunnelVpns.Count == 1 || routes.DefaultRoutes.FirstOrDefault() is { Kind: "vpn" })
                apps.Note($"All internet traffic goes through the VPN ({vpnDefaults.FirstOrDefault() ?? routes.DefaultRoutes[0].Adapter}). Slow sites or blocked services may be the VPN's doing; disconnect it to compare.");

            var physical = routes.DefaultRoutes.Where(r => r.Kind is "ethernet" or "wifi").ToList();
            if (physical.FirstOrDefault() is { Kind: "wifi" } wifi && physical.FirstOrDefault(r => r.Kind == "ethernet") is { } wired)
            {
                apps.Warn($"Ethernet ({wired.Adapter}) is plugged in, but Windows sends traffic over Wi-Fi ({wifi.Adapter}) because its metric is lower ({wifi.EffectiveMetric} against {wired.EffectiveMetric}). An interface metric set by hand usually causes this: set both back to Automatic metric in the adapters' IPv4 advanced settings.");
            }

            foreach (var overlap in routes.Overlaps)
                apps.Warn($"The VPN on {overlap.VpnAdapter} routes {overlap.Prefix}, which covers the local network on {overlap.LocalAdapter} ({overlap.LocalNetwork}). While it's connected, local devices (printer, NAS, the router's page) are unreachable. Split tunnelling that excludes the local network, or a different home network range, fixes it.");
        }

        foreach (var doh in o.Doh ?? [])
            apps.Note($"DNS over HTTPS is on for {doh.Server} ({doh.Mode}). DNS-based filters (Pi-hole, parental controls, the router's) don't see these lookups.");

        if (o.Ports is { } ports)
        {
            if (ports.ReservedCommonPorts.Count > 0)
            {
                apps.Warn($"Windows reserves TCP port(s) {string.Join(", ", ports.ReservedCommonPorts)} for itself (Hyper-V, WSL or Docker), so apps can't listen there: \"An attempt was made to access a socket in a way forbidden by its access permissions\" (10013). Restarting the winnat service (net stop winnat, then net start winnat, as administrator) frees them until the next reservation.");
            }

            if (ports.DynamicStart is < 49152 and var low)
                apps.Note($"Windows' dynamic port range starts at {low} instead of 49152, so Hyper-V and WSL can reserve ports developers use. 'netsh int ipv4 set dynamic tcp start=49152 num=16384' (as administrator) restores the default.");
        }
    }

    /// <summary>A change to the adapter. A VPN sets up its own adapter, so there a change can cut it: its app is the place to look.</summary>
    private static void AdapterFix(Layer layer, NetworkAdapter adapter, string action, string why, params (string Key, string Value)[] parameters)
    {
        if (adapter.Kind == "vpn")
            layer.Explain($"This connection is a VPN ({adapter.Description}). Disconnect it and connect again in the VPN's own app, or stay disconnected to see whether the rest of the network works.");
        else
            layer.Fix(action, why, [("adapter", adapter.Name), .. parameters]);
    }

    private static void DnsFix(Layer dns, NetworkAdapter primary, DnsChecks checks)
    {
        if (primary.StaticDnsServers.Count > 0 && (checks.AutomaticServers.Count == 0 || checks.AutomaticServers.Any(a => a.Works)))
        {
            AdapterFix(dns, primary, "network.dns.automatic", "Fixed DNS servers are set on this adapter. Go back to the ones the router hands out. Undo restores the fixed ones.");
        }
        else if (checks.Public.Count == 0 || checks.Public.Any(a => a.Works))
        {
            AdapterFix(dns, primary, "network.dns.servers.set", "Use public DNS servers (Cloudflare 1.1.1.1 and Google 8.8.8.8; Quad9 9.9.9.9 is another choice). Undo restores the current setting.",
                ("servers", "1.1.1.1,8.8.8.8"));
        }
    }

    private static string RuleNames(List<FirewallRule> rules) => string.Join(", ", rules.Select(r => $"\"{r.DisplayName}\""));

    private static void FirewallFix(Layer layer, List<FirewallRule> rules)
    {
        foreach (var rule in rules)
        {
            var what = rule.Protocol == "Any" ? "all traffic" : $"{rule.Protocol} port(s) {rule.RemotePorts}";
            if (rule.Id is { } id)
            {
                layer.Explain($"Rule \"{rule.DisplayName}\" blocks {what} for all programs.")
                    .Fix("network.firewall.block-rule.disable", $"Turn off the firewall rule \"{rule.DisplayName}\". The firewall stays on; undo turns the rule back on.", ("rule", id));
            }
            else
            {
                layer.Explain($"Rule \"{rule.DisplayName}\" blocks {what} for all programs. It comes from Group Policy or another store, so whoever manages this PC has to change it.");
            }
        }
    }

    private static List<LayerResult> SkipRest(List<LayerResult> results, string reason)
    {
        foreach (var name in LayerOrder.Skip(results.Count))
            results.Add(new LayerResult(name, "skipped", [$"Not checked: {reason}"], []));
        return results;
    }

    internal static string Summarize(List<LayerResult> layers)
    {
        if (layers.FirstOrDefault(l => l.Status == "failed") is { } broken)
            return $"Problem at the {broken.Layer} layer: {broken.Findings.First()}";

        var warnings = layers.Count(l => l.Status == "warning");
        return warnings == 0
            ? "The network works: no problems found."
            : $"The network works, with {warnings} warning(s) worth a look.";
    }

    // ----- adapters -----

    internal static List<NetworkAdapter> Adapters(List<string> notes)
    {
        var wmi = Wmi.Query(@"root\StandardCimv2", "SELECT Name, InterfaceDescription, State, Virtual, DriverVersionString, DriverDate, PermanentAddress FROM MSFT_NetAdapter", notes, "Network adapters")
            .Where(a => Wmi.Str(a, "Name") is not null)
            .Select(a => new AdapterInfo(Wmi.Str(a, "Name")!, Wmi.Str(a, "InterfaceDescription") ?? "", Wmi.Int(a, "State"), Wmi.Bool(a, "Virtual") == true,
                Wmi.Str(a, "DriverVersionString"), Wmi.Str(a, "DriverDate"), HardwareAddress.Parse(Wmi.Str(a, "PermanentAddress"))))
            .DistinctBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

        var bestIndex = BestInterfaceIndex();
        var result = new List<NetworkAdapter>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback || SystemCollector.IsPseudoAdapter(nic))
                continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel && !VpnPattern().IsMatch(nic.Description))
                continue; // Teredo, 6to4 and ISATAP plumbing

            wmi.TryGetValue(nic.Name, out var info);
            var (there, enabled) = Presence(nic.OperationalStatus, info);
            if (!there)
                continue;
            var properties = nic.GetIPProperties();
            var ipv4 = properties.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()).ToList();
            var v4Properties = TryGet(properties.GetIPv4Properties);
            var (staticDns, automaticDns) = RegistryDns(nic.Id);

            result.Add(new NetworkAdapter(
                nic.Name,
                nic.Description,
                Kind(nic.NetworkInterfaceType, nic.Description, info?.Virtual == true),
                Enabled: enabled,
                Connected: nic.OperationalStatus == OperationalStatus.Up,
                LinkSpeedMbps: nic.OperationalStatus == OperationalStatus.Up && nic.Speed > 0 ? nic.Speed / 1_000_000 : null,
                DhcpEnabled: v4Properties?.IsDhcpEnabled,
                Ipv4: ipv4,
                Apipa: ipv4.Any(IsApipa),
                GlobalIpv6: properties.UnicastAddresses.Any(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6 && IsGlobal(a.Address)),
                Gateways: properties.GatewayAddresses.Select(g => g.Address).Where(g => !g.Equals(IPAddress.Any) && !g.Equals(IPAddress.IPv6Any)).Select(g => g.ToString()).ToList(),
                DnsServers: properties.DnsAddresses.Where(d => !d.IsIPv6SiteLocal).Select(d => d.ToString()).ToList(),
                StaticDnsServers: staticDns,
                AutomaticDnsServers: automaticDns,
                DriverVersion: info?.Driver,
                DriverDate: info?.DriverDate,
                Primary: v4Properties is not null && v4Properties.Index == bestIndex && nic.OperationalStatus == OperationalStatus.Up,
                MacAddress: HardwareAddress.Format(nic.GetPhysicalAddress()) ?? info?.Mac));
        }

        result.AddRange(TurnedOff(wmi.Values, result.Select(a => a.Name).ToList()));

        // Without a route to the internet, the first connected hardware adapter is the one to diagnose.
        if (!result.Any(a => a.Primary)
            && result.FindIndex(a => a.Connected && a.Kind is "wifi" or "ethernet" or "cellular") is var index and >= 0)
        {
            result[index] = result[index] with { Primary = true };
        }

        return result.OrderByDescending(a => a.Primary).ThenByDescending(a => a.Connected).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>One adapter as MSFT_NetAdapter describes it.</summary>
    internal sealed record AdapterInfo(string Name, string Description, int? State, bool Virtual, string? Driver, string? DriverDate, string? Mac);

    private const int DisabledState = 3;

    /// <summary>.NET also lists adapters that were unplugged or removed, which Windows still remembers, and turned-off ones like any other.</summary>
    internal static (bool There, bool Enabled) Presence(OperationalStatus status, AdapterInfo? info) =>
        (status != OperationalStatus.NotPresent, info?.State != DisabledState);

    /// <summary>The adapters turned off in Windows that .NET's own list leaves out.</summary>
    internal static IEnumerable<NetworkAdapter> TurnedOff(IEnumerable<AdapterInfo> all, IReadOnlyCollection<string> shown) =>
        all.Where(a => a.State == DisabledState && !shown.Contains(a.Name, StringComparer.OrdinalIgnoreCase) && !SystemCollector.IsPseudoAdapter(a.Name, a.Description))
            .Select(a => new NetworkAdapter(a.Name, a.Description, Kind(NetworkInterfaceType.Unknown, a.Description, a.Virtual),
                Enabled: false, Connected: false, null, null, [], false, false, [], [], [], [], a.Driver, a.DriverDate, Primary: false, MacAddress: a.Mac));

    internal static string Kind(NetworkInterfaceType type, string description, bool isVirtual)
    {
        if (VpnPattern().IsMatch(description) || type is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel)
            return "vpn";
        if (type == NetworkInterfaceType.Wireless80211 || description.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) || description.Contains("Wireless", StringComparison.OrdinalIgnoreCase))
            return "wifi";
        if (type is NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 || description.Contains("Mobile Broadband", StringComparison.OrdinalIgnoreCase))
            return "cellular";
        if (description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
            return "bluetooth";
        if (isVirtual || VirtualPattern().IsMatch(description))
            return "virtual";
        return "ethernet";
    }

    [GeneratedRegex(@"VPN|TAP-Windows|WireGuard|Wintun|OpenVPN|AnyConnect|Forti|Zscaler|GlobalProtect|PANGP|NordLynx|ProtonVPN|ExpressVPN|Tailscale|ZeroTier|Juniper|Pulse Secure|SonicWall|Check Point|Cloudflare WARP|WAN Miniport \((PPTP|L2TP|IKEv2|SSTP)\)", RegexOptions.IgnoreCase)]
    private static partial Regex VpnPattern();

    /// <summary>
    /// Host-side virtual switches and loopbacks. Not a VM's own network card ("Microsoft Hyper-V Network
    /// Adapter", "vmxnet3"), which is that machine's real connection.
    /// </summary>
    [GeneratedRegex(@"Hyper-V Virtual|vEthernet|VirtualBox Host-Only|VMware Virtual|Virtual Ethernet|WSL|Npcap|Docker|Loopback", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualPattern();

    internal static bool IsApipa(string address) => address.StartsWith("169.254.", StringComparison.Ordinal);

    private static bool IsGlobal(IPAddress address) =>
        !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6UniqueLocal && !IPAddress.IsLoopback(address) && !address.IsIPv6Teredo;

    /// <summary>The servers in a NameServer value. Given IPv4 and IPv6 servers in one go, Windows fills each list up with NUL characters.</summary>
    internal static List<string> DnsList(string value) =>
        [.. value.Split([',', ' ', '\0'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>Fixed DNS servers (NameServer) and the ones the router handed out (DhcpNameServer), from the TCP/IP settings.</summary>
    internal static (List<string> Static, List<string> Automatic) RegistryDns(string interfaceId)
    {
        static List<string> Split(string? value) => value is null ? [] : DnsList(value);

        var v4 = $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{interfaceId}";
        var v6 = $@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{interfaceId}";
        var fixedServers = Split(Reg.Str(RegistryHive.LocalMachine, v4, "NameServer")).Concat(Split(Reg.Str(RegistryHive.LocalMachine, v6, "NameServer"))).ToList();
        return (fixedServers, Split(Reg.Str(RegistryHive.LocalMachine, v4, "DhcpNameServer")));
    }

    private static T? TryGet<T>(Func<T> read) where T : class
    {
        try
        {
            return read();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint destinationAddress, out uint bestIfIndex);

    /// <summary>The interface Windows would use to reach the internet, or -1 when there is no route.</summary>
    private static int BestInterfaceIndex()
    {
        var destination = BitConverter.ToUInt32(DnsProbe.PublicResolvers[0].GetAddressBytes(), 0);
        return GetBestInterface(destination, out var index) == 0 ? (int)index : -1;
    }

    private static int AddressConflicts(int days, List<string> notes)
    {
        var milliseconds = (long)TimeSpan.FromDays(days).TotalMilliseconds;
        var query = new EventLogQuery("System", PathType.LogName,
            $"*[System[Provider[@Name='Tcpip'] and EventID=4199 and TimeCreated[timediff(@SystemTime) <= {milliseconds.ToString(CultureInfo.InvariantCulture)}]]]");
        try
        {
            using var reader = new EventLogReader(query);
            var count = 0;
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                record.Dispose();
                count++;
            }

            return count;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            notes.Add("The System event log could not be read for address conflicts.");
            return 0;
        }
    }

    // ----- probes -----

    internal static async Task<PingSummary?> PingAsync(IPAddress target, int count)
    {
        using var ping = new Ping();
        var times = new List<long>();
        for (var i = 0; i < count; i++)
        {
            try
            {
                var reply = await ping.SendPingAsync(target, 1000);
                if (reply.Status == IPStatus.Success)
                    times.Add(reply.RoundtripTime);
            }
            catch (PingException)
            {
            }
        }

        return new PingSummary(target.ToString(), count, times.Count, times.Count > 0 ? Math.Round(times.Average(), 1) : null, times.Count > 0 ? times.Max() : null,
            times.Count == 0 ? LocalLink.AnswersArp(target) : null);
    }

    /// <summary>
    /// Windows' DNS client, asked once more after a miss: one slow lookup (just after sign-in, say) doesn't mean it's broken.
    /// 4 seconds, then 3, stays inside checkup's network limit.
    /// </summary>
    internal static async Task<(bool? Ok, double? Ms)> ResolveWithRetryAsync(Func<TimeSpan, Task<(bool? Ok, double? Ms)>> attempt)
    {
        var first = await attempt(TimeSpan.FromSeconds(4));
        return first.Ok == false ? await attempt(TimeSpan.FromSeconds(3)) : first;
    }

    private static Task<(bool? Ok, double? Ms)> SystemResolveAsync() => ResolveWithRetryAsync(SystemResolveOnceAsync);

    private static async Task<(bool? Ok, double? Ms)> SystemResolveOnceAsync(TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var lookup = Dns.GetHostAddressesAsync(DnsProbe.ProbeName);
            var finished = await Task.WhenAny(lookup, Task.Delay(limit));
            if (finished != lookup)
                return (false, null);
            var addresses = await lookup;
            return (addresses.Length > 0, Math.Round(watch.Elapsed.TotalMilliseconds, 1));
        }
        catch (SocketException)
        {
            return (false, null);
        }
    }

    private static async Task<bool?> TcpByAddressAsync()
    {
        async Task<bool> Connect(IPAddress address)
        {
            using var client = new TcpClient(address.AddressFamily);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await client.ConnectAsync(address, 443, timeout.Token);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                return false;
            }
        }

        var results = await Task.WhenAll(DnsProbe.PublicResolvers.Select(Connect));
        return results.Any(ok => ok);
    }

    internal static async Task<HttpCheck?> WebAsync(Uri uri, bool useSystemProxy)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = useSystemProxy,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.GetAsync(uri);
            // Read as bytes: a sign-in page can name an encoding that .NET doesn't know, and the text to find is plain ASCII.
            var body = Encoding.Latin1.GetString(await response.Content.ReadAsByteArrayAsync());
            var ms = Math.Round(watch.Elapsed.TotalMilliseconds, 1);
            var status = (int)response.StatusCode;
            if (status == 200 && body.StartsWith(WebCheckBody, StringComparison.Ordinal))
                return new HttpCheck("ok", null, ms);

            // Through a proxy, any other answer is the proxy failing; directly, a redirect or a different page is a sign-in portal.
            var portal = !useSystemProxy && (status is >= 300 and < 400 || status == 200);
            return new HttpCheck(portal ? "captive-portal" : "failed", $"HTTP {status}", ms);
        }
        catch (HttpRequestException ex)
        {
            var detail = ex.InnerException is SocketException socket ? socket.SocketErrorCode.ToString() : ex.HttpRequestError.ToString();
            return new HttpCheck("failed", detail, null);
        }
        catch (OperationCanceledException)
        {
            return new HttpCheck("failed", "timed out", null);
        }
    }

    /// <summary>The largest packet that crosses the path without fragmenting, found by halving.</summary>
    private static async Task<int?> PathMtuAsync(IPAddress target)
    {
        using var ping = new Ping();
        var options = new PingOptions(64, dontFragment: true);

        async Task<bool> Fits(int payload)
        {
            try
            {
                return (await ping.SendPingAsync(target, 1000, new byte[payload], options)).Status == IPStatus.Success;
            }
            catch (PingException)
            {
                return false;
            }
        }

        if (!await Fits(32))
            return null;
        if (await Fits(1472))
            return 1500;

        int low = 32, high = 1472;
        while (high - low > 4)
        {
            var middle = (low + high) / 2;
            if (await Fits(middle))
                low = middle;
            else
                high = middle;
        }

        return low + 28; // ICMP and IPv4 headers
    }
}
