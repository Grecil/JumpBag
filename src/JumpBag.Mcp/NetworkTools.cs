using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Network;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only network tools. They send test traffic (pings, DNS queries, one web request) but change nothing.</summary>
[McpServerToolType]
public static class NetworkTools
{
    [McpServerTool(Name = "diagnose_network", Title = "Diagnose the network", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Checks the network bottom-up and stops at the first broken layer: adapter, Wi-Fi link, IP address (DHCP, 169.254 addresses), router, DNS (asks the configured and public DNS servers directly), internet (by address, web check, sign-in portals, IPv6), then proxy, VPN and firewall rules, VPN routing (several VPNs claiming all traffic, a VPN taking over the local network, Wi-Fi preferred over plugged-in Ethernet), DNS over HTTPS (encrypted-only lookups failing while plain DNS works), and TCP ports Windows reserves for Hyper-V, WSL or Docker (common dev ports among them, error 10013). Returns each layer's status and findings, the first broken layer, and suggested fixes as network-pack actions ('jumpbag run ...'). Takes about 5 seconds; deep also measures the path MTU and pings the router longer. Sends pings, DNS queries and a web request to Microsoft's connectivity check; changes nothing.")]
    public static string DiagnoseNetwork(
        [Description("Also measure the largest unfragmented packet (MTU) and ping the router 10 times. Default false.")] bool deep = false) =>
        InsightJson.Serialize(NetworkDiagnoser.Run(deep));

    [McpServerTool(Name = "benchmark_network", Title = "Benchmark the network", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Measures the network step by step, never in parallel: Wi-Fi link (band, channel, channel width, signal, link rate) and channel congestion with the least crowded 2.4 GHz channel and 5 GHz block, 30 pings each to the router and to 1.1.1.1 (and IPv6) with jitter and loss, a 5-hop route, DNS lookup times for the servers in use, the router, Cloudflare, Google and Quad9, and adapter error counters. With speed_test it also measures download and upload speed against Cloudflare and latency under load (bufferbloat, graded A+ to F); that uses up to a few hundred MB, so ask the user first. Returns the measurements and bottlenecks ranked by impact, each saying whether this PC, the router or the provider can fix it. Takes about 30 seconds, or a minute with the speed test. To compare before and after a change, run it again and compare the two results, or use 'jumpbag network benchmark --save before' then '--compare before'.")]
    public static string BenchmarkNetwork(
        [Description("Also measure speed and latency under load (bufferbloat). Uses data; ask the user first. Default false.")] bool speed_test = false) =>
        InsightJson.Serialize(NetworkBenchmarker.Run(speed_test));

    [McpServerTool(Name = "get_wifi_details", Title = "Wi-Fi details", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The Wi-Fi connection (network name, access point address, signal, band, channel, standard, link rates, security), every nearby access point with its name, address and signal, access points per channel with congestion on yours and the least crowded 2.4 GHz channel, whether a faster band of your network is available, adapter power saving, and disconnects and failed connections from the Wi-Fi event log with their reasons. Scanning takes about 4 seconds; nearby networks need Windows' location setting for desktop apps.")]
    public static string GetWifiDetails(
        [Description("Ask the adapter for a fresh scan of nearby networks first. Default true.")] bool scan = true,
        [Description("Days of connection history to summarize (1 to 30). Default 7.")] int days = 7) =>
        InsightJson.Serialize(WifiCollector.Collect(scan, Math.Clamp(days, 1, 30)));

    [McpServerTool(Name = "get_network_connections", Title = "Network connections by process", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Which processes have network connections and listening ports, grouped by process name (with the services inside svchost), their busiest remote addresses (marked local or internet), and current traffic per adapter over one second. Use it to find what is using the network or listening for connections. Windows doesn't count bytes per process without tracing, so traffic is per adapter.")]
    public static string GetNetworkConnections(
        [Description("How many processes to list. Default 20.")] int top = 20) =>
        InsightJson.Serialize(ConnectionsCollector.Collect(Math.Clamp(top, 1, 100)));
}
