namespace Agent.Core.Packs;

/// <summary>
/// The fixed words a manifest may use. Built-in providers and checks are reserved here in phase 0;
/// the transaction engine implements them in phase 2. Add a name here only together with its implementation.
/// </summary>
public static class Vocabulary
{
    public static IReadOnlySet<string> Tiers { get; } = Set("auto", "auto-undo", "confirm");

    public static IReadOnlySet<string> Elevation { get; } = Set("none", "required");

    public static IReadOnlySet<string> Reboot { get; } = Set("none", "suggested", "required");

    public static IReadOnlySet<string> Applies { get; } = Set("immediately", "explorer-restart", "sign-out", "reboot");

    public static IReadOnlySet<string> RegistryTypes { get; } = Set("String", "ExpandString", "DWord", "QWord", "MultiString", "Binary");

    public static IReadOnlySet<string> Areas { get; } = Set(
        "apps", "boot", "display", "drivers", "files", "input", "network", "power",
        "registry", "scheduled-tasks", "services", "shell", "updates", "wsl");

    /// <summary>Areas where a bad change can leave the machine unreachable or unusable.</summary>
    public static IReadOnlySet<string> DeadmanAreas { get; } = Set("boot", "display", "input", "network");

    public static IReadOnlySet<string> ParamTypes { get; } = Set(
        "bool", "int", "int[]", "ip", "ip[]", "path", "string", "string[]");

    public static IReadOnlySet<string> Preconditions { get; } = Set(
        "adapter_exists", "os_build_at_least", "registry_key_exists", "registry_write_allowed", "service_change_allowed", "service_exists",
        "wsl_distro_exists", "script");

    public static IReadOnlySet<string> CaptureProviders { get; } = Set(
        "adapter_settings", "appx_package", "dns_servers", "driver_package", "file",
        "registry_key", "registry_value", "scheduled_task", "service_state",
        "wsl_config", "wsl_distro", "script");

    public static IReadOnlySet<string> Checks { get; } = Set(
        "appx_package_absent", "dns_servers_equal", "driver_version_is", "file_absent", "file_exists",
        "gateway_reachable", "internet_reachable", "recycle_bin_empty", "registry_value_absent", "registry_value_equals",
        "resolve", "service_state_is", "script");

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
}
