using System.Globalization;
using System.Text.Json.Nodes;
using Agent.Core.Packs;
using Agent.Core.Safety;
using Microsoft.Win32;

namespace Agent.Engine;

/// <summary>
/// Writes and restores the values of declarative registry tweaks (set_registry). Every write is checked
/// against the protected list again, even though the validator already did, so a tweak can't reach a
/// protected key by any route.
/// </summary>
internal static class RegistryWriter
{
    public static void Write(RegistryWrite write, string actionId)
    {
        if (ProtectedRegistry.Check(write.Path, write.Name, actionId) is { } refused)
            throw new EngineException(refused);

        var (hive, subkey) = StepRunner.ParseRegistryPath(write.Path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.CreateSubKey(subkey, writable: true);
        var (kind, data) = Convert(write.Type, write.Value);
        key.SetValue(ValueName(write.Name), data, kind);
    }

    /// <summary>Puts one value back the way registry_value captured it, removing a key the tweak created.</summary>
    public static void Restore(JsonNode? args, JsonNode state)
    {
        var path = args?["path"]?.ToString() ?? throw new EngineException("Saved state has no path.");
        var name = ValueName(args["name"]?.ToString() ?? "");
        var (hive, subkey) = StepRunner.ParseRegistryPath(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

        var keyExisted = state["keyExists"]?.GetValue<bool>() == true;
        var valueExisted = state["valueExists"]?.GetValue<bool>() == true;

        if (!valueExisted)
        {
            using (var key = root.OpenSubKey(subkey, writable: true))
                key?.DeleteValue(name, throwOnMissingValue: false);

            if (!keyExisted)
            {
                using var check = root.OpenSubKey(subkey);
                if (check is { ValueCount: 0, SubKeyCount: 0 })
                    root.DeleteSubKey(subkey, throwOnMissingSubKey: false);
            }

            return;
        }

        var kind = Enum.Parse<RegistryValueKind>(state["kind"]!.ToString());
        object data = kind switch
        {
            RegistryValueKind.Binary => state["value"]!.AsArray().Select(b => (byte)b!.GetValue<int>()).ToArray(),
            RegistryValueKind.MultiString => state["value"]!.AsArray().Select(s => s!.ToString()).ToArray(),
            RegistryValueKind.DWord => state["value"]!.GetValue<int>(),
            RegistryValueKind.QWord => state["value"]!.GetValue<long>(),
            _ => state["value"]!.ToString(),
        };

        using var target = root.CreateSubKey(subkey, writable: true);
        target.SetValue(name, data, kind);
    }

    private static (RegistryValueKind Kind, object Data) Convert(string type, string value) => type switch
    {
        "String" => (RegistryValueKind.String, value),
        "ExpandString" => (RegistryValueKind.ExpandString, value),
        "DWord" => (RegistryValueKind.DWord, int.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
        "QWord" => (RegistryValueKind.QWord, long.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
        "MultiString" => (RegistryValueKind.MultiString, value.Split(',')),
        "Binary" => (RegistryValueKind.Binary, value.Split(',').Select(b => byte.Parse(b, CultureInfo.InvariantCulture)).ToArray()),
        _ => throw new EngineException($"Unsupported registry type '{type}'."),
    };

    private static string ValueName(string name) => name.Equals("(default)", StringComparison.OrdinalIgnoreCase) ? "" : name;
}
