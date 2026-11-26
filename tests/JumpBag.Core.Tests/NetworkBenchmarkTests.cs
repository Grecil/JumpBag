using JumpBag.Core.Network;

namespace JumpBag.Core.Tests;

public class NetworkBenchmarkTests
{
    [Fact]
    public void JitterIsTheMeanDifferenceBetweenConsecutivePings()
    {
        Assert.Equal(8.3, NetworkBenchmarker.Jitter([10, 20, 10, 15])); // (10 + 10 + 5) / 3
        Assert.Null(NetworkBenchmarker.Jitter([10]));
        Assert.Equal(0, NetworkBenchmarker.Jitter([5, 5, 5]));
    }

    [Fact]
    public async Task PingsCutShortByTheEndOfALoadTestDontCountAsLost()
    {
        // The speed test stops its ping series when the transfer ends; unsent pings must not look like loss.
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(900));

        var stats = await NetworkBenchmarker.PingSeries(System.Net.IPAddress.Loopback, int.MaxValue, stop.Token);

        Assert.InRange(stats.Sent, 1, 10);
        Assert.Equal(0, stats.LossPercent);
    }

    [Fact]
    public void MildBufferbloatIsANoteNotAProblem()
    {
        var ranked = NetworkBenchmarker.Rank(Healthy() with { Speed = new SpeedTest(300, 160, null, null, 51, "B", 470) });

        var only = Assert.Single(ranked);
        Assert.StartsWith("Optional", only.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public void LossCountsMissingReplies()
    {
        var stats = NetworkBenchmarker.Stats("1.1.1.1", 30, [10, 11, 12]);
        Assert.Equal(90, stats.LossPercent);
        Assert.Equal(11, stats.AverageMs);
    }

    [Theory]
    [InlineData(2, "A+")]
    [InlineData(25, "A")]
    [InlineData(45, "B")]
    [InlineData(150, "C")]
    [InlineData(300, "D")]
    [InlineData(900, "F")]
    public void GradesBufferbloat(double rise, string grade) => Assert.Equal(grade, NetworkBenchmarker.Grade(rise));

    [Fact]
    public void BufferbloatIsTheLargerRiseUnderLoad()
    {
        var idle = NetworkBenchmarker.Stats("1.1.1.1", 30, [10, 10]);
        var down = NetworkBenchmarker.Stats("1.1.1.1", 40, [50, 70]);
        var up = NetworkBenchmarker.Stats("1.1.1.1", 40, [200, 220]);

        Assert.Equal(200, NetworkBenchmarker.Bufferbloat(idle, down, up));
        Assert.Null(NetworkBenchmarker.Bufferbloat(NetworkBenchmarker.Stats("x", 30, []), down));
    }

    [Fact]
    public void ReadsChannelWidthFromBeacons()
    {
        // HT Operation: primary 36, secondary channel above, any width allowed -> 40 MHz
        byte[] ht40 = [61, 22, 36, 0x05, .. new byte[20]];
        // plus VHT Operation: width 1, segment 0 = 42, segment 1 = 0 -> 80 MHz
        byte[] vht80 = [.. ht40, 192, 5, 1, 42, 0, 0, 0];
        // VHT width 1 with segment 1 set -> 160 MHz
        byte[] vht160 = [.. ht40, 192, 5, 1, 42, 50, 0, 0];
        // HE Operation with 6 GHz information (bit 17), control width 3 -> 160 MHz
        byte[] he6 = [255, 12, 36, 0x00, 0x00, 0x02, 0, 0, 0, 33, 0x03, 31, 47, 0];

        Assert.Equal(40, WifiCollector.ChannelWidth(ht40));
        Assert.Equal(80, WifiCollector.ChannelWidth(vht80));
        Assert.Equal(160, WifiCollector.ChannelWidth(vht160));
        Assert.Equal(160, WifiCollector.ChannelWidth(he6));
        Assert.Null(WifiCollector.ChannelWidth([]));
        Assert.Null(WifiCollector.ChannelWidth([61, 200, 1])); // truncated element
    }

    [Fact]
    public void PicksTheQuieter5GhzBlock()
    {
        List<ChannelLoad> busyLow = [new("5 GHz", 36, 6, -50, false), new("5 GHz", 149, 1, -80, false)];
        Assert.Equal("149-161", NetworkBenchmarker.LeastCrowded5Block(busyLow));
        Assert.Equal("36-48", NetworkBenchmarker.LeastCrowded5Block([]));
    }

    private static NetworkBenchmark Healthy() => new()
    {
        Adapter = "Wi-Fi",
        AdapterKind = "wifi",
        Wifi = new WifiLink("Wi-Fi", 90, -45, "5 GHz", 36, "802.11ax (Wi-Fi 6/6E)", 1200, 1200, "WPA3-Personal") { ChannelWidthMhz = 80 },
        Router = NetworkBenchmarker.Stats("192.168.1.1", 30, Enumerable.Range(0, 30).Select(i => 2.0 + (i % 2)).ToList()),
        Internet = NetworkBenchmarker.Stats("1.1.1.1", 30, Enumerable.Repeat(12.0, 30).ToList()),
        Route = [new(1, "192.168.1.1", true, 2), new(2, "100.64.0.1", true, 8), new(3, "203.0.113.1", false, 10)],
        Dns = [new("192.168.1.1", "in use, router", 5, 5, 8), new("1.1.1.1", "Cloudflare", 5, 5, 6), new("8.8.8.8", "Google", 5, 5, 9)],
    };

    [Fact]
    public void AHealthyNetworkHasNoBottlenecks()
    {
        // Its route includes the provider's carrier-grade NAT (100.64.x), which is not double NAT at home.
        Assert.Empty(NetworkBenchmarker.Rank(Healthy()));
    }

    [Fact]
    public void RanksBufferbloatAboveSmallerProblems()
    {
        var b = Healthy() with
        {
            Wifi = Healthy().Wifi! with { ChannelWidthMhz = 40 },
            Speed = new SpeedTest(300, 20, null, null, 250, "D", 400),
        };

        var ranked = NetworkBenchmarker.Rank(b);

        Assert.Equal("router", ranked[0].Where);
        Assert.Contains("Bufferbloat", ranked[0].Finding, StringComparison.Ordinal);
        Assert.Contains(ranked, x => x.Finding.Contains("40 MHz", StringComparison.Ordinal));
        Assert.Equal(Enumerable.Range(1, ranked.Count), ranked.Select(x => x.Rank));
    }

    [Fact]
    public void BlamesTheProviderOnlyWhenTheRouterLinkIsClean()
    {
        var lossy = Enumerable.Repeat(20.0, 25).ToList(); // 25 of 30 replies
        var provider = Healthy() with { Internet = NetworkBenchmarker.Stats("1.1.1.1", 30, lossy) };
        Assert.Contains(NetworkBenchmarker.Rank(provider), x => x.Where == "provider");

        var wifiToo = provider with { Router = NetworkBenchmarker.Stats("192.168.1.1", 30, lossy) };
        var ranked = NetworkBenchmarker.Rank(wifiToo);
        Assert.DoesNotContain(ranked, x => x.Where == "provider");
        Assert.Contains(ranked, x => x.Where == "Wi-Fi");
    }

    [Fact]
    public void SuggestsTwoFasterDnsServersAndFlagsOnesThatMissLookups()
    {
        var b = Healthy() with
        {
            Dns = [new("4.2.2.2", "in use", 3, 5, 140), new("8.8.8.8", "in use, Google", 5, 5, 40), new("1.1.1.1", "Cloudflare", 5, 5, 6), new("9.9.9.9", "Quad9", 5, 5, 4)],
        };

        var ranked = NetworkBenchmarker.Rank(b);

        Assert.Contains(ranked, x => x.Finding.Contains("4.2.2.2 missed 2 of 5", StringComparison.Ordinal));
        Assert.Contains(ranked, x => x.Fix.Contains("servers=9.9.9.9,1.1.1.1", StringComparison.Ordinal));
    }

    [Fact]
    public void FindsDoubleNat()
    {
        var b = Healthy() with { Route = [new(1, "192.168.0.1", true, 3), new(2, "192.168.1.1", true, 3), new(3, null, false, null), new(4, "202.88.156.197", false, 4)] };

        Assert.Contains(NetworkBenchmarker.Rank(b), x => x.Finding.StartsWith("Double NAT", StringComparison.Ordinal));
    }

    [Fact]
    public void ComparesBeforeAndAfter()
    {
        var before = Healthy() with { Wifi = Healthy().Wifi! with { ChannelWidthMhz = 40 }, Speed = new SpeedTest(200, 20, null, null, 180, "C", 300) };
        var after = Healthy() with { Speed = new SpeedTest(450, 22, null, null, 12, "A", 300) };

        var rows = NetworkBenchmarker.Compare(before, after);

        Assert.Contains(rows, r => r.Metric == "Channel width" && r.Change.StartsWith("better", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Metric == "Download" && r.Before == "200 Mbps" && r.After == "450 Mbps");
        Assert.Contains(rows, r => r.Metric == "Latency rise under load" && r.Change.StartsWith("better", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Metric == "Bufferbloat grade" && r.Before == "C" && r.After == "A");
        Assert.Contains(rows, r => r.Metric == "Router latency" && r.Change == "same");

        var text = new StringWriter();
        NetworkBenchmarker.WriteComparison(rows, text);
        Assert.Contains("Before", text.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ASavedBenchmarkReadsBackForComparison()
    {
        var json = JumpBag.Core.Insight.InsightJson.Serialize(Healthy(), redact: false);
        var back = System.Text.Json.JsonSerializer.Deserialize<NetworkBenchmark>(json, JumpBag.Core.Insight.InsightJson.Options)!;

        Assert.Equal(80, back.Wifi!.ChannelWidthMhz);
        Assert.Equal(Healthy().Router!.JitterMs, back.Router!.JitterMs);
        Assert.All(NetworkBenchmarker.Compare(Healthy(), back), r => Assert.True(r.Change is "same" or "", r.Metric));
    }
}
