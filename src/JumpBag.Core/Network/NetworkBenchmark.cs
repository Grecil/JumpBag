using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Network;

public sealed record LatencyStats(string Target, int Sent, int Received, double? MinMs, double? AverageMs, double? MaxMs, double? JitterMs)
{
    public int LossPercent => Sent == 0 ? 0 : (int)Math.Round(100.0 * (Sent - Received) / Sent);
}

public sealed record RouteHop(int Hop, string? Address, bool Local, double? AverageMs);

public sealed record DnsTiming(string Server, string Role, int Answered, int Asked, double? MedianMs);

public sealed record AdapterErrors(string Adapter, long PacketsIn, long PacketsOut, long ErrorsIn, long ErrorsOut, long DiscardsIn, long DiscardsOut)
{
    public double ErrorPercent => PacketsIn + PacketsOut == 0 ? 0 : Math.Round(100.0 * (ErrorsIn + ErrorsOut) / (PacketsIn + PacketsOut), 3);
}

public sealed record SpeedTest(
    double? DownloadMbps,
    double? UploadMbps,
    LatencyStats? LoadedDownload,
    LatencyStats? LoadedUpload,
    double? BufferbloatMs,
    string? BufferbloatGrade,
    double MegabytesUsed);

/// <summary>A bottleneck, ranked: 1 matters most. Where says who can fix it: this PC, the router, or the provider.</summary>
public sealed record Bottleneck(int Rank, string Where, string Finding, string Fix);

public sealed record NetworkBenchmark
{
    public DateTimeOffset CollectedAt { get; init; }
    public string? Adapter { get; init; }
    public string? AdapterKind { get; init; }
    public WifiLink? Wifi { get; init; }
    public int? CompetingAccessPoints { get; init; }
    public int? LeastCrowded24GhzChannel { get; init; }

    /// <summary>The 80 MHz block of non-DFS 5 GHz channels with the fewest other access points: "36-48" or "149-161".</summary>
    public string? LeastCrowded5GhzBlock { get; init; }

    public LatencyStats? Router { get; init; }
    public LatencyStats? Internet { get; init; }
    public LatencyStats? InternetIpv6 { get; init; }
    public List<RouteHop> Route { get; init; } = [];
    public List<DnsTiming> Dns { get; init; } = [];
    public AdapterErrors? Errors { get; init; }
    public SpeedTest? Speed { get; init; }
    public List<Bottleneck> Bottlenecks { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Measures the network step by step, never in parallel, so idle latency isn't polluted by load:
/// Wi-Fi link and channels, 30 pings each to the router and the internet, a 5-hop route, DNS timing,
/// adapter error counters, then (only when asked) download and upload speed with latency under load.
/// </summary>
public static class NetworkBenchmarker
{
    private static readonly IPAddress Cloudflare = IPAddress.Parse("1.1.1.1");
    private static readonly IPAddress CloudflareV6 = IPAddress.Parse("2606:4700:4700::1111");
    private const string SpeedServer = "https://speed.cloudflare.com";

    public static NetworkBenchmark Run(bool speedTest = false)
    {
        var notes = new List<string> { "Windows doesn't report Wi-Fi noise, so signal-to-noise ratio can't be measured; signal strength and link rate stand in for it." };
        var diagnosis = NetworkDiagnoser.Run();
        var primary = diagnosis.Adapters.FirstOrDefault(a => a.Primary);
        if (primary is null)
            return new NetworkBenchmark { CollectedAt = DateTimeOffset.Now, Notes = ["No network connection, so nothing could be measured. Run jumpbag network fix first."] };

        WifiReport? wifi = primary.Kind == "wifi" ? WifiCollector.Collect(scan: true, historyDays: 0) : null;
        notes.AddRange(wifi?.Notes ?? []);

        var router = primary.Gateways.Select(IPAddress.Parse).FirstOrDefault(g => g.AddressFamily == AddressFamily.InterNetwork);
        var routerStats = router is null ? null : PingSeries(router, 30).GetAwaiter().GetResult();
        var internet = PingSeries(Cloudflare, 30).GetAwaiter().GetResult();
        var internetV6 = primary.GlobalIpv6 ? PingSeries(CloudflareV6, 30).GetAwaiter().GetResult() : null;
        var route = Traceroute(Cloudflare, 5).GetAwaiter().GetResult();
        var dns = DnsTimings(primary).GetAwaiter().GetResult();
        var errors = Errors(primary.Name);

        SpeedTest? speed = null;
        if (speedTest)
        {
            try
            {
                speed = MeasureSpeed(internet).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                notes.Add($"The speed test couldn't reach {SpeedServer} ({ex.GetType().Name}).");
            }
        }
        else
        {
            notes.Add("Speed and latency under load weren't measured. Run with the speed test (it downloads and uploads up to a few hundred MB from Cloudflare) to check for bufferbloat.");
        }

        var benchmark = new NetworkBenchmark
        {
            CollectedAt = DateTimeOffset.Now,
            Adapter = primary.Name,
            AdapterKind = primary.Kind,
            Wifi = wifi?.Connection,
            CompetingAccessPoints = wifi?.CompetingAccessPoints,
            LeastCrowded24GhzChannel = wifi?.LeastCrowded24GhzChannel,
            LeastCrowded5GhzBlock = wifi is { Channels.Count: > 0 } ? LeastCrowded5Block(wifi.Channels.Where(c => !c.Yours).ToList()) : null,
            Router = routerStats,
            Internet = internet,
            InternetIpv6 = internetV6,
            Route = route,
            Dns = dns,
            Errors = errors,
            Speed = speed,
            Notes = notes,
        };
        return benchmark with { Bottlenecks = Rank(benchmark) };
    }

    // ----- measurements -----

    /// <summary>
    /// Pings one at a time, 200 ms apart, so the series shows jitter rather than a burst. When cancelled
    /// (the end of a load test), it stops; pings it never sent, or cut short, don't count as lost.
    /// </summary>
    internal static async Task<LatencyStats> PingSeries(IPAddress target, int count, CancellationToken cancel = default)
    {
        using var ping = new Ping();
        var times = new List<double>();
        var sent = 0;
        for (var i = 0; i < count && !cancel.IsCancellationRequested; i++)
        {
            try
            {
                var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(1), cancellationToken: cancel);
                sent++;
                if (reply.Status == IPStatus.Success)
                    times.Add(reply.RoundtripTime);
                await Task.Delay(200, cancel);
            }
            catch (PingException)
            {
                sent++;
                // Without a pause a down network would spin this loop.
                if (cancel.WaitHandle.WaitOne(200)) break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return Stats(target.ToString(), sent, times);
    }

    internal static LatencyStats Stats(string target, int sent, IReadOnlyList<double> times) =>
        times.Count == 0
            ? new LatencyStats(target, sent, 0, null, null, null, null)
            : new LatencyStats(target, sent, times.Count, times.Min(), Math.Round(times.Average(), 1), times.Max(), Jitter(times));

    /// <summary>Mean difference between consecutive round trips (as in RFC 3550), the variation calls and games feel.</summary>
    internal static double? Jitter(IReadOnlyList<double> times) =>
        times.Count < 2 ? null : Math.Round(times.Zip(times.Skip(1), (a, b) => Math.Abs(b - a)).Average(), 1);

    private static async Task<List<RouteHop>> Traceroute(IPAddress target, int hops)
    {
        var route = new List<RouteHop>();
        using var ping = new Ping();
        for (var ttl = 1; ttl <= hops; ttl++)
        {
            IPAddress? address = null;
            var times = new List<double>();
            var reached = false;
            for (var probe = 0; probe < 3; probe++)
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    var reply = await ping.SendPingAsync(target, 1000, new byte[32], new PingOptions(ttl, dontFragment: true));
                    if (reply.Status is IPStatus.TtlExpired or IPStatus.Success)
                    {
                        address = reply.Address;
                        times.Add(Math.Round(watch.Elapsed.TotalMilliseconds, 1));
                        reached |= reply.Status == IPStatus.Success;
                    }
                }
                catch (PingException)
                {
                }
            }

            route.Add(new RouteHop(ttl, address?.ToString(), address is not null && ConnectionsCollector.IsLocal(address.ToString()), times.Count > 0 ? Math.Round(times.Average(), 1) : null));
            if (reached)
                break;
        }

        return route;
    }

    private static async Task<List<DnsTiming>> DnsTimings(NetworkAdapter primary)
    {
        // Popular names: resolvers have them cached, so this times the resolver itself, not the sites' own DNS.
        string[] names = ["www.microsoft.com", "www.google.com", "www.wikipedia.org", "www.amazon.com", "www.cloudflare.com"];
        var servers = new List<(string Address, string Role)>();
        foreach (var server in primary.DnsServers)
            servers.Add((server, "in use"));
        foreach (var gateway in primary.Gateways.Where(g => !g.Contains(':', StringComparison.Ordinal)))
            servers.Add((gateway, "router"));
        servers.Add(("1.1.1.1", "Cloudflare"));
        servers.Add(("8.8.8.8", "Google"));
        servers.Add(("9.9.9.9", "Quad9"));

        var timings = new List<DnsTiming>();
        foreach (var group in servers.GroupBy(s => s.Address))
        {
            var role = string.Join(", ", group.Select(s => s.Role).Distinct());
            var times = new List<double>();
            foreach (var name in names)
            {
                var answer = await DnsProbe.QueryAsync(IPAddress.Parse(group.Key), name, TimeSpan.FromSeconds(1.5));
                if (answer.Works && answer.Milliseconds is { } ms)
                    times.Add(ms);
            }

            timings.Add(new DnsTiming(group.Key, role, times.Count, names.Length, times.Count == 0 ? null : Median(times)));
        }

        return timings;
    }

    private static AdapterErrors? Errors(string adapter)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == adapter);
        if (nic is null)
            return null;

        var stats = nic.GetIPStatistics();
        return new AdapterErrors(adapter,
            stats.UnicastPacketsReceived + stats.NonUnicastPacketsReceived,
            stats.UnicastPacketsSent + stats.NonUnicastPacketsSent,
            stats.IncomingPacketsWithErrors, stats.OutgoingPacketsWithErrors,
            stats.IncomingPacketsDiscarded, stats.OutgoingPacketsDiscarded);
    }

    /// <summary>Download, then upload, each for about 8 seconds with 4 connections, pinging 1.1.1.1 throughout.</summary>
    private static async Task<SpeedTest> MeasureSpeed(LatencyStats idle)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var used = 0L;

        async Task<(double? Mbps, LatencyStats Loaded)> Phase(Func<CancellationToken, Task<long>> transfer, long budgetBytes)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            // Pings run for as long as the transfer does; the cancellation ends them, not a count.
            var pings = PingSeries(Cloudflare, int.MaxValue, stop.Token);
            var watch = Stopwatch.StartNew();
            long[] counts;
            double seconds;
            LatencyStats? loaded = null;
            var failed = true;
            try
            {
                counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Loop(transfer, budgetBytes / 4, stop.Token)));
                seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.1);
                failed = false;
            }
            finally
            {
                // A disposed timeout never fires, so a failed transfer must stop the pings itself,
                // and pings must finish before stop is disposed so cancel.WaitHandle isn't read after Dispose.
                stop.Cancel();
                try
                {
                    loaded = await pings;
                }
                catch when (failed)
                {
                    // Let the transfer exception propagate rather than masking it with a ping failure.
                }
            }
            var bytes = counts.Sum();
            used += bytes;
            return (bytes == 0 ? null : Math.Round(bytes * 8 / seconds / 1_000_000, 1), loaded!);
        }

        static async Task<long> Loop(Func<CancellationToken, Task<long>> transfer, long budget, CancellationToken stop)
        {
            long total = 0;
            while (!stop.IsCancellationRequested && total < budget)
            {
                try
                {
                    total += await transfer(stop);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            return total;
        }

        async Task<long> Download(CancellationToken stop)
        {
            using var response = await client.GetAsync(new Uri($"{SpeedServer}/__down?bytes=25000000"), HttpCompletionOption.ResponseHeadersRead, stop);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(stop);
            var buffer = new byte[81920];
            long total = 0;
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, stop)) > 0)
                    total += read;
            }
            catch (OperationCanceledException)
            {
                // The time is up mid-transfer: count what arrived.
            }

            return total;
        }

        var payload = new byte[5_000_000];
        Random.Shared.NextBytes(payload);
        async Task<long> Upload(CancellationToken stop)
        {
            using var content = new CountedUpload(payload);
            try
            {
                using var response = await client.PostAsync(new Uri($"{SpeedServer}/__up"), content, stop);
                return response.IsSuccessStatusCode ? payload.Length : 0;
            }
            catch (OperationCanceledException)
            {
                // The time is up mid-transfer. A slow line may not finish a single upload, so count what was sent.
                return content.Sent;
            }
        }

        var (down, loadedDown) = await Phase(Download, 400_000_000);
        var (up, loadedUp) = await Phase(Upload, 150_000_000);
        var bloat = Bufferbloat(idle, loadedDown, loadedUp);
        return new SpeedTest(down, up, loadedDown, loadedUp, bloat, bloat is { } ms ? Grade(ms) : null, Math.Round(used / 1_000_000d, 0));
    }

    /// <summary>An upload that knows how much of it was sent.</summary>
    internal sealed class CountedUpload(byte[] payload) : HttpContent
    {
        public long Sent { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            const int part = 65536;
            for (var at = 0; at < payload.Length; at += part)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(part, payload.Length - at);
                await stream.WriteAsync(payload.AsMemory(at, length), cancellationToken);
                Sent += length;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = payload.Length;
            return true;
        }
    }

    /// <summary>How much latency rises under load: the larger rise of download and upload.</summary>
    internal static double? Bufferbloat(LatencyStats idle, params LatencyStats?[] loaded)
    {
        if (idle.AverageMs is not { } baseline)
            return null;
        var rises = loaded.Where(l => l?.AverageMs is not null).Select(l => l!.AverageMs!.Value - baseline).ToList();
        return rises.Count == 0 ? null : Math.Round(Math.Max(0, rises.Max()), 1);
    }

    /// <summary>The usual bufferbloat grades: under 5 ms A+, 30 A, 60 B, 200 C, 400 D, then F.</summary>
    internal static string Grade(double rise) => rise switch
    {
        < 5 => "A+",
        < 30 => "A",
        < 60 => "B",
        < 200 => "C",
        < 400 => "D",
        _ => "F",
    };

    internal static string? LeastCrowded5Block(IReadOnlyCollection<ChannelLoad> others)
    {
        int Count(int low, int high) => others.Where(c => c.Band == "5 GHz" && c.Channel >= low && c.Channel <= high).Sum(c => c.AccessPoints);
        var low = Count(36, 48);
        var high = Count(149, 165);
        return low <= high ? "36-48" : "149-161";
    }

    /// <summary>Private IPv4 ranges used inside homes and offices (RFC 1918).</summary>
    internal static bool IsHomeNetwork(string address) =>
        IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
        && ip.GetAddressBytes() is var b && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168));

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        var middle = sorted.Count / 2;
        return Math.Round(sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2, 1);
    }

    // ----- ranking -----

    /// <summary>Turns measurements into bottlenecks, worst first. Thresholds are the ones people feel, not lab limits.</summary>
    internal static List<Bottleneck> Rank(NetworkBenchmark b)
    {
        var found = new List<(int Weight, string Where, string Finding, string Fix)>();
        string F(double? v) => v is null ? "?" : v.Value.ToString("0.#", CultureInfo.InvariantCulture);

        if (b.Speed is { BufferbloatGrade: "C" or "D" or "F" } speed)
        {
            found.Add((90, "router", $"Bufferbloat: latency rises {F(speed.BufferbloatMs)} ms under load (grade {speed.BufferbloatGrade}). Calls and games lag whenever something downloads.",
                "Turn on SQM or Smart Queue (sometimes called QoS or Adaptive QoS) on the router, set to about 90% of your measured speeds. If the router has none, the ISP's modem-router often can't fix this; a router with SQM can."));
        }
        else if (b.Speed is { BufferbloatGrade: "B" } mild)
        {
            found.Add((30, "router", $"Latency rises {F(mild.BufferbloatMs)} ms under load (grade B): fine for browsing and streaming, borderline for video calls or games while something else downloads or uploads.",
                "Optional: SQM or Smart Queue on the router, at about 90% of your measured speeds, brings it under 30 ms."));
        }

        if (b.Router is { } router)
        {
            if (router.LossPercent >= 2)
                found.Add((85, b.AdapterKind == "wifi" ? "Wi-Fi" : "local network", $"{router.LossPercent}% of pings to the router are lost.", b.AdapterKind == "wifi" ? "The Wi-Fi link drops packets: improve the signal (closer, fewer walls, a mesh point) or move to a less crowded channel." : "Check the cable and the switch or router port."));
            if (router.JitterMs > 10 || router.AverageMs > (b.AdapterKind == "wifi" ? 15 : 3))
                found.Add((70, b.AdapterKind == "wifi" ? "Wi-Fi" : "local network", $"The link to the router is unsteady: {F(router.AverageMs)} ms average, {F(router.JitterMs)} ms jitter (a good link is under 5 ms with little jitter).", "Usually Wi-Fi interference or a weak signal. See the Wi-Fi findings."));
        }

        if (b.Internet is { } internet)
        {
            var routerFine = b.Router is { LossPercent: < 2 } r && (r.JitterMs ?? 0) <= 10;
            if (internet.LossPercent >= 2 && routerFine)
                found.Add((80, "provider", $"{internet.LossPercent}% of pings to the internet are lost while the link to the router is clean.", "The loss is past your router: check the modem's signal page for errors, restart the modem, and report it to the provider with these numbers."));
            if (internet.JitterMs > 20 && routerFine)
                found.Add((60, "provider", $"Latency to the internet varies a lot ({F(internet.JitterMs)} ms jitter) while the router link is steady.", "Usually congestion at the provider, or bufferbloat (run the speed test)."));
        }

        if (b.Wifi is { } wifi)
        {
            if (wifi.SignalPercent < 50)
                found.Add((75, "Wi-Fi", $"Weak signal ({wifi.SignalPercent}%, {wifi.RssiDbm} dBm).", "Move closer, reduce walls in between, raise the router, or add a mesh point. On 5 GHz, walls cost more than on 2.4 GHz."));
            if (wifi.Band == "5 GHz" && wifi.ChannelWidthMhz is 20 or 40)
                found.Add((65, "router", $"The router uses only {wifi.ChannelWidthMhz} MHz channels on 5 GHz, which caps speed.", "Set the 5 GHz channel width to 80 MHz in the router's wireless settings (160 MHz only if few neighbours share the band)."));
            if (wifi.Band == "2.4 GHz")
                found.Add((55, "Wi-Fi", "You are on 2.4 GHz, which is slower and more crowded.", "Connect to the 5 GHz (or 6 GHz) network. If the router uses one name for both bands and keeps you on 2.4 GHz, try separate names."));
            if (b.CompetingAccessPoints >= 5)
            {
                var channel = wifi.Band == "2.4 GHz" ? $"channel {b.LeastCrowded24GhzChannel}" : $"a channel in the {b.LeastCrowded5GhzBlock} block";
                found.Add((50, "router", $"{b.CompetingAccessPoints} other access points compete on your channel ({wifi.Band} channel {wifi.Channel}).", $"Set the router to {channel}, the least crowded nearby, instead of Auto."));
            }
        }

        if (b.Errors is { ErrorPercent: > 0.1 } errors)
            found.Add((60, "this PC", $"{F(errors.ErrorPercent)}% of packets on {errors.Adapter} had errors.", b.AdapterKind == "wifi" ? "Update the Wi-Fi driver from the PC or adapter maker." : "Replace the network cable, and update the adapter's driver."));

        var inUse = b.Dns.Where(d => d.Role.Contains("in use", StringComparison.Ordinal) && d.MedianMs is not null).MinBy(d => d.MedianMs);
        // Two fast public resolvers from different providers, so one outage doesn't stop lookups.
        var best = b.Dns.Where(d => d.MedianMs is not null && d.Answered == d.Asked && !d.Role.Contains("router", StringComparison.Ordinal) && !d.Role.Contains("in use", StringComparison.Ordinal))
            .OrderBy(d => d.MedianMs).Take(2).ToList();
        if (inUse is not null && best.Count > 0 && inUse.MedianMs - best[0].MedianMs > 20)
        {
            found.Add((40, "this PC", $"DNS lookups take {F(inUse.MedianMs)} ms with the server in use ({inUse.Server}); {string.Join(" and ", best.Select(d => $"{d.Server} ({d.Role}) {F(d.MedianMs)} ms"))}.",
                $"{new SuggestedFix("network.dns.servers.set", new() { ["adapter"] = b.Adapter ?? "", ["servers"] = string.Join(",", best.Select(d => d.Server)) }, "").Command} (reversible). Every new site opens that much sooner."));
        }

        // Two home-network hops before the first public one: a router behind the provider's router.
        // The provider's own carrier-grade NAT (100.64.0.0/10) is on their side, so it doesn't count.
        var homeHops = b.Route.TakeWhile(h => h.Address is null || h.Local).Where(h => h.Address is { } a && IsHomeNetwork(a)).Select(h => h.Address).ToList();
        if (homeHops.Count >= 2)
        {
            found.Add((35, "router", $"Double NAT: traffic passes two routers on your side ({homeHops[0]} then {homeHops[1]}) before the provider. It adds a little latency and breaks port forwarding, some games' matchmaking (strict NAT) and UPnP.",
                "Put the provider's modem-router in bridge (modem-only) mode, or put your own router in access-point mode, so only one of them routes."));
        }
        foreach (var slow in b.Dns.Where(d => d.Role.Contains("in use", StringComparison.Ordinal) && d.Answered < d.Asked))
            found.Add((45, "this PC", $"DNS server {slow.Server} missed {slow.Asked - slow.Answered} of {slow.Asked} lookups.", "Lookups wait for it to time out. Replace it (network.dns.servers.set) or remove it from the router's DNS settings."));

        if (b.InternetIpv6 is { Received: 0 })
            found.Add((50, "provider", "IPv6 is set up but pings over it fail.", "Apps may stall before falling back to IPv4. Check the router's IPv6 settings, or ask the provider."));

        return found
            .OrderByDescending(f => f.Weight)
            .Select((f, i) => new Bottleneck(i + 1, f.Where, f.Finding, f.Fix))
            .ToList();
    }

    // ----- text -----

    public static void WriteText(NetworkBenchmark b, TextWriter w)
    {
        string F(double? v) => v is null ? "-" : v.Value.ToString("0.#", CultureInfo.InvariantCulture);
        string Line(LatencyStats? s) => s is null ? "not measured" : $"{F(s.AverageMs)} ms average ({F(s.MinMs)}-{F(s.MaxMs)}), jitter {F(s.JitterMs)} ms, {s.LossPercent}% loss";

        w.WriteLine($"Network benchmark, {b.CollectedAt:yyyy-MM-dd HH:mm}, over {b.Adapter} ({b.AdapterKind})");
        if (b.Wifi is { } wifi)
        {
            w.WriteLine($"  Wi-Fi:      {wifi.Standard}, {wifi.Band} channel {wifi.Channel}, {(wifi.ChannelWidthMhz is { } width ? $"{width} MHz wide" : "width unknown")}, signal {wifi.SignalPercent}% ({wifi.RssiDbm} dBm), link {F(wifi.ReceiveMbps)}/{F(wifi.TransmitMbps)} Mbps");
            w.WriteLine($"  Channels:   {b.CompetingAccessPoints ?? 0} other access points on yours; least crowded: 2.4 GHz channel {b.LeastCrowded24GhzChannel}, 5 GHz block {b.LeastCrowded5GhzBlock}");
        }

        w.WriteLine($"  Router:     {Line(b.Router)}");
        w.WriteLine($"  Internet:   {Line(b.Internet)}");
        if (b.InternetIpv6 is not null)
            w.WriteLine($"  IPv6:       {Line(b.InternetIpv6)}");
        w.WriteLine($"  Route:      {string.Join("  >  ", b.Route.Select(h => $"{h.Hop}: {h.Address ?? "*"} {F(h.AverageMs)} ms"))}");
        w.WriteLine($"  DNS:        {string.Join(", ", b.Dns.Select(d => $"{d.Server} ({d.Role}) {F(d.MedianMs)} ms{(d.Answered < d.Asked ? $", missed {d.Asked - d.Answered}" : "")}"))}");
        if (b.Errors is { } e)
            w.WriteLine($"  Errors:     {e.ErrorsIn + e.ErrorsOut} errors and {e.DiscardsIn + e.DiscardsOut} discards in {e.PacketsIn + e.PacketsOut} packets ({F(e.ErrorPercent)}%)");
        if (b.Speed is { } s)
        {
            w.WriteLine($"  Speed:      {F(s.DownloadMbps)} Mbps down, {F(s.UploadMbps)} Mbps up ({F(s.MegabytesUsed)} MB used)");
            w.WriteLine($"  Under load: {Line(s.LoadedDownload)} while downloading; {Line(s.LoadedUpload)} while uploading");
            w.WriteLine($"  Bufferbloat: +{F(s.BufferbloatMs)} ms, grade {s.BufferbloatGrade}");
        }

        w.WriteLine();
        if (b.Bottlenecks.Count == 0)
            w.WriteLine("No bottlenecks found.");
        foreach (var x in b.Bottlenecks)
        {
            w.WriteLine($"{x.Rank}. [{x.Where}] {x.Finding}");
            w.WriteLine($"   Fix: {x.Fix}");
        }

        foreach (var note in b.Notes)
            w.WriteLine($"Note: {note}");
    }

    public static void WriteComparison(List<ComparisonRow> rows, TextWriter w)
    {
        var width = Math.Max(6, rows.Select(r => r.Metric.Length).DefaultIfEmpty(6).Max());
        w.WriteLine($"{"".PadRight(width)}  {"Before",-14}{"After",-14}Change");
        foreach (var row in rows)
            w.WriteLine($"{row.Metric.PadRight(width)}  {row.Before,-14}{row.After,-14}{row.Change}");
    }

    // ----- before and after -----

    public sealed record ComparisonRow(string Metric, string Before, string After, string Change);

    public static List<ComparisonRow> Compare(NetworkBenchmark before, NetworkBenchmark after)
    {
        var rows = new List<ComparisonRow>();
        void Row(string metric, double? a, double? b, string unit, bool lowerIsBetter)
        {
            if (a is null && b is null)
                return;

            // Run-to-run noise isn't a change: it must exceed 10% and a small floor for the unit.
            var floor = unit switch { " ms" => 1.0, "%" => 2.0, " Mbps" => 1.0, _ => 0.5 };
            var change = a is { } x && b is { } y
                ? (Math.Abs(y - x) <= Math.Max(floor, Math.Abs(x) * 0.1) ? "same" : ((y < x) == lowerIsBetter ? "better" : "worse") + string.Create(CultureInfo.InvariantCulture, $" ({y - x:+0.#;-0.#}{unit})"))
                : "";
            rows.Add(new ComparisonRow(metric, Text(a, unit), Text(b, unit), change));
        }

        static string Text(double? value, string unit) => value is { } v ? string.Create(CultureInfo.InvariantCulture, $"{v:0.#}{unit}") : "-";

        Row("Wi-Fi signal", before.Wifi?.SignalPercent, after.Wifi?.SignalPercent, "%", lowerIsBetter: false);
        Row("Wi-Fi link rate down", before.Wifi?.ReceiveMbps, after.Wifi?.ReceiveMbps, " Mbps", lowerIsBetter: false);
        Row("Channel width", before.Wifi?.ChannelWidthMhz, after.Wifi?.ChannelWidthMhz, " MHz", lowerIsBetter: false);
        Row("Competing access points", before.CompetingAccessPoints, after.CompetingAccessPoints, "", lowerIsBetter: true);
        Row("Router latency", before.Router?.AverageMs, after.Router?.AverageMs, " ms", lowerIsBetter: true);
        Row("Router jitter", before.Router?.JitterMs, after.Router?.JitterMs, " ms", lowerIsBetter: true);
        Row("Router loss", before.Router?.LossPercent, after.Router?.LossPercent, "%", lowerIsBetter: true);
        Row("Internet latency", before.Internet?.AverageMs, after.Internet?.AverageMs, " ms", lowerIsBetter: true);
        Row("Internet jitter", before.Internet?.JitterMs, after.Internet?.JitterMs, " ms", lowerIsBetter: true);
        Row("Internet loss", before.Internet?.LossPercent, after.Internet?.LossPercent, "%", lowerIsBetter: true);
        Row("DNS lookup (in use)", InUse(before), InUse(after), " ms", lowerIsBetter: true);
        Row("Download", before.Speed?.DownloadMbps, after.Speed?.DownloadMbps, " Mbps", lowerIsBetter: false);
        Row("Upload", before.Speed?.UploadMbps, after.Speed?.UploadMbps, " Mbps", lowerIsBetter: false);
        Row("Latency rise under load", before.Speed?.BufferbloatMs, after.Speed?.BufferbloatMs, " ms", lowerIsBetter: true);
        if (before.Wifi?.Band != after.Wifi?.Band || before.Wifi?.Channel != after.Wifi?.Channel)
            rows.Add(new ComparisonRow("Band and channel", $"{before.Wifi?.Band} {before.Wifi?.Channel}", $"{after.Wifi?.Band} {after.Wifi?.Channel}", "changed"));
        if (before.Speed?.BufferbloatGrade != after.Speed?.BufferbloatGrade)
            rows.Add(new ComparisonRow("Bufferbloat grade", before.Speed?.BufferbloatGrade ?? "-", after.Speed?.BufferbloatGrade ?? "-", ""));
        return rows;

        static double? InUse(NetworkBenchmark b) => b.Dns.Where(d => d.Role.Contains("in use", StringComparison.Ordinal)).Select(d => d.MedianMs).Min();
    }
}
