using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>What is busy right now: the findings, and a real sample of this PC.</summary>
public sealed class ActivityTests
{
    [Fact]
    public void ExplainsABusyDiskCpuAndFullVideoMemory()
    {
        var report = new ActivityReport
        {
            CpuPercent = 97,
            TopCpu = [new ProcessActivity("game", 10, 80, 0, 0)],
            TopDisk = [new ProcessActivity("MsMpEng", 11, 20, 45, 0), new ProcessActivity("chrome", 12, 3, 1, 2)],
            Disks = [new DiskActivity("0 C:", 100, 6.5, 45, 3)],
            Gpus = [new GpuAdapter("Example GPU", 4096, 3900, 200)],
            TopVideoMemory = [new GpuMemoryUse("game", 10, 3500)],
            TopGpu = [new GpuActivity("game", 10, 99, "3D")],
            BackgroundWork = ["Microsoft Defender is running (MsMpEng); a scan keeps the disk and CPU busy until it finishes."],
        };

        var findings = string.Join("\n", ActivityCollector.Findings(report));

        Assert.Contains("Disk 0 C: is 100% busy", findings, StringComparison.Ordinal);
        Assert.Contains("MsMpEng (45 MB/s)", findings, StringComparison.Ordinal);
        Assert.Contains("processor is 97% busy", findings, StringComparison.Ordinal);
        Assert.Contains("GPU's 3D engine 99% busy", findings, StringComparison.Ordinal);
        Assert.Contains("video memory is nearly full (3900 of 4096 MB)", findings, StringComparison.Ordinal);
        Assert.Contains("Windows' own background work", findings, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsTemperaturePowerAndWhatSlowsAnNvidiaCard()
    {
        var cards = ActivityCollector.ParseNvidia(
            "NVIDIA GeForce RTX 3050 Laptop GPU, 60, 12.73, 93.76, 0x0000000000000001\r\nNVIDIA GeForce GTX 1050, 91, [N/A], [N/A], 0x000000000000006C\r\n",
            "39672, 0, 0\r\n90000000, 300000000, 1000000\r\n");

        Assert.Equal(("NVIDIA GeForce RTX 3050 Laptop GPU", 60, 12.73, 93.76, 0, 0.0), (cards[0].Name, cards[0].TemperatureC, cards[0].PowerWatts, cards[0].PowerLimitWatts, cards[0].SlowedBy.Count, cards[0].SecondsSlowedByHeat));
        Assert.Null(cards[1].PowerWatts);
        Assert.Equal(["heat", "power limit"], cards[1].SlowedBy);
        Assert.Equal((390.0, 1.0), (cards[1].SecondsSlowedByHeat, cards[1].SecondsSlowedByPowerSupply));

        Assert.Contains("too hot (91 °C) and slows itself down right now", Assert.Single(ActivityCollector.Findings(new ActivityReport { Nvidia = cards })), StringComparison.Ordinal);
        Assert.Contains("got too hot earlier and slowed itself down for 7 minutes", Assert.Single(ActivityCollector.Findings(new ActivityReport { Nvidia = [cards[1] with { SlowedBy = ["power limit"] }] })), StringComparison.Ordinal);

        Assert.Empty(ActivityCollector.ParseNvidia(null, null)); // the driver isn't running
        Assert.Null(Assert.Single(ActivityCollector.ParseNvidia("Card, 50, 10, 90, 0x0", null)).SecondsSlowedByHeat); // an older driver without the counters
    }

    [Fact]
    public void AQuietPcHasNoFindings() =>
        Assert.Empty(ActivityCollector.Findings(new ActivityReport { CpuPercent = 5, Disks = [new DiskActivity("0 C:", 2, 0, 0, 0)] }));

    [Fact]
    public void JumpBagsOwnLoadIsLeftOutAndSaid()
    {
        var processes = new List<ProcessActivity> { new("jumpbag-mcp", 7, 19.2, 1, 0), new("game", 8, 40, 0, 0) };
        var notes = new List<string>();

        Assert.Equal(19.2, ActivityCollector.TakeOut(processes, 7, notes));
        Assert.Equal("game", Assert.Single(processes).Name);
        Assert.Contains("JumpBag itself used 19%", Assert.Single(notes), StringComparison.Ordinal);

        notes.Clear();
        Assert.Equal(1.4, ActivityCollector.TakeOut([new("jumpbag-mcp", 7, 1.4, 0, 0)], 7, notes)); // the sample's own cost
        Assert.Empty(notes);
    }

    [Fact]
    public void SamplesThisPc()
    {
        var report = ActivityCollector.Collect(sampleMs: 300);

        Assert.InRange(report.CpuPercent, 0, 100);
        Assert.NotEmpty(report.Disks);
    }
}
