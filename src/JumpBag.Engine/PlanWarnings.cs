using JumpBag.Core.Settings;

namespace JumpBag.Engine;

/// <summary>Built-in warnings a manifest can list: each returns its message when it applies here, or null.</summary>
public static class PlanWarnings
{
    public static IReadOnlySet<string> Implemented { get; } = new HashSet<string>(StringComparer.Ordinal) { "windows_update_managed", "component_repair_blocked" };

    /// <summary>Policy reads are replaceable for tests.</summary>
    public static Func<UpdateManagement> ReadUpdateManagement { get; set; } = UpdateManagement.Read;

    public static string? Evaluate(string name)
    {
        try
        {
            return name switch
            {
                "windows_update_managed" => ReadUpdateManagement().UpdateRepairWarning(),
                "component_repair_blocked" => ReadUpdateManagement().ComponentRepairWarning(),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null; // a warning that can't be read is left out; it never blocks
        }
    }
}
