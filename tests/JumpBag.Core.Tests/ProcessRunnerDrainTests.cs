using System.Diagnostics;

namespace JumpBag.Core.Tests;

/// <summary>Output already read must not be dropped when a background child keeps the pipe open.</summary>
public sealed class ProcessRunnerDrainTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public void KeepsOutputThatArrivedBeforePipeCutoff()
    {
        using var _ = ProcessRunner.TrackLiveReaders(out var readers);
        var clock = Stopwatch.StartNew();

        var result = ProcessRunner.Run(Cmd, ["/c", "echo before-child& start /b ping -n 15 127.0.0.1"], TimeSpan.FromSeconds(60));

        Assert.NotNull(result);
        Assert.False(result.TimedOut);
        Assert.Contains("before-child", result.Output, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        Assert.True(SpinWait.SpinUntil(() => readers() == 0, TimeSpan.FromSeconds(1)), $"still {readers()} reader(s) alive");
    }
}
