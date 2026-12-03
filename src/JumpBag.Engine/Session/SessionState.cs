using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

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
        "bluetooth", "camera",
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

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag");

    public static string FilePath => Path.Combine(Folder, "session.json");

    /// <summary>One session per account: the pipe is named after the account.</summary>
    public static string PipeName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return $"jumpbag-session-{identity.User?.Value}";
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, Json));
        File.Move(FilePath + ".tmp", FilePath, overwrite: true);
    }

    /// <summary>The session in the file, if its broker is still the process that wrote it.</summary>
    public static SessionState? Load()
    {
        try
        {
            if (!File.Exists(FilePath) || JsonSerializer.Deserialize<SessionState>(File.ReadAllText(FilePath), Json) is not { } state)
                return null;
            if (ProcessTree.Identify(state.BrokerPid) is not { } broker || Math.Abs((broker.Started - state.BrokerStarted).TotalSeconds) > 1)
                return null; // the broker is gone; the file is left over
            return state;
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

    public TimeSpan Left => Expires - DateTimeOffset.Now;
}
