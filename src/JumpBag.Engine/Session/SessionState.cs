using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using JumpBag.Core;

namespace JumpBag.Engine.Session;

/// <summary>A request to the session broker, one JSON line.</summary>
public sealed class SessionRequest
{
    /// <summary>exec, status or end.</summary>
    public string Op { get; set; } = "";
    public string? Program { get; set; }
    public List<string> Arguments { get; set; } = [];
    public string? Directory { get; set; }
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>The person agreed to the hazards this command has (--yes).</summary>
    public bool Approved { get; set; }
    public string RequestedBy { get; set; } = "cli";

    /// <summary>
    /// A jumpbag command forwarded from an unelevated terminal: it journals itself (or changes nothing), so the broker
    /// doesn't journal it again as an exec. Honoured only when the broker sees its own program and a forwarded command
    /// (<see cref="ExecRunner.IsOwnForwardedCommand"/>); anything else is journaled whatever this says.
    /// </summary>
    public bool Forwarded { get; set; }

    /// <summary>
    /// The jumpbag commands that go through an open session from an unelevated terminal: those that change things
    /// apply the safety stop themselves, and the rest only read (with administrator rights they see more: the
    /// Security log, admin-only keys and counters). These run even during a stop, when looking is the point. Commands
    /// that can change something outside the journal's rules (network, repair and drivers fix, setup) aren't here.
    /// </summary>
    public static IReadOnlySet<string> ForwardedCommands { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "run", "undo", "plan", "checkpoint", "capture", "diff", "rollback", "recipe",
        "snapshot", "checkup", "registry", "cim", "events", "crashes", "devices", "repair-status", "power", "policies", "accounts",
        "permissions", "sharing", "activity", "kernel-memory", "settings", "dev", "displays", "printers", "audio", "wsl", "folders",
        "bluetooth", "camera", "disk",
    };

    /// <summary>
    /// The recipe verbs that go through a session: drift reads settings only administrators can, and apply changes them.
    /// show (which fetches with git) and export need no administrator rights, so they always run as the person.
    /// </summary>
    public static IReadOnlySet<string> ForwardedRecipeVerbs { get; } = new HashSet<string>(StringComparer.Ordinal) { "drift", "apply" };

    /// <summary>Whether the jumpbag command line starting at <paramref name="start"/> goes through an open session.</summary>
    public static bool IsForwarded(IReadOnlyList<string> args, int start = 0) =>
        args.Count > start
        && ForwardedCommands.Contains(args[start])
        && (args[start] != "recipe" || (args.Count > start + 1 && ForwardedRecipeVerbs.Contains(args[start + 1])));
}

/// <summary>A reply from the broker, one JSON line: output as it comes, then how it ended.</summary>
public sealed class SessionReply
{
    /// <summary>out, err, refused, exit, status or ended.</summary>
    public string Type { get; set; } = "";
    public string? Text { get; set; }
    public int? Code { get; set; }
    public string? Entry { get; set; }
    public SessionState? Session { get; set; }
}

/// <summary>
/// The running session, as the broker writes it to %LOCALAPPDATA%\JumpBag\session.json: so `session status` and
/// the tray can show it without connecting. Nothing secret is in it; the pipe decides who may use the session.
/// </summary>
public sealed class SessionState
{
    /// <summary>starting, ready or failed.</summary>
    public string State { get; set; } = "starting";
    public string? Error { get; set; }
    public int BrokerPid { get; set; }
    public DateTime BrokerStarted { get; set; }
    public ProcessIdentity? Agent { get; set; }
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset Expires { get; set; }
    public string? Checkpoint { get; set; }

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Tests run a broker beside the real one: their own folder and pipe.</summary>
    internal static string? FolderOverride { get; set; }
    internal static string? PipeNameOverride { get; set; }

    public static string Folder => FolderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag");

    public static string FilePath => Path.Combine(Folder, "session.json");

    /// <summary>One session per account: the pipe is named after the account.</summary>
    public static string PipeName
    {
        get
        {
            if (PipeNameOverride is { } own)
                return own;
            using var identity = WindowsIdentity.GetCurrent();
            return $"jumpbag-session-{identity.User?.Value}";
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        AtomicFile.Write(FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>The session in the file, if its broker is still the process that wrote it.</summary>
    public static SessionState? Load() =>
        Read() is { } state && ProcessTree.Identify(state.BrokerPid) is { } broker && Math.Abs((broker.Started - state.BrokerStarted).TotalSeconds) <= 1
            ? state
            : null; // none, or the broker is gone and the file is left over

    /// <summary>Why a session that was asked for at that time didn't start. Its broker has usually gone by now.</summary>
    public static SessionState? FailedSince(DateTimeOffset asked) =>
        Read() is { State: "failed" } state && state.Started >= asked ? state : null;

    private static SessionState? Read()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<SessionState>(AtomicFile.Read(FilePath), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Delete()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Null when this program may use the session, or else the reason. The broker decides; asking first lets another
    /// agent or terminal go on without the session instead of being refused.
    /// </summary>
    public string? WhyNotMine() => Agent is null || ProcessTree.Descends(Environment.ProcessId, Agent)
        ? null
        : SessionBroker.WhyNotYours(Agent, ProcessTree.LostAt(Environment.ProcessId));

    public TimeSpan Left => Expires - DateTimeOffset.Now;
}
