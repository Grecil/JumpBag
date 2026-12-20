using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Kernel pool use, leaks shown as growth, trace sessions near the limit, handle leaks.</summary>
public sealed class KernelMemoryTests
{
    private static KernelMemoryReport Report(long nonPaged = 400, long paged = 600, int sessions = 30, params PoolTag[] tags) => new()
    {
        NonPagedPoolMb = nonPaged,
        PagedPoolMb = paged,
        RamMb = 16_000,
        TopTags = [.. tags],
        TraceSessions = [.. Enumerable.Range(0, sessions).Select(i => $"Session{i}")],
        TraceSessionLimit = 64,
    };

    [Fact]
    public void AnOrdinaryPcSaysNothing() =>
        Assert.Empty(KernelMemoryCollector.Findings(Report(tags: new PoolTag("MmSt", 85, 0, 0, KernelMemoryCollector.Owner("MmSt")))));

    [Fact]
    public void LargeNonpagedPoolNamesItsBiggestUser()
    {
        var finding = Assert.Single(KernelMemoryCollector.Findings(Report(nonPaged: 3_000, tags: new PoolTag("NVRM", 1, 2_400, 90_000, KernelMemoryCollector.Owner("NVRM")))));

        Assert.Contains("3000 MB (18% of RAM)", finding, StringComparison.Ordinal);
        Assert.Contains("NVIDIA graphics driver", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void GrowthSinceAnEarlierSampleInTheSameBootMayBeALeak()
    {
        var then = DateTimeOffset.Now.AddHours(-6);
        var sample = new KernelMemoryCollector.Sample(then, then.AddDays(-1), new() { ["Wfpn"] = 40, ["MmSt"] = 80 });
        List<PoolTag> now = [new("Wfpn", 0, 620, 0, KernelMemoryCollector.Owner("Wfpn")), new("MmSt", 95, 0, 0, null), new("Xyz1", 0, 70, 0, null)];

        var growth = KernelMemoryCollector.Growth(sample, now, DateTimeOffset.Now);

        Assert.Equal(["Wfpn", "Xyz1"], growth.Select(g => g.Tag)); // MmSt grew 15 MB: noise; a tag new since then counts from 0
        Assert.Equal(6, growth[0].Hours, precision: 0);
        var finding = Assert.Single(KernelMemoryCollector.Findings(Report() with { Growth = [growth[0]] }));
        Assert.Contains("grew from 40 MB to 620 MB", finding, StringComparison.Ordinal);
        Assert.Contains("Filtering Platform", finding, StringComparison.Ordinal);
        Assert.Contains("isn't proof of a leak", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("is a leak", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(47, false)]
    [InlineData(48, true)] // three quarters of 64
    [InlineData(64, true)]
    public void WarnsAsTraceSessionsNearTheLimit(int sessions, bool warns)
    {
        var findings = KernelMemoryCollector.Findings(Report(sessions: sessions));
        Assert.Equal(warns, findings.Any(f => f.Contains("error 1450", StringComparison.Ordinal)));
    }

    [Fact]
    public void NamesVendorTraceSessions()
    {
        var report = Report() with { TraceSessions = [.. Enumerable.Range(0, 50).Select(i => $"Session{i}"), "NVIDIA-NVTOPPS-NOCAT", "EventLog-Microsoft-Windows-Foo", "8696EAC4-1288-4288-A4EE-49EE431B0AD9"] };

        var finding = Assert.Single(KernelMemoryCollector.Findings(report));
        Assert.Contains("NVIDIA-NVTOPPS-NOCAT, 8696EAC4", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("EventLog-Microsoft", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void FlagsAProcessLeakingHandles()
    {
        var finding = Assert.Single(KernelMemoryCollector.Findings(Report() with { HandleHeavyProcesses = [new("Widget", 180_000), new("explorer", 25_000)] }));
        Assert.Contains("Widget holds 180,000 handles", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("EtwB", "tracing")]
    [InlineData("Toke", "handles")]
    [InlineData("FMfn", "antivirus")]
    [InlineData("Zzzz", null)]
    public void KnowsCommonTags(string tag, string? word)
    {
        var owner = KernelMemoryCollector.Owner(tag);
        if (word is null)
            Assert.Null(owner);
        else
            Assert.Contains(word, owner, StringComparison.Ordinal);
    }
}
