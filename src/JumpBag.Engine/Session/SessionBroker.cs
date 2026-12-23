using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using JumpBag.Engine.Checkpoints;

namespace JumpBag.Engine.Session;

/// <summary>
/// The session: one process, started elevated after the one UAC prompt, that runs commands for the agent until it
/// expires or is ended. Commands it starts inherit its administrator rights; nothing else is borrowed. Who may use it:
/// <list type="bullet">
/// <item>the pipe opens only for this account, from this PC;</item>
/// <item>exec is taken only from the agent's process tree (the agent that started the session, and its children,
/// such as its shells and the JumpBag MCP server). Status and end are taken from any of your programs, as the tray.</item>
/// </list>
/// Programs already running as you could still reach the agent's tree: that is accepted risk 6.
/// </summary>
public sealed class SessionBroker(ProcessIdentity agent, TimeSpan length, Journal journal, CheckpointStore checkpoints)
{
    /// <summary>The exit code of a broker that found another one still running (EX_TEMPFAIL).</summary>
    public const int BusyExitCode = 75;

    /// <summary>The exit code of a broker that got another account's rights: its pipe isn't one the caller may open.</summary>
    public const int OtherAccountExitCode = 77;

    private readonly CancellationTokenSource stop = new();

    internal Func<CheckpointRequest, CheckpointInfo>? CreateCheckpoint { get; init; }
    internal Func<bool, NamedPipeServerStream> CreatePipe { get; init; } = NewPipe;

    /// <summary>How long a program that connected may take to send its request.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public SessionState State { get; } = new();

    /// <summary>Takes the session's checkpoint, then serves until the session ends. Returns the process's exit code.</summary>
    public int Serve()
    {
        // One session per account, claimed before anything is written: a second broker (a second session start
        // during the first one's checkpoint) leaves the first one's state alone and exits.
        using var claim = new Mutex(initiallyOwned: false, $@"Local\{SessionState.PipeName}");
        try
        {
            if (!claim.WaitOne(0))
                return BusyExitCode;
        }
        catch (AbandonedMutexException)
        {
            // An earlier broker died without letting go: the claim is now this one's.
        }

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        State.BrokerPid = self.Id;
        State.BrokerStarted = self.StartTime.ToUniversalTime();
        State.Agent = agent;
        State.Started = DateTimeOffset.Now;
        State.Expires = State.Started + length;
        State.Save();

        NamedPipeServerStream first;
        try
        {
            first = CreatePipe(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            State.State = "failed";
            State.Error = $"The session's pipe is already taken by another program ({ex.Message}). Nothing was started.";
            State.Save();
            return 1;
        }

        // Every session starts with a checkpoint, taken with the session's rights: diff and rollback against it put
        // back what the session's commands changed. Requests wait for it.
        try
        {
            State.Checkpoint = (CreateCheckpoint ?? new TimeMachine(checkpoints, journal).Create)(new CheckpointRequest($"session {State.Started.LocalDateTime:yyyy-MM-dd HH:mm}")).Id;
        }
        catch (Exception ex) // whatever it is, the session still works, and its owner is told it has no checkpoint
        {
            State.Error = $"The session's checkpoint couldn't be taken ({EngineException.Describe(ex)}). 'jumpbag checkpoint' takes one by hand.";
        }

        State.State = "ready";
        State.Save();

        // Ends when its time is up, or when the agent is gone (no one is left to use it).
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (DateTimeOffset.Now >= State.Expires || ProcessTree.Identify(agent.Id) is not { } alive || Math.Abs((alive.Started - agent.Started).TotalSeconds) > 1)
                    stop.Cancel();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stop.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
        });

        var running = new List<Task>();
        var pipe = first;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    pipe.WaitForConnectionAsync(stop.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var connected = pipe;
                lock (running)
                {
                    running.RemoveAll(t => t.IsCompleted);
                    running.Add(Task.Run(() => Handle(connected)));
                }

                pipe = CreatePipe(false);
            }
        }
        finally
        {
            // No new commands from here; a command still running finishes (or hits its own timeout), so its output
            // reaches the caller and its journal entry is finished.
            pipe.Dispose();
            Task[] left;
            lock (running)
                left = [.. running];
            Task.WaitAll(left);
            SessionState.Delete();
        }

        return 0;
    }

    /// <summary>What a broker's exit code says about a session that didn't start.</summary>
    public static string WhyEnded(int exitCode) => exitCode switch
    {
        BusyExitCode => "Another session is still running, or still ending. 'jumpbag session status' shows it: wait for it to end, then try again.",
        OtherAccountExitCode => "The UAC prompt was answered with another account's password, so the session would have belonged to that account. Nothing was started. A session needs an account that is an administrator itself.",
        _ => $"The session stopped before it was ready (exit code {exitCode}).",
    };

    /// <summary>
    /// A pipe instance only this account can open, never from the network. New instances can be made only by
    /// Administrators, which an unelevated program isn't even when it's you: otherwise one could add its own
    /// instance of this pipe and take requests meant for the session.
    /// </summary>
    private static NamedPipeServerStream NewPipe(bool firstInstance)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        var options = PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(SessionState.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options, 0, 0, security);
    }

    private void Handle(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                void Write(SessionReply reply)
                {
                    lock (writer)
                        writer.WriteLine(JsonSerializer.Serialize(reply, SessionState.Json));
                }

                // The request comes first and at once: a program that connects and says nothing must not keep the session open.
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                patience.CancelAfter(RequestTimeout);
                if (reader.ReadLineAsync(patience.Token).AsTask().GetAwaiter().GetResult() is not { } line || JsonSerializer.Deserialize<SessionRequest>(line, SessionState.Json) is not { } request)
                    return;

                switch (request.Op)
                {
                    case "status":
                        Write(new SessionReply { Type = "status", Session = State });
                        break;
                    case "end":
                        Write(new SessionReply { Type = "ended" });
                        stop.Cancel();
                        break;
                    case "exec":
                        var client = ClientId(pipe);
                        if (client is null || !ProcessTree.Descends(client.Value, agent))
                        {
                            Write(new SessionReply { Type = "refused", Text = WhyNotYours(agent, client is { } id ? ProcessTree.LostAt(id) : null) + " Nothing was run." });
                            break;
                        }

                        Write(new ExecRunner(journal).Run(request, Write));
                        break;
                    default:
                        Write(new SessionReply { Type = "refused", Text = $"Unknown request '{request.Op}'." });
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or ObjectDisposedException or OperationCanceledException)
            {
                // It said nothing, or the client went away mid-command; the command itself has finished or been stopped.
            }
        }
    }

    /// <param name="lostAt">Where the way from the caller up to its agent breaks off, if it does.</param>
    internal static string WhyNotYours(ProcessIdentity agent, ProcessIdentity? lostAt)
    {
        // Git Bash replaces the process that runs a script file, so the script's parent is gone while it runs.
        var script = lostAt?.Name.ToLowerInvariant() is "bash" or "sh"
            ? " This command seems to come from a script file that Git Bash runs, and that hides who started it. Run jumpbag outside the script, or load the script into your shell ('. script.sh')."
            : "";
        return $"This session belongs to {agent.Name} (process {agent.Id}) and takes commands only from it and its children.{script}";
    }

    private static int? ClientId(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id) ? (int)id : null;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
}
