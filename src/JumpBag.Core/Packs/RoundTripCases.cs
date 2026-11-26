namespace JumpBag.Core.Packs;

/// <summary>
/// A pack's tests/roundtrip.yaml: how to run its actions for real on a disposable machine. Actions without
/// required parameters are run automatically; the file gives parameters for the rest, or says why one can't
/// be run there.
/// </summary>
public sealed class RoundTripFile
{
    public const string RelativePath = "tests/roundtrip.yaml";

    public List<RoundTripCase> Cases { get; set; } = [];
    public List<RoundTripSkip> Skip { get; set; } = [];

    /// <summary>Null when the pack has no file; problems reading it go to issues.</summary>
    internal static RoundTripFile? Load(string packDir, List<ValidationIssue> issues)
    {
        var path = Path.Combine(packDir, "tests", "roundtrip.yaml");
        if (!File.Exists(path))
            return null;
        var file = YamlLoader.Load<RoundTripFile>(path, issues) ?? new RoundTripFile();
        file.Cases ??= [];
        file.Skip ??= [];
        foreach (var c in file.Cases)
        {
            c.Params ??= [];
            c.With ??= [];
            foreach (var w in c.With)
                w.Params ??= [];
        }

        return file;
    }

    public static RoundTripFile? Load(string packDir) => Load(packDir, []);
}

/// <summary>
/// Run an action with these parameters, after the With actions (run first, undone afterwards: something to
/// remove before testing a removal). Parameters may use {adapter} (the connected network adapter), {scratch}
/// (an empty folder for this run) and {profile} (the user folder).
/// </summary>
public sealed class RoundTripCase
{
    public string Action { get; set; } = "";
    public Dictionary<string, string> Params { get; set; } = [];
    public List<RoundTripStep> With { get; set; } = [];
}

public sealed class RoundTripStep
{
    public string Action { get; set; } = "";
    public Dictionary<string, string> Params { get; set; } = [];
}

/// <summary>An action that can't be round-tripped on a disposable machine, and why (hardware, accounts, WSL...).</summary>
public sealed class RoundTripSkip
{
    public string Action { get; set; } = "";
    public string Reason { get; set; } = "";
}
