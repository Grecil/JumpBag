using YamlDotNet.Serialization;

namespace JumpBag.Core.Packs;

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

    /// <summary>auto | auto-undo | confirm.</summary>
    public string Tier { get; set; } = "";

    public bool Irreversible { get; set; }
    public string? IrreversibleReason { get; set; }

    /// <summary>none | required.</summary>
    public string Elevation { get; set; } = "";

    /// <summary>none | suggested | required.</summary>
    public string Reboot { get; set; } = "";

    /// <summary>Areas of the system the action changes, such as registry or network.</summary>
    public List<string> Touches { get; set; } = [];

    /// <summary>The commands the action's scripts run. The plan shows them and the engine imports the Windows modules they need; nothing limits a script to them.</summary>
    public List<string> Commands { get; set; } = [];

    public Dictionary<string, ParamSpec> Params { get; set; } = new();

    /// <summary>Each entry has one key: a built-in precondition name, or <c>script</c>.</summary>
    public List<Dictionary<string, object?>> Preconditions { get; set; } = [];

    /// <summary>
    /// Each entry has one key: a built-in warning name. A warning that applies is shown in the plan but never
    /// stops the action: for cases where it may well fail or not help here.
    /// </summary>
    public List<Dictionary<string, object?>> Warnings { get; set; } = [];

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
    /// naming hazard keys in the plan. Used instead of apply, capture, verify and rollback.
    /// </summary>
    public List<RegistryWrite> SetRegistry { get; set; } = [];

    /// <summary>
    /// Declarative display change: the core saves the display's current mode, applies the change, asks the
    /// person to confirm they can see the screen, and restores the saved mode otherwise.
    /// </summary>
    public DisplayChange? SetDisplay { get; set; }

    /// <summary>Declarative default audio device change: the core saves both defaults, switches, verifies and restores.</summary>
    public AudioDefaultChange? SetAudioDefault { get; set; }

    /// <summary>Declarative .wslconfig change: the core saves the file, sets or removes one setting, verifies and restores.</summary>
    public WslConfigChange? SetWslConfig { get; set; }

    /// <summary>True when the core does capture, apply, verify and rollback itself (set_registry, set_display, ...).</summary>
    public bool IsDeclarative => SetRegistry.Count > 0 || SetDisplay is not null || SetAudioDefault is not null || SetWslConfig is not null;

    /// <summary>The engine puts back everything this action saves: no rollback script is needed.</summary>
    public bool RestoredByEngine => IsDeclarative || (Capture.Count > 0 && Capture.All(step => step.ContainsKey("registry_value")));

    /// <summary>The declarative block's name, or null for a scripted action.</summary>
    public string? DeclarativeName =>
        SetWslConfig is not null ? "set_wsl_config"
        : SetAudioDefault is not null ? "set_audio_default"
        : SetDisplay is not null ? "set_display"
        : SetRegistry.Count > 0 ? "set_registry"
        : null;

    /// <summary>When the change takes effect: immediately, explorer-restart, sign-out or reboot.</summary>
    public string? Applies { get; set; }

    /// <summary>
    /// How a recipe treats the action: setting (exported, and checked for drift), one-off (a job done once, such as a
    /// cleanup or a repair: not exported) or temporary (undone by itself or meant to be, such as a pause: not
    /// exported). Default: one-off for irreversible actions, setting otherwise.
    /// </summary>
    public string? Recipe { get; set; }

    /// <summary>The recipe kind, with the default applied.</summary>
    public string RecipeKind => Recipe ?? (Irreversible ? "one-off" : "setting");

    /// <summary>
    /// The parameters that name which setting a run changes, for recipes: runs that agree on them change the same
    /// setting, so a later one replaces an earlier one ([path, name] for a registry value; [] when the action has one
    /// setting, such as the time zone). Default: every parameter, so runs with different parameters are different
    /// settings and none is dropped from a recipe as replaced.
    /// </summary>
    public List<string>? SettingKey { get; set; }

    /// <summary>
    /// Checks that the setting is in place, for recipes (drift, and skipping a step already done), when verify checks
    /// something else, such as a boot change armed for its trial restart rather than in effect. Default: verify.
    /// </summary>
    public List<Dictionary<string, object?>> State { get; set; } = [];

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
        Warnings ??= [];
        Capture ??= [];
        Verify ??= [];
        State ??= [];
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

/// <summary>One .wslconfig setting to set, or (with no value) remove. Values may name parameters, such as "$key".</summary>
public sealed class WslConfigChange
{
    /// <summary>The setting's key, such as memory or networkingMode; its section comes from the list of known settings.</summary>
    public string Key { get; set; } = "";

    /// <summary>The new value; absent to remove the setting so WSL uses its default.</summary>
    public string? Value { get; set; }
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
