using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Graphics driver trouble that never became a blue screen: Windows' Display 4101 and NVIDIA's own events.</summary>
public sealed class GraphicsErrorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 18, 10, 26, TimeSpan.Zero);

    private static GraphicsError Event(int seconds, int id, params string[] data) =>
        CrashCollector.FromGraphicsEvent(Start.AddSeconds(seconds), id, data.Select((v, i) => (v, i)).ToDictionary(d => $"param{d.i + 1}", d => d.v));

    [Fact]
    public void WindowsNamesTheDriverItRestarted()
    {
        var e = Event(0, 4101, "amdwddmg", "");

        Assert.Equal(("amdwddmg", true), (e.Driver, e.Reset));
        Assert.Empty(e.Messages);
    }

    [Fact]
    public void NvidiasEventsAreResetsOnlyWhenTheySaySo()
    {
        var error = Event(0, 153, @"\Device\Video3", "Error occurred on GPUID: 100");
        var reset = Event(0, 153, @"\Device\Video3", "Resetting TDR occurred on GPUID:100");

        Assert.Equal((false, "Error occurred on GPUID: 100"), (error.Reset, Assert.Single(error.Messages)));
        Assert.True(reset.Reset);
        Assert.Empty(Event(0, 14, @"\Device\Video3").Messages);
    }

    [Fact]
    public void OneHangIsOneEntryAndTwoCardsAreTwo()
    {
        const string device = @"\Device\Video3";
        var hangs = CrashCollector.OnePerHang(
        [
            Event(0, 153, device, "Resetting TDR occurred on GPUID:100"),
            Event(2, 153, device, "Reset TDR occurred on GPUID:100"),
            Event(50, 4101, "nvlddmkm"),
            Event(100, 153, device, "Reset TDR occurred on GPUID:100"), // 100 seconds after the first, 50 after the one before
            Event(3, 4101, "igfxn"),
            Event(3600, 13, device, "Graphics Exception"),
        ]);

        Assert.Equal([("nvlddmkm", false, 1), ("igfxn", true, 1), ("nvlddmkm", true, 4)], hangs.Select(h => (h.Driver, h.Reset, h.Events)));
        Assert.Equal(2, hangs[2].Messages.Count);
        Assert.Equal(Start, hangs[2].Time);
    }

    [Fact]
    public void EveryResetIsAFindingAndAStrayErrorIsnt()
    {
        GraphicsError Error(int hours) => new(Start.AddHours(-hours), "nvlddmkm", false, 1, ["Error occurred on GPUID: 100"]);

        Assert.Empty(CrashCollector.GraphicsFindings([]));
        Assert.Empty(CrashCollector.GraphicsFindings([Error(0), Error(5)]));
        Assert.Contains("logged errors 3 time(s) without a restart, last on 2026-12-05 18:10", Assert.Single(CrashCollector.GraphicsFindings([Error(0), Error(5), Error(9)])), StringComparison.Ordinal);
        Assert.Contains("(amdwddmg) stopped responding and was restarted 1 time(s)", Assert.Single(CrashCollector.GraphicsFindings([Event(0, 4101, "amdwddmg")])), StringComparison.Ordinal);
    }
}
