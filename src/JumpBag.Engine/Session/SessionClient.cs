using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace JumpBag.Engine.Session;

/// <summary>Talks to this account's session broker.</summary>
public static class SessionClient
{
    /// <summary>
    /// Whether this account's broker answers, asked over its pipe rather than read from session.json: a packaged app
    /// (Claude Desktop from the Store) sees its own copy of %LOCALAPPDATA%, which the broker doesn't write.
    /// </summary>
    public static bool IsOpen() => Open() is not null;

    /// <summary>The open session, as its broker describes it, or null.</summary>
    public static SessionState? Open()
    {
        try
        {
            return Send(new SessionRequest { Op = "status" }, connectMilliseconds: 300) is { Session: { State: "ready" } session } ? session : null;
        }
        catch (EngineException)
        {
            return null; // a pipe that isn't the broker's is no session
        }
    }

    /// <summary>
    /// Sends one request; each reply goes to <paramref name="onReply"/>, and the last one is returned. Null when no
    /// session is running. Throws when the pipe isn't the broker's: one made by an unelevated program, not by an
    /// elevated JumpBag (its owner would be Administrators).
    /// </summary>
    public static SessionReply? Send(SessionRequest request, Action<SessionReply>? onReply = null, int connectMilliseconds = 2000)
    {
        // Read and write only: asking for generic write would include making pipe instances, which only the broker may.
        using var pipe = new NamedPipeClientStream(".", SessionState.PipeName, PipeAccessRights.ReadWrite, PipeOptions.None, TokenImpersonationLevel.Identification, System.IO.HandleInheritability.None);
        try
        {
            pipe.Connect(connectMilliseconds);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            return null;
        }

        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid)))
            throw new EngineException($"The session pipe belongs to {owner?.Value ?? "no one"}, not to an elevated JumpBag: something else made it. Nothing was sent. End that program, then 'jumpbag session start' again.");

        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);
        writer.WriteLine(JsonSerializer.Serialize(request, SessionState.Json));
        SessionReply? last = null;
        while (reader.ReadLine() is { } line)
        {
            if (JsonSerializer.Deserialize<SessionReply>(line, SessionState.Json) is not { } reply)
                continue;
            last = reply;
            if (reply.Type is "out" or "err")
                onReply?.Invoke(reply);
            else
                break;
        }

        return last;
    }

    /// <summary>
    /// Waits for a broker to say it's ready (it takes the checkpoint first, about 15 seconds). The pipe, not
    /// session.json, says so: a packaged client sees its own copy of %LOCALAPPDATA%. Stops as soon as
    /// <paramref name="whyEnded"/> gives a reason, which it does once the broker is gone.
    /// </summary>
    public static int WaitForReady(Func<SessionReply?> status, Func<string?> whyEnded, TextWriter stdout, TextWriter stderr)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            var ended = whyEnded(); // asked first: one that ends between the two has its reason read on the next turn
            SessionReply? reply = null;
            try
            {
                reply = status();
            }
            catch (IOException)
            {
                // The broker went while it was asked.
            }
            catch (EngineException ex)
            {
                stderr.WriteLine(ex.Message);
                return 1;
            }

            if (reply is { Session: { State: "ready" } state })
            {
                stdout.WriteLine($"Session open until {state.Expires.LocalDateTime:HH:mm}, for {state.Agent?.Name} (process {state.Agent?.Id}) and the commands it runs.");
                stdout.WriteLine(state.Checkpoint is { } checkpoint
                    ? $"Checkpoint {checkpoint} taken first: 'jumpbag diff {checkpoint}' shows what the session changes, 'jumpbag rollback {checkpoint}' puts it back."
                    : state.Error);
                stdout.WriteLine("Run commands with 'jumpbag exec -- <program> <arguments>'. 'jumpbag session end' ends it early.");
                return 0;
            }

            if (ended is not null)
            {
                stderr.WriteLine(ended);
                return 1;
            }

            Thread.Sleep(500);
        }

        stderr.WriteLine("The session didn't start within 3 minutes. 'jumpbag session status' shows whether it's running.");
        return 1;
    }
}
