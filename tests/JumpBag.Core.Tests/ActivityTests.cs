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
    public void AQuietPcHasNoFindings() =>
        Assert.Empty(ActivityCollector.Findings(new ActivityReport { CpuPercent = 5, Disks = [new DiskActivity("0 C:", 2, 0, 0, 0)] }));

    [Fact]
    public void SamplesThisPc()
    {
        var report = ActivityCollector.Collect(sampleMs: 300);

        Assert.InRange(report.CpuPercent, 0, 100);
        Assert.NotEmpty(report.Disks);
    }
}
