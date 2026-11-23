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

    /// <summary>
    /// Declarative registry tweak: the core saves, writes, verifies and restores these values itself,
    /// refusing protected keys. Used instead of apply, capture, verify and rollback.
    /// </summary>
    public List<RegistryWrite> SetRegistry { get; set; } = [];

    /// <summary>
    /// Declarative display change: the core saves the display's current mode, applies the change, asks the
    /// person to confirm they can see the screen, and restores the saved mode otherwise.
    /// </summary>
    public DisplayChange? SetDisplay { get; set; }

    /// <summary>Declarative default audio device change: the core saves both defaults, switches, verifies and restores.</summary>
    public AudioDefaultChange? SetAudioDefault { get; set; }

    /// <summary>When the change takes effect: immediately, explorer-restart, sign-out or reboot.</summary>
    public string? Applies { get; set; }

    internal void Normalize()
    {
        SetRegistry ??= [];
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

/// <summary>One registry value a declarative tweak sets. Value formats match the registry pack's.</summary>
public sealed class RegistryWrite
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>String, ExpandString, DWord, QWord, MultiString or Binary.</summary>
    public string Type { get; set; } = "";

    public string Value { get; set; } = "";
}

/// <summary>One display setting to change. Values may name parameters, such as "$hz".</summary>
public sealed class DisplayChange
{
    /// <summary>The display as get_displays names it, or its source such as \\.\DISPLAY1.</summary>
    public string Display { get; set; } = "";

    public string? RefreshHz { get; set; }

    /// <summary>"on" or "off".</summary>
    public string? Hdr { get; set; }
}

/// <summary>Which device becomes the default. Values may name parameters, such as "$device".</summary>
public sealed class AudioDefaultChange
{
    /// <summary>The device as get_audio_devices names it.</summary>
    public string Device { get; set; } = "";

    /// <summary>playback or recording.</summary>
    public string Direction { get; set; } = "";

    /// <summary>all (apps and calls), apps, or calls.</summary>
    public string Role { get; set; } = "all";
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
