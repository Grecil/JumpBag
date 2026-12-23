using System.Diagnostics;
using System.Runtime.InteropServices;
using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;
using JumpBag.Engine.Session;

namespace JumpBag.Core.Tests;

/// <summary>Session startup surfaces checkpoint errors, busy brokers, different accounts, and dead brokers immediately.</summary>
[Collection(nameof(SessionStartTests))] // overrides static SessionState paths in-process
public sealed class SessionStartTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-session-start", Guid.NewGuid().ToString("N"));
    private readonly string pipeName = $"jumpbag-session-test-{Guid.NewGuid():N}";
    private readonly string? previousFolder = SessionState.FolderOverride;
    private readonly string? previousPipe = SessionState.PipeNameOverride;

    public SessionStartTests()
    {
        Directory.CreateDirectory(root);
        SessionState.FolderOverride = Path.Combine(root, "session");
        SessionState.PipeNameOverride = pipeName;
    }

    public void Dispose()
    {
        SessionState.FolderOverride = previousFolder;
        SessionState.PipeNameOverride = previousPipe;
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task CheckpointFailureReachesClientImmediatelyWithoutWaiting()
    {
        var journal = new Journal(Path.Combine(root, "journal"));
        var checkpoints = new CheckpointStore(Path.Combine(root, "checkpoints"));
        var self = ProcessTree.Identify(Environment.ProcessId)!;
        var broker = new SessionBroker(self, TimeSpan.FromMinutes(1), journal, checkpoints)
        {
            CreateCheckpoint = _ => throw new AggregateException(new COMException("scheduler failed")),
            // Production restricts extra pipe instances to Administrators; this test runs unelevated.
            CreatePipe = first => new System.IO.Pipes.NamedPipeServerStream(
                pipeName,
                System.IO.Pipes.PipeDirection.InOut,
                System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances,
                System.IO.Pipes.PipeTransmissionMode.Byte,
                System.IO.Pipes.PipeOptions.Asynchronous | (first ? System.IO.Pipes.PipeOptions.FirstPipeInstance : System.IO.Pipes.PipeOptions.None)),
        };

        var serveTask = Task.Run(broker.Serve);
        try
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var clock = Stopwatch.StartNew();

            SessionReply? SendRaw(string op)
            {
                using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeAccessRights.ReadWrite, System.IO.Pipes.PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification, HandleInheritability.None);
                try
                {
                    pipe.Connect(200);
                }
                catch (Exception ex) when (ex is TimeoutException or IOException)
                {
                    return null;
                }

                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, leaveOpen: true);
                writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(new SessionRequest { Op = op }, SessionState.Json));
                return reader.ReadLine() is { } line
                    ? System.Text.Json.JsonSerializer.Deserialize<SessionReply>(line, SessionState.Json)
                    : null;
            }

            // Connect without the elevated-owner check so this test runs unelevated.
            var code = SessionClient.WaitForReady(
                () => SendRaw("status"),
                () => serveTask.IsCompleted ? SessionBroker.WhyEnded(serveTask.Result) : null,
                stdout,
                stderr);

            Assert.True(code == 0, $"code={code}, stderr={stderr}, stdout={stdout}, brokerState={broker.State.State}, brokerError={broker.State.Error}");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
            Assert.Contains("scheduler failed", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("COMException", stdout.ToString(), StringComparison.Ordinal);

            SendRaw("end");
            var exitCode = await serveTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, exitCode);
        }
        finally
        {
            if (!serveTask.IsCompleted)
            {
                try
                {
                    using var endPipe = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeAccessRights.ReadWrite, System.IO.Pipes.PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification, HandleInheritability.None);
                    endPipe.Connect(500);
                    using var writer = new StreamWriter(endPipe, leaveOpen: true) { AutoFlush = true };
                    writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(new SessionRequest { Op = "end" }, SessionState.Json));
                }
                catch
                {
                }
                await serveTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task AProgramThatConnectsAndSaysNothingDoesNotKeepTheSessionOpen()
    {
        var self = ProcessTree.Identify(Environment.ProcessId)!;
        var broker = new SessionBroker(self, TimeSpan.FromSeconds(1), new Journal(Path.Combine(root, "journal")), new CheckpointStore(Path.Combine(root, "checkpoints")))
        {
            CreateCheckpoint = _ => throw new IOException("not needed here"),
            CreatePipe = first => new System.IO.Pipes.NamedPipeServerStream(
                pipeName,
                System.IO.Pipes.PipeDirection.InOut,
                System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances,
                System.IO.Pipes.PipeTransmissionMode.Byte,
                System.IO.Pipes.PipeOptions.Asynchronous | (first ? System.IO.Pipes.PipeOptions.FirstPipeInstance : System.IO.Pipes.PipeOptions.None)),
        };
        var serve = Task.Run(broker.Serve);
        using var silent = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut);
        await silent.ConnectAsync(5000);

        // The session's time is up after a second. Its end is checked every 5.
        Assert.Equal(0, await serve.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task AProgramThatSaysNothingIsDroppedWhileTheSessionGoesOn()
    {
        var self = ProcessTree.Identify(Environment.ProcessId)!;
        var broker = new SessionBroker(self, TimeSpan.FromMinutes(5), new Journal(Path.Combine(root, "journal")), new CheckpointStore(Path.Combine(root, "checkpoints")))
        {
            CreateCheckpoint = _ => throw new IOException("not needed here"),
            CreatePipe = Pipe,
            RequestTimeout = TimeSpan.FromMilliseconds(200),
        };
        var serve = Task.Run(broker.Serve);
        using var silent = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await silent.ConnectAsync(5000);

        // The broker closes the connection, so the read ends with nothing.
        Assert.Equal(0, await silent.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(serve.IsCompleted);

        using var ender = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        await ender.ConnectAsync(5000);
        await ender.WriteAsync("{\"op\":\"end\"}\n"u8.ToArray());
        Assert.Contains("ended", await new StreamReader(ender).ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)), StringComparison.Ordinal);
        Assert.Equal(0, await serve.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task ExecIsRefusedForAProgramOutsideTheAgentsTree()
    {
        // A live program that this test doesn't descend from.
        using var stranger = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var refused = await ExecThroughASessionOf(ProcessTree.Identify(stranger.Id)!, "stranger");
            Assert.Equal("refused", refused.Type);
            Assert.Contains("takes commands only from it and its children", refused.Text, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "stranger"), "*.json")); // nothing ran, so nothing is journaled

            // A request that calls itself a forwarded JumpBag command gets no further.
            Assert.Equal("refused", (await ExecThroughASessionOf(ProcessTree.Identify(stranger.Id)!, "forwarded", forwarded: true)).Type);

            // The jumpbag command knows before it asks, so it can go on without the session.
            Assert.Contains("takes commands only from it and its children", new SessionState { Agent = ProcessTree.Identify(stranger.Id) }.WhyNotMine(), StringComparison.Ordinal);
            Assert.Null(new SessionState { Agent = ProcessTree.Identify(Environment.ProcessId) }.WhyNotMine());

            // The same command from the agent itself runs.
            var ran = await ExecThroughASessionOf(ProcessTree.Identify(Environment.ProcessId)!, "own");
            Assert.Equal("exit", ran.Type);
            Assert.Equal(0, ran.Code);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "own"), "*.json"));
        }
        finally
        {
            stranger.Kill();
        }
    }

    /// <summary>Runs "echo x" through a session that belongs to the agent, and returns the last reply.</summary>
    private async Task<SessionReply> ExecThroughASessionOf(ProcessIdentity agent, string journal, bool forwarded = false)
    {
        Directory.CreateDirectory(Path.Combine(root, journal));
        var broker = new SessionBroker(agent, TimeSpan.FromMinutes(1), new Journal(Path.Combine(root, journal)), new CheckpointStore(Path.Combine(root, "checkpoints")))
        {
            CreateCheckpoint = _ => throw new IOException("not needed here"),
            CreatePipe = Pipe,
        };
        var serve = Task.Run(broker.Serve);
        try
        {
            return await Ask($$"""{"op":"exec","program":"cmd.exe","arguments":["/c","echo","x"],"forwarded":{{(forwarded ? "true" : "false")}}}""");
        }
        finally
        {
            await Ask("""{"op":"end"}""");
            Assert.Equal(0, await serve.WaitAsync(TimeSpan.FromSeconds(20)));
        }

        async Task<SessionReply> Ask(string request)
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000);
            await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(request + "\n"));
            using var reader = new StreamReader(pipe);
            SessionReply? last = null;
            while (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) is { } line)
                last = System.Text.Json.JsonSerializer.Deserialize<SessionReply>(line, SessionState.Json);
            return last!;
        }
    }

    private System.IO.Pipes.NamedPipeServerStream Pipe(bool first) => new(
        pipeName,
        System.IO.Pipes.PipeDirection.InOut,
        System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances,
        System.IO.Pipes.PipeTransmissionMode.Byte,
        System.IO.Pipes.PipeOptions.Asynchronous | (first ? System.IO.Pipes.PipeOptions.FirstPipeInstance : System.IO.Pipes.PipeOptions.None));

    [Fact]
    public async Task SecondBrokerReturnsBusyExitCodeWhileFirstHoldsMutex()
    {
        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var held = new Mutex(initiallyOwned: true, $@"Local\{pipeName}");
            acquired.Set();
            release.Wait();
            held.ReleaseMutex();
        });
        holder.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            var journal = new Journal(Path.Combine(root, "journal"));
            var checkpoints = new CheckpointStore(Path.Combine(root, "checkpoints"));
            var self = ProcessTree.Identify(Environment.ProcessId)!;
            var broker = new SessionBroker(self, TimeSpan.FromMinutes(1), journal, checkpoints);

            // Run the second broker on another thread because Mutex is re-entrant on the owning thread.
            var exitCode = await Task.Run(broker.Serve);
            Assert.Equal(SessionBroker.BusyExitCode, exitCode);
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(SessionBroker.BusyExitCode, "still running, or still ending")]
    [InlineData(SessionBroker.OtherAccountExitCode, "another account")]
    [InlineData(1, "exit code 1")]
    public void StopsWaitingWithAReasonWhenTheBrokerEnds(int exitCode, string expected)
    {
        var stderr = new StringWriter();

        var code = SessionClient.WaitForReady(() => null, () => SessionBroker.WhyEnded(exitCode), new StringWriter(), stderr);

        Assert.Equal(1, code);
        Assert.Contains(expected, stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsWhyAStartFailedAfterItsBrokerIsGoneButNotAnOlderFailure()
    {
        var asked = DateTimeOffset.Now;
        new SessionState
        {
            State = "failed",
            Error = "The session didn't get administrator rights. Nothing was started.",
            Started = asked.AddSeconds(1),
            BrokerPid = Environment.ProcessId,
            BrokerStarted = DateTime.UtcNow.AddDays(-1), // another process had this id
        }.Save();

        Assert.Null(SessionState.Load());
        Assert.Contains("administrator rights", SessionState.FailedSince(asked)!.Error, StringComparison.Ordinal);
        Assert.Null(SessionState.FailedSince(asked.AddSeconds(2)));
    }
}

[CollectionDefinition(nameof(SessionStartTests), DisableParallelization = true)]
public sealed class SessionStartCollection;
