using System.Globalization;
using System.Text.Json.Nodes;
using JumpBag.Core.Packs;
using JumpBag.Core.Safety;
using Microsoft.Win32;

namespace JumpBag.Engine;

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
    public static void Restore(JsonNode? args, JsonNode state, string? actionId = null)
    {
        var path = args?["path"]?.ToString() ?? throw new EngineException("Saved state has no path.");
        var rawName = args["name"]?.ToString() ?? "";

        // Saved state comes from the journal; it gets the same protected-key check as a write.
        if (ProtectedRegistry.Check(path, rawName, actionId) is { } refused)
            throw new EngineException(refused);
        var name = ValueName(rawName);
        var (hive, subkey) = StepRunner.ParseRegistryPath(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

        var keyExisted = state["keyExists"]?.GetValue<bool>() == true;
        var valueExisted = state["valueExists"]?.GetValue<bool>() == true;

        if (!valueExisted)
        {
            using (var key = root.OpenSubKey(subkey, writable: true))
                key?.DeleteValue(name, throwOnMissingValue: false);

            if (!keyExisted)
                RemoveCreatedKeys(root, subkey, state["existingParent"]?.ToString());

            return;
        }

        var kind = Enum.Parse<RegistryValueKind>(state["kind"]!.ToString());
        object data = kind switch
        {
            // Numbers are read from their text, so a state that passed through a script (where a number may
            // have become text, or a long) restores the same.
            RegistryValueKind.Binary => state["value"]!.AsArray().Select(b => byte.Parse(Text(b), CultureInfo.InvariantCulture)).ToArray(),
            RegistryValueKind.MultiString => state["value"]!.AsArray().Select(s => s!.ToString()).ToArray(),
            RegistryValueKind.DWord => unchecked((int)long.Parse(Text(state["value"]), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => long.Parse(Text(state["value"]), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
            _ => state["value"]!.ToString(),
        };

        using var target = root.CreateSubKey(subkey, writable: true);
        target.SetValue(name, data, kind);
    }

    /// <summary>
    /// Removes the key a write created and any parents it created along the way, up to the deepest key that
    /// existed before (older saved states don't name it: then only the key itself). Keys that hold anything
    /// else are left alone.
    /// </summary>
    internal static void RemoveCreatedKeys(RegistryKey root, string subkey, string? existingParent)
    {
        var stop = existingParent ?? subkey[..Math.Max(subkey.LastIndexOf('\\'), 0)];
        var current = subkey;
        while (current.Length > stop.Length && current.StartsWith(stop, StringComparison.OrdinalIgnoreCase))
        {
            using (var check = root.OpenSubKey(current))
            {
                if (check is not null && (check.ValueCount > 0 || check.SubKeyCount > 0))
                    return;
            }

            root.DeleteSubKey(current, throwOnMissingSubKey: false);
            var cut = current.LastIndexOf('\\');
            if (cut <= 0)
                return;
            current = current[..cut];
        }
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

    private static string Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String
        ? value.GetValue<string>()
        : node?.ToJsonString() ?? throw new EngineException("Saved state has no value.");

    private static string ValueName(string name) => name.Equals("(default)", StringComparison.OrdinalIgnoreCase) ? "" : name;
}
