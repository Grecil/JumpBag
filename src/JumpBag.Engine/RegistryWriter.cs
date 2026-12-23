using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using JumpBag.Core.Packs;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace JumpBag.Engine;

/// <summary>
/// Writes and restores the values of declarative registry tweaks (set_registry). Hazards among them were named in
/// the plan and approved before the write.
/// </summary>
internal static class RegistryWriter
{
    public static void Write(RegistryWrite write)
    {
        var (kind, data) = Convert(write.Type, write.Value); // a value that can't be written throws before the key is made
        var (hive, subkey) = StepRunner.ParseRegistryPath(write.Path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.CreateSubKey(subkey, writable: true);
        key.SetValue(ValueName(write.Name), data, kind);
    }

    /// <summary>Puts one value back the way registry_value captured it, removing a key the tweak created.</summary>
    public static void Restore(JsonNode? args, JsonNode state)
    {
        var path = args?["path"]?.ToString() ?? throw new EngineException("Saved state has no path.");
        var rawName = args["name"]?.ToString() ?? "";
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
        // A value of another Win32 type is written with its own type, or not at all: nothing changes before this throw.
        if (LacksType(state))
            throw new EngineException($"{path}\\{rawName} was saved without its registry type, so it can't be put back.");

        using var target = root.CreateSubKey(subkey, writable: true);
        if (kind is RegistryValueKind.None or RegistryValueKind.Unknown || (kind is RegistryValueKind.DWord or RegistryValueKind.QWord && state["value"] is JsonArray))
        {
            // .NET uses -1 for RegistryValueKind.None, whereas Win32 REG_NONE is 0.
            var rawType = kind switch
            {
                RegistryValueKind.None => 0u,
                RegistryValueKind.Unknown => uint.Parse(Text(state["rawType"]), CultureInfo.InvariantCulture),
                _ => (uint)kind,
            };
            SetRawValue(target, name, rawType, ReadBytes(state["value"]));
            return;
        }

        object data = kind switch
        {
            // Numbers are read from their text, so a state that passed through a script (where a number may
            // have become text, or a long) restores the same.
            RegistryValueKind.Binary => ReadBytes(state["value"]),
            RegistryValueKind.MultiString => state["value"]!.AsArray().Select(s => s!.ToString()).ToArray(),
            RegistryValueKind.DWord => unchecked((int)long.Parse(Text(state["value"]), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
            RegistryValueKind.QWord => long.Parse(Text(state["value"]), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
            _ => state["value"]!.ToString(),
        };

        target.SetValue(name, data, kind);
    }

    /// <summary>A saved value of a type .NET has no name for, from a version that didn't save which type it was.</summary>
    internal static bool LacksType(JsonNode state) =>
        state["valueExists"]?.GetValue<bool>() == true && state["kind"]?.ToString() == nameof(RegistryValueKind.Unknown) && state["rawType"] is null;

    private static byte[] ReadBytes(JsonNode? node) =>
        (node?.AsArray() ?? throw new EngineException("Saved state has no bytes."))
            .Select(b => byte.Parse(Text(b), CultureInfo.InvariantCulture))
            .ToArray();

    /// <summary>Reads a registry value's raw Win32 type and bytes, preserving non-standard sizes and exotic types.</summary>
    internal static (uint Type, byte[] Data)? QueryRaw(RegistryKey key, string name)
    {
        const int errorFileNotFound = 2;
        const int errorMoreData = 234;
        var size = 0;
        var code = RegQueryValueEx(key.Handle, name, IntPtr.Zero, out var type, null, ref size);
        if (code == errorFileNotFound)
            return null;
        if (code != 0 && code != errorMoreData)
            throw Win32Error(code, name);
        if (size == 0)
            return (type, []);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var buffer = new byte[size];
            code = RegQueryValueEx(key.Handle, name, IntPtr.Zero, out type, buffer, ref size);
            if (code == 0)
                return (type, size == buffer.Length ? buffer : buffer[..size]);
            if (code == errorFileNotFound)
                return null;
            if (code != errorMoreData)
                throw Win32Error(code, name);
        }

        throw Win32Error(errorMoreData, name);
    }

    /// <summary>Writes raw bytes with an exact Win32 registry type (for REG_NONE, odd-sized numbers and exotic types).</summary>
    internal static void SetRawValue(RegistryKey key, string name, uint type, byte[] data)
    {
        var code = RegSetValueEx(key.Handle, name, 0, type, data.Length == 0 ? null : data, data.Length);
        if (code != 0)
            throw Win32Error(code, name);
    }

    private static Exception Win32Error(int code, string name)
    {
        const int errorAccessDenied = 5;
        var detail = new Win32Exception(code);
        return code == errorAccessDenied
            ? new UnauthorizedAccessException($"Access denied for registry value '{name}': {detail.Message}")
            : new IOException(detail.Message, detail);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string? valueName, IntPtr reserved, out uint type, byte[]? data, ref int dataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegSetValueExW")]
    private static extern int RegSetValueEx(SafeRegistryHandle key, string? valueName, int reserved, uint type, byte[]? data, int dataSize);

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

    private static (RegistryValueKind Kind, object Data) Convert(string type, string value)
    {
        if (!PackValidator.RegistryValueMatchesType(type, value))
        {
            throw new EngineException(type == "Binary"
                ? $"Binary values are bytes (0 to 255) separated by commas, such as 3,0,0,0 (got '{value}')."
                : $"{type} values must be decimal numbers that fit in {(type == "DWord" ? 32 : 64)} bits with a sign (got '{value}').");
        }

        if (PackValidator.HasLeadingZero(type, value))
            throw new EngineException($"Write {type} numbers without leading zeros, such as 7 and not 007 (got '{value}').");

        return type switch
        {
            "String" => (RegistryValueKind.String, value),
            "ExpandString" => (RegistryValueKind.ExpandString, value),
            "DWord" => (RegistryValueKind.DWord, int.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
            "QWord" => (RegistryValueKind.QWord, long.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
            "MultiString" => (RegistryValueKind.MultiString, value.Split(',')),
            "Binary" => (RegistryValueKind.Binary, value.Split(',').Select(b => byte.Parse(b, CultureInfo.InvariantCulture)).ToArray()),
            _ => throw new EngineException($"Unsupported registry type '{type}'."),
        };
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String
        ? value.GetValue<string>()
        : node?.ToJsonString() ?? throw new EngineException("Saved state has no value.");

    internal static string ValueName(string name) => name.Equals("(default)", StringComparison.OrdinalIgnoreCase) ? "" : name;
}
