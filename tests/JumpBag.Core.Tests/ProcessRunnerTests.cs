using System.Diagnostics;
using JumpBag.Engine;
using JumpBag.Engine.Session;

namespace JumpBag.Core.Tests;

/// <summary>The one way collectors run programs: a timeout that really fires, and no deadlock on a full stream.</summary>
[Collection(nameof(ProcessRunnerTests))] // tests mutate NoDefaultCurrentDirectoryInExePath and Environment.CurrentDirectory
public sealed class ProcessRunnerTests
{
    private const string ExePathVar = "NoDefaultCurrentDirectoryInExePath";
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

    /// <summary>cmd writes the OEM code page, whatever the code page of the console the tests run in.</summary>
    [Fact]
    public void ReadsNamesWithAccentsFromOldAndNewPrograms()
    {
        var old = ProcessRunner.Run(Cmd, ["/c", "echo Zoë"], TimeSpan.FromSeconds(10))!;
        var script = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-Command", ProcessRunner.PowerShellUtf8 + "'Łukasz 山田'"], TimeSpan.FromSeconds(30))!;

        Assert.Equal("Zoë", old.Output.Trim());
        Assert.Equal("Łukasz 山田", script.Output.Trim());
        Assert.Equal("Zoë", ProcessRunner.Decode([0xEF, 0xBB, 0xBF, .. "Zoë"u8]));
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
        using var _ = ProcessRunner.TrackLiveReaders(out var readers);
        var clock = Stopwatch.StartNew();

        // cmd exits at once; the ping it started keeps the output pipe open for about 15 seconds. Run cuts off
        // after 2 s and cancels its reads, so no reader thread waits on the pipe until ping ends.
        var result = ProcessRunner.Run(Cmd, ["/c", "start /b ping -n 15 127.0.0.1"], TimeSpan.FromSeconds(60));

        Assert.NotNull(result);
        Assert.False(result.TimedOut);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        Assert.True(SpinWait.SpinUntil(() => readers() == 0, TimeSpan.FromSeconds(1)), $"still {readers()} reader(s) alive");
    }

    [Fact]
    public void NotesAProgramThatCantStart()
    {
        var notes = new List<string>();

        Assert.Null(ProcessRunner.Run(@"C:\does-not-exist\nothing.exe", [], TimeSpan.FromSeconds(5), notes));
        Assert.Single(notes);
    }

    [Fact]
    public void DisableCurrentDirectorySearchSetsFlagAndStripsOnlyWhenAdded()
    {
        var saved = Environment.GetEnvironmentVariable(ExePathVar);
        try
        {
            Environment.SetEnvironmentVariable(ExePathVar, null);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);

            ProcessRunner.DisableCurrentDirectorySearch();

            Assert.Equal("1", Environment.GetEnvironmentVariable(ExePathVar));
            var start = new ProcessStartInfo(Cmd);
            Assert.True(start.Environment.ContainsKey(ExePathVar));

            ProcessRunner.StripAddedCurrentDirectoryFlag(start);

            Assert.False(start.Environment.ContainsKey(ExePathVar));
            var child = ProcessRunner.Run(Cmd, ["/c", $"if defined {ExePathVar} (echo SET) else (echo UNSET)"], TimeSpan.FromSeconds(10));
            Assert.NotNull(child);
            Assert.Contains("UNSET", child.Output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExePathVar, saved);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);
        }
    }

    [Theory]
    [InlineData("1")]
    [InlineData("0")]
    public void DisableCurrentDirectorySearchLeavesCallerFlagUntouched(string existing)
    {
        var saved = Environment.GetEnvironmentVariable(ExePathVar);
        try
        {
            Environment.SetEnvironmentVariable(ExePathVar, existing);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);

            ProcessRunner.DisableCurrentDirectorySearch();

            Assert.Equal(existing, Environment.GetEnvironmentVariable(ExePathVar));
            var start = new ProcessStartInfo(Cmd);

            ProcessRunner.StripAddedCurrentDirectoryFlag(start);

            Assert.True(start.Environment.TryGetValue(ExePathVar, out var value));
            Assert.Equal(existing, value);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExePathVar, saved);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);
        }
    }

    [Fact]
    public void DoesNotSearchCurrentDirectoryForBareExecutable()
    {
        var savedVar = Environment.GetEnvironmentVariable(ExePathVar);
        var savedDir = Environment.CurrentDirectory;
        var tempDir = Path.Combine(Path.GetTempPath(), "jumpbag-cwd-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), Path.Combine(tempDir, "jbprobe.exe"));
        try
        {
            Environment.SetEnvironmentVariable(ExePathVar, null);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);
            Environment.CurrentDirectory = tempDir;

            var before = ProcessRunner.Run("jbprobe.exe", [], TimeSpan.FromSeconds(10));
            Assert.NotNull(before);
            Assert.True(before.Succeeded);

            ProcessRunner.DisableCurrentDirectorySearch();

            var notes = new List<string>();
            Assert.Null(ProcessRunner.Run("jbprobe.exe", [], TimeSpan.FromSeconds(10), notes));
            Assert.Single(notes);
        }
        finally
        {
            Environment.CurrentDirectory = savedDir;
            Environment.SetEnvironmentVariable(ExePathVar, savedVar);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void ExecRunnerStripsAddedCurrentDirectoryFlag()
    {
        var saved = Environment.GetEnvironmentVariable(ExePathVar);
        var journalDir = Path.Combine(Path.GetTempPath(), "jumpbag-exec-env-" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable(ExePathVar, null);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);
            ProcessRunner.DisableCurrentDirectorySearch();

            var lines = new List<string>();
            var reply = new ExecRunner(new Journal(journalDir)).Run(
                new SessionRequest
                {
                    Program = Cmd,
                    Arguments = ["/c", $"if defined {ExePathVar} (echo SET) else (echo UNSET)"],
                    Approved = true,
                },
                r => { if (r.Text is not null) lines.Add(r.Text); });

            Assert.Equal("exit", reply.Type);
            Assert.Equal(0, reply.Code);
            Assert.Contains(lines, l => l.Contains("UNSET", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExePathVar, saved);
            ProcessRunner.SetCurrentDirectoryFlagForTest(false);
            try
            {
                Directory.Delete(journalDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

[CollectionDefinition(nameof(ProcessRunnerTests), DisableParallelization = true)]
public sealed class ProcessRunnerCollection;
