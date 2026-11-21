using YamlDotNet.Serialization;

namespace Agent.Core.Packs;

/// <summary>Contents of a pack's <c>pack.yaml</c>.</summary>
public sealed class PackManifest
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public List<string> Maintainers { get; set; } = [];
    public int MinWindowsBuild { get; set; }

    internal void Normalize()
    {
        Name ??= "";
        Version ??= "";
        Title ??= "";
        Maintainers ??= [];
    }
}

/// <summary>Contents of one action manifest in a pack's <c>actions/</c> folder.</summary>
public sealed class ActionManifest
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>auto | auto-undo | confirm. The Never tier lives in the core, not in packs.</summary>
    public string Tier { get; set; } = "";

    public bool Irreversible { get; set; }
    public string? IrreversibleReason { get; set; }

    /// <summary>none | required.</summary>
    public string Elevation { get; set; } = "";

    /// <summary>none | suggested | required.</summary>
    public string Reboot { get; set; } = "";

    /// <summary>Areas of the system the action changes, such as registry or network.</summary>
    public List<string> Touches { get; set; } = [];

    /// <summary>The only commands the action's scripts may run. The engine enforces this list.</summary>
    public List<string> Commands { get; set; } = [];

    public Dictionary<string, ParamSpec> Params { get; set; } = new();

    /// <summary>Each entry has one key: a built-in precondition name, or <c>script</c>.</summary>
    public List<Dictionary<string, object?>> Preconditions { get; set; } = [];

    /// <summary>Each entry has one key: a built-in capture provider name, or <c>script</c>.</summary>
    public List<Dictionary<string, object?>> Capture { get; set; } = [];

    /// <summary>Script reference in the form <c>name.ps1#Function</c>.</summary>
    public string? Apply { get; set; }

    /// <summary>Each entry has one key: a built-in check name, or <c>script</c>.</summary>
    public List<Dictionary<string, object?>> Verify { get; set; } = [];

    /// <summary>Script reference in the form <c>name.ps1#Function</c>.</summary>
    public string? Rollback { get; set; }

    public DeadmanSpec? Deadman { get; set; }

    internal void Normalize()
    {
        Id ??= "";
        Version ??= "";
        Title ??= "";
        Tier ??= "";
        Elevation ??= "";
        Reboot ??= "";
        Touches ??= [];
        Commands ??= [];
        Params ??= new();
        Preconditions ??= [];
        Capture ??= [];
        Verify ??= [];
    }
}

public sealed class ParamSpec
{
    public string Type { get; set; } = "";
    public bool Required { get; set; }

    /// <summary>Maximum item count for list types, or maximum value for int.</summary>
    public int? Max { get; set; }

    /// <summary>Maximum length for string values.</summary>
    public int? MaxLength { get; set; }

    /// <summary>For string parameters: the only values allowed (matched without regard to case).</summary>
    public List<string>? Values { get; set; }
}

/// <summary>Offline auto-revert: if the check fails within the window, the engine rolls back on its own.</summary>
public sealed class DeadmanSpec
{
    [YamlMember(Alias = "window_s")]
    public int WindowSeconds { get; set; }

    public string Check { get; set; } = "";
}
