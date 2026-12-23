using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;
using JumpBag.Engine.Session;

/// <summary>jumpbag session (one UAC prompt, then an elevated broker) and jumpbag exec (a command run through it).</summary>
internal static class SessionCommands
{
    public static int Session(string[] args, TextWriter stdout, TextWriter stderr) => args switch
    {
        ["start", .. var rest] => Start(rest, stdout, stderr),
        ["status"] => Status(stdout),
        ["end"] => End(stdout),
        ["serve", .. var rest] => Serve(rest),
        _ => Usage(stderr),
    };

    private static int Usage(TextWriter stderr)
    {
        stderr.WriteLine("Usage: jumpbag session start [--for 2h] | jumpbag session status | jumpbag session end");
        return 2;
    }

    private static int Start(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var length = TimeSpan.FromHours(2);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--for" && i + 1 < args.Length && Duration(args[++i]) is { } chosen)
                length = chosen;
            else
                return Usage(stderr);
        }

        if (SessionClient.Open() is { } open)
        {
            if (open.WhyNotMine() is { } why)
            {
                stderr.WriteLine($"A session is already open, until {open.Expires.LocalDateTime:HH:mm}. {why} There can be only one: end it with 'jumpbag session end', or wait, then start yours.");
                return 1;
            }

            stdout.WriteLine($"A session is already open, until {open.Expires.LocalDateTime:HH:mm}.");
            return 0;
        }

        // One is still starting (taking its checkpoint): wait for it rather than asking for a second one.
        if (SessionState.Load() is { State: "starting" } starting)
        {
            stdout.WriteLine("A session is starting already; waiting for it.");
            return SessionClient.WaitForReady(
                Status,
                () => SessionState.FailedSince(starting.Started)?.Error
                    ?? (SessionState.Load() is null ? "The session that was starting has stopped. Run 'jumpbag session start' again." : null),
                stdout,
                stderr);
        }

        var parent = ProcessTree.Parents().GetValueOrDefault(Environment.ProcessId);
        if (ProcessTree.Agent(parent, ProcessTree.Identify(Environment.ProcessId)?.Started) is not { } agent)
        {
            stderr.WriteLine("Couldn't tell which program this command came from, so the session would have no owner. Start it from your agent or from a shell in a terminal (PowerShell, cmd or bash), not from the Run box or a shortcut. Nothing was started.");
            return 1;
        }

        var exe = Environment.ProcessPath!;
        var arguments = new List<string> { "session", "serve", "--agent", agent.Id.ToString(CultureInfo.InvariantCulture), "--agent-started", agent.Started.Ticks.ToString(CultureInfo.InvariantCulture), "--minutes", ((int)length.TotalMinutes).ToString(CultureInfo.InvariantCulture) };
        if (JumpBag.Core.ProcessRunner.HostedDll(exe) is { } dll)
            arguments.Insert(0, dll);
        using (var identity = WindowsIdentity.GetCurrent())
            arguments.AddRange(["--user", identity.User!.Value]);

        var elevated = JumpBag.Core.Insight.Elevation.IsElevated();
        stdout.WriteLine(elevated
            ? "Starting the session (this terminal is already elevated, so there's no prompt)."
            : "Windows is asking for administrator rights: accept the UAC prompt to start the session.");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            Verb = elevated ? "" : "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        var asked = DateTimeOffset.Now;
        Process? broker;
        try
        {
            broker = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            stderr.WriteLine(ex.NativeErrorCode == 1223
                ? "The UAC prompt was declined. Nothing was started."
                : $"The session couldn't be started: {ex.Message}");
            return 1;
        }

        using (broker)
        {
            return SessionClient.WaitForReady(
                Status,
                () => SessionState.FailedSince(asked)?.Error ?? (broker is { HasExited: true } ? SessionBroker.WhyEnded(broker.ExitCode) : null),
                stdout,
                stderr);
        }
    }

    private static SessionReply? Status() => SessionClient.Send(new SessionRequest { Op = "status" }, connectMilliseconds: 300);

    private static TimeSpan? Duration(string text)
    {
        if (text.Length < 2)
            return null;
        var unit = text[^1];
        if (!double.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            return null;
        var length = unit switch
        {
            'h' => TimeSpan.FromHours(amount),
            'm' => TimeSpan.FromMinutes(amount),
            _ => (TimeSpan?)null,
        };
        return length is { } chosen && chosen <= TimeSpan.FromHours(12) ? chosen : null;
    }

    private static int Status(TextWriter stdout)
    {
        if (SessionClient.Send(new SessionRequest { Op = "status" }) is not { Session: { } session })
        {
            stdout.WriteLine("No session is open. 'jumpbag session start' opens one (one UAC prompt).");
            return 1;
        }

        stdout.WriteLine($"Session open until {session.Expires.LocalDateTime:HH:mm} ({(int)session.Left.TotalMinutes} min left), for {session.Agent?.Name} (process {session.Agent?.Id}).");
        if (session.Checkpoint is { } checkpoint)
            stdout.WriteLine($"Its checkpoint: {checkpoint}.");
        else if (session.Error is { } error)
            stdout.WriteLine(error);
        return 0;
    }

    private static int End(TextWriter stdout)
    {
        stdout.WriteLine(SessionClient.Send(new SessionRequest { Op = "end" }) is null ? "No session is open." : "Session ended.");
        return 0;
    }

    /// <summary>The broker itself, started by session start with administrator rights.</summary>
    private static int Serve(string[] args)
    {
        int? pid = null;
        long? ticks = null;
        string? user = null;
        var minutes = 120;
        for (var i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--agent": pid = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                case "--agent-started": ticks = long.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                case "--user": user = args[i + 1]; break;
                case "--minutes": minutes = Math.Clamp(int.Parse(args[i + 1], CultureInfo.InvariantCulture), 1, 720); break;
            }
        }

        // Another administrator's password at the UAC prompt: this account has another pipe and another session.json,
        // which the caller never sees, so only the exit code can tell it.
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (user is not null && identity.User?.Value != user)
                return SessionBroker.OtherAccountExitCode;
        }

        if (pid is null || ticks is null || ProcessTree.Identify(pid.Value) is not { } agent || Math.Abs((agent.Started - new DateTime(ticks.Value, DateTimeKind.Utc)).TotalSeconds) > 1)
            return Failed("The program that asked for the session has gone. Nothing was started.");
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return Failed("The session didn't get administrator rights. Nothing was started.");

        var journal = new Journal(Journal.DefaultDirectory);
        var checkpoints = new CheckpointStore(CheckpointStore.DefaultDirectory);
        if (JumpBag.Core.Safety.OtherWriters.Refusal(ActionCommands.DefaultPacksRoot(), journal.Directory, checkpoints.Directory) is { } why)
            return Failed(why);

        try
        {
            return new SessionBroker(agent, TimeSpan.FromMinutes(minutes), journal, checkpoints).Serve();
        }
        catch (Exception ex)
        {
            return Failed($"The session stopped: {EngineException.Describe(ex)}");
        }
    }

    private static int Failed(string error)
    {
        // A running session's state is left alone: this broker failing doesn't end that one.
        if (SessionState.Load() is not { } running || running.BrokerPid == Environment.ProcessId)
            new SessionState { State = "failed", Error = error, Started = DateTimeOffset.Now, BrokerPid = Environment.ProcessId, BrokerStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime() }.Save();
        return 1;
    }

    /// <summary>
    /// Runs this same jumpbag command through the session: jumpbag run and undo, from an unelevated terminal. The
    /// command journals itself, so the broker doesn't journal it a second time as an exec.
    /// </summary>
    public static int Forward(IReadOnlyList<string> arguments, TextWriter stdout, TextWriter stderr)
    {
        var exe = Environment.ProcessPath!;
        var all = arguments.ToList();
        if (JumpBag.Core.ProcessRunner.HostedDll(exe) is { } dll)
            all.Insert(0, dll);
        var request = new SessionRequest { Op = "exec", Program = exe, Arguments = all, Directory = Environment.CurrentDirectory, TimeoutSeconds = ExecRunner.MaxTimeoutSeconds, Forwarded = true, Approved = false };
        void Print(SessionReply reply) => (reply.Type == "err" ? stderr : stdout).WriteLine(reply.Text);
        try
        {
            stderr.WriteLine("(run through the session, with its administrator rights)");
            return SessionClient.Send(request, Print) switch
            {
                { Type: "exit" } done => done.Code ?? 1,
                { Type: "refused" } refused => Fail(refused.Text),
                null => Fail("The session ended before the command could be sent. Nothing was run."),
                _ => Fail("The session stopped answering before the command finished."),
            };
        }
        catch (EngineException ex)
        {
            return Fail(ex.Message);
        }

        int Fail(string? text)
        {
            stderr.WriteLine(text);
            return 1;
        }
    }

    /// <summary>
    /// jumpbag exec [--yes] [--cwd D] [--timeout S] -- program arguments, or --ps "script". Through the session when
    /// one is open; directly when this terminal is elevated.
    /// </summary>
    public static int Exec(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var request = new SessionRequest { Op = "exec" };
        var i = 0;
        for (; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--yes": request.Approved = true; continue;
                case "--cwd" when i + 1 < args.Length: request.Directory = Path.GetFullPath(args[++i]); continue;
                case "--timeout" when i + 1 < args.Length && int.TryParse(args[i + 1], out var seconds): request.TimeoutSeconds = seconds; i++; continue;
                case "--ps" when i + 1 < args.Length:
                    request.Program = "powershell.exe";
                    request.Arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", args[++i]];
                    if (i + 1 < args.Length)
                    {
                        stderr.WriteLine($"--ps takes the whole script as one argument; nothing may follow it (found '{args[i + 1]}'). Nothing was run.");
                        return 2;
                    }

                    continue;
                case "--":
                    i++;
                    break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        stderr.WriteLine($"Unknown exec option: {args[i]}");
                        return 2;
                    }

                    break;
            }

            break;
        }

        if (request.Program is null)
        {
            if (i >= args.Length)
            {
                stderr.WriteLine("Usage: jumpbag exec [--yes] [--cwd <folder>] [--timeout <seconds>] -- <program> [arguments]   or   jumpbag exec --ps \"<script>\"");
                return 2;
            }

            request.Program = args[i];
            request.Arguments = args[(i + 1)..].ToList();
        }

        request.Directory ??= Environment.CurrentDirectory;
        void Print(SessionReply reply) => (reply.Type == "err" ? stderr : stdout).WriteLine(reply.Text);

        SessionReply? result;
        try
        {
            result = SessionClient.Send(request, Print);
        }
        catch (EngineException ex)
        {
            stderr.WriteLine(ex.Message);
            return 1;
        }

        if (result is null)
        {
            if (!JumpBag.Core.Insight.Elevation.IsElevated())
            {
                stderr.WriteLine("exec runs with administrator rights: open a session first ('jumpbag session start', one UAC prompt), or use an elevated terminal. Nothing was run.");
                return 1;
            }

            // A session checked this when it opened.
            var journal = new Journal(Journal.DefaultDirectory);
            result = JumpBag.Core.Safety.OtherWriters.Refusal(ActionCommands.DefaultPacksRoot(), journal.Directory) is { } why
                ? new SessionReply { Type = "refused", Text = why }
                : new ExecRunner(journal).Run(request, Print);
        }

        switch (result.Type)
        {
            case "refused":
                stderr.WriteLine(result.Text);
                return 3;
            case "exit":
                stderr.WriteLine($"[exit {result.Code}; journal entry {result.Entry}]");
                return result.Code ?? 1;
            default:
                stderr.WriteLine("The session stopped answering before the command finished.");
                return 1;
        }
    }
}
