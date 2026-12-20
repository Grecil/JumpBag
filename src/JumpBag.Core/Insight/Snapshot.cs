using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JumpBag.Core.Insight;

public sealed record MachineSnapshot
{
    public DateTimeOffset CollectedAt { get; init; }
    public string ToolVersion { get; init; } = "";
    public bool RunningElevated { get; init; }
    public bool Redacted { get; init; }
    public SystemOverview? System { get; init; }
    public AppsReport? Apps { get; init; }
    public StartupReport? Startup { get; init; }
    public ServicesReport? Services { get; init; }
    public MemoryReport? Memory { get; init; }
    public DiskUsageReport? Disk { get; init; }
    public BootReport? Boot { get; init; }
    public SecurityReport? Security { get; init; }
    public HealthReport? Health { get; init; }
    public RecoveryReport? Recovery { get; init; }
}

public static class Snapshot
{
    public static IReadOnlyList<string> Sections { get; } =
        ["system", "apps", "startup", "services", "memory", "disk", "boot", "security", "health", "recovery"];

    public static MachineSnapshot Collect(IReadOnlyCollection<string>? sections = null, int diskBudgetSeconds = 25)
    {
        var wanted = sections is { Count: > 0 } ? new HashSet<string>(sections, StringComparer.OrdinalIgnoreCase) : Sections.ToHashSet();
        foreach (var unknown in wanted.Except(Sections, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Unknown section '{unknown}'. Sections: {string.Join(", ", Sections)}.");

        return new MachineSnapshot
        {
            CollectedAt = DateTimeOffset.Now,
            ToolVersion = typeof(Snapshot).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
            RunningElevated = Elevation.IsElevated(),
            System = wanted.Contains("system") ? SystemCollector.Collect() : null,
            Apps = wanted.Contains("apps") ? AppsCollector.Collect() : null,
            Startup = wanted.Contains("startup") ? StartupCollector.Collect() : null,
            Services = wanted.Contains("services") ? ServicesCollector.Collect() : null,
            Memory = wanted.Contains("memory") ? MemoryCollector.Collect() : null,
            Disk = wanted.Contains("disk") ? DiskUsageCollector.Collect(diskBudgetSeconds) : null,
            Boot = wanted.Contains("boot") ? BootCollector.Collect() : null,
            Security = wanted.Contains("security") ? SecurityCollector.Collect() : null,
            Health = wanted.Contains("health") ? HealthCollector.Collect() : null,
            Recovery = wanted.Contains("recovery") ? RecoveryCollector.Collect() : null,
        };
    }
}

public static class InsightJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // output is read by people and models, never embedded in HTML
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// Serializes to JSON as collected. <paramref name="redact"/> masks personal details, only for output a person
    /// will post in public (jumpbag snapshot --redact); what tools return to the agent is never masked.
    /// </summary>
    public static string Serialize<T>(T value, bool redact = false)
    {
        var node = JsonSerializer.SerializeToNode(value, Options);
        if (redact)
            Redactor.ForCurrentUser().Apply(node);
        return node?.ToJsonString(Options) ?? "null";
    }
}
