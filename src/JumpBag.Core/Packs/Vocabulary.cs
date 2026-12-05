namespace JumpBag.Core.Packs;

/// <summary>
/// The fixed words a manifest may use. Built-in providers and checks are reserved here in phase 0;
/// the transaction engine implements them in phase 2. Add a name here only together with its implementation.
/// </summary>
public static class Vocabulary
{
    public static IReadOnlySet<string> Tiers { get; } = Set("auto", "auto-undo", "confirm");

    public static IReadOnlySet<string> Elevation { get; } = Set("none", "required");

    public static IReadOnlySet<string> Reboot { get; } = Set("none", "suggested", "required");

    public static IReadOnlySet<string> Applies { get; } = Set("immediately", "explorer-restart", "sign-out", "reboot", "wsl-restart");

    /// <summary>How a recipe treats an action (see ActionManifest.Recipe).</summary>
    public static IReadOnlySet<string> RecipeKinds { get; } = Set("setting", "one-off", "temporary");

    public static IReadOnlySet<string> RegistryTypes { get; } = Set("String", "ExpandString", "DWord", "QWord", "MultiString", "Binary");

    public static IReadOnlySet<string> Areas { get; } = Set(
        "apps", "audio", "boot", "boot-menu", "caches", "display", "drivers", "files", "input", "network", "power",
        "registry", "scheduled-tasks", "services", "shell", "updates", "wsl");

    /// <summary>Areas holding only regenerable data, which auto-tier actions may clear without an undo.</summary>
    public static IReadOnlySet<string> RegenerableAreas { get; } = Set("caches", "files");

    /// <summary>Areas where a bad change can leave the machine unreachable or unusable.</summary>
    /// <remarks>
    /// Not boot: a dead-man check can't run before Windows starts. A boot change is tried once instead (its apply
    /// calls Start-BootTrial), which the validator requires; boot-menu changes (timeout, default entry) can't stop
    /// Windows starting and need neither.
    /// </remarks>
    public static IReadOnlySet<string> DeadmanAreas { get; } = Set("display", "input", "network");

    /// <summary>
    /// Checks a dead-man's switch may use: built in (they run without pack code or the model) and
    /// taking no arguments (the switch passes none, so a check that needs them would always fail).
    /// </summary>
    public static IReadOnlySet<string> DeadmanChecks { get; } = Set("display_active", "display_confirmed", "dns_answers", "gateway_reachable", "internet_reachable");

    public static IReadOnlySet<string> ParamTypes { get; } = Set(
        "bool", "int", "int[]", "ip", "ip[]", "path", "string", "string[]");

    public static IReadOnlySet<string> Preconditions { get; } = Set(
        "adapter_exists", "delete_allowed", "os_build_at_least", "path_change_allowed", "registry_key_exists", "registry_write_allowed", "service_change_allowed", "service_exists",
        "wsl_distro_exists", "hibernation_supported", "script");

    /// <summary>Built-in warnings: shown in the plan when they apply, never blocking. No script warnings.</summary>
    public static IReadOnlySet<string> Warnings { get; } = Set("windows_update_managed", "component_repair_blocked");

    public static IReadOnlySet<string> CaptureProviders { get; } = Set(
        "audio_defaults", "display_mode", "dns_servers", "registry_value", "service_state",
        "windows_feature", "wsl_config", "wsl_distro", "script");

    public static IReadOnlySet<string> Checks { get; } = Set(
        "audio_default_is", "component_store_healthy", "display_active", "display_confirmed", "display_mode_is", "dns_answers", "dns_servers_equal", "file_absent", "file_exists",
        "gateway_reachable", "internet_reachable", "recycle_bin_empty", "registry_value_absent", "registry_value_equals",
        "resolve", "service_state_is", "windows_feature_is", "wsl_config_is", "script");

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}
