using System.Diagnostics;

namespace JumpBag.Core.Tests;

/// <summary>The one way collectors run programs: a timeout that really fires, and no deadlock on a full stream.</summary>
public sealed class ProcessRunnerTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public void ReturnsOutputAndExitCode()
    {
        var result = ProcessRunner.Run(Cmd, ["/c", "echo hello& exit 3"], TimeSpan.FromSeconds(10));

        Assert.NotNull(result);
        Assert.False(result.TimedOut);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("hello", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void StopsAProgramThatRunsPastTheTimeout()
    {
        using var _ = ProcessRunner.TrackLiveReaders(out var readers);
        var notes = new List<string>();
        var clock = Stopwatch.StartNew();

        // ping waits a second between pings: 30 of them would take half a minute.
        var result = ProcessRunner.Run(Cmd, ["/c", "ping -n 30 127.0.0.1"], TimeSpan.FromSeconds(1), notes);

        Assert.NotNull(result);
        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        Assert.Contains(notes, n => n.Contains("cmd.exe didn't finish within 1 seconds", StringComparison.Ordinal));
        Assert.True(SpinWait.SpinUntil(() => readers() == 0, TimeSpan.FromSeconds(1)), $"still {readers()} reader(s) alive");
    }

    [Fact]
    public void DoesntDeadlockWhenAProgramFillsStandardError()
    {
        // Far more than a pipe's buffer, written to stderr before anything on stdout.
        var result = ProcessRunner.Run(Cmd, ["/c", "(for /l %i in (1,1,4000) do @echo error line %i 1>&2)& echo done"], TimeSpan.FromSeconds(60));

        Assert.NotNull(result);
        Assert.False(result.TimedOut);
        Assert.Contains("done", result.Output, StringComparison.Ordinal);
        Assert.Contains("error line 4000", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnsSoonWhenABackgroundChildKeepsTheOutputOpen()
    {
        var clock = Stopwatch.StartNew();

        // cmd exits at once; the ping it started keeps the output pipe open for about 15 seconds.
        var result = ProcessRunner.Run("cmd.exe", ["/c", "start /b ping -n 15 127.0.0.1"], TimeSpan.FromSeconds(60));

        Assert.NotNull(result);
        Assert.False(result.TimedOut);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public void CancelsBlockedReadersWhenABackgroundChildKeepsPipesOpen()
    {
        using var _ = ProcessRunner.TrackLiveReaders(out var readers);
        var clock = Stopwatch.StartNew();

        // ping -n 10 lives ~9 seconds while holding stdout/stderr open; Drain must cut off at ~2 s and cancel both readers.
        var result = ProcessRunner.Run(Cmd, ["/c", "start /b ping -n 10 127.0.0.1"], TimeSpan.FromSeconds(60));

        Assert.NotNull(result);
        Assert.False(result.TimedOut);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"took {clock.Elapsed}");
        Assert.True(SpinWait.SpinUntil(() => readers() == 0, TimeSpan.FromSeconds(1)), $"still {readers()} reader(s) alive");
    }

    [Fact]
    public void NotesAProgramThatCantStart()
    {
        var notes = new List<string>();

        Assert.Null(ProcessRunner.Run(@"C:\does-not-exist\nothing.exe", [], TimeSpan.FromSeconds(5), notes));
        Assert.Single(notes);
    }
}
