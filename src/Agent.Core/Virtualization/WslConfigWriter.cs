using System.Text;
using System.Text.Json.Nodes;

namespace Agent.Core.Virtualization;

/// <summary>
/// Changes one .wslconfig setting for the transaction engine: the whole file is saved first, and restoring
/// writes it back exactly (or deletes it if it didn't exist).
/// </summary>
public static class WslConfigWriter
{
    /// <summary>Tests point this at a scratch file; null means %UserProfile%\.wslconfig.</summary>
    public static string? PathOverride { get; set; }

    public static string FilePath => PathOverride ?? WslConfigFile.DefaultPath;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The setting a key names, if packs may write it.</summary>
    public static WslSetting Writable(string key) =>
        WslConfigFile.Known.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { Writable: true } setting
            ? setting
            : throw new InvalidOperationException($"'{key}' isn't a .wslconfig setting the agent changes. It can set: {string.Join(", ", WslConfigFile.Known.Where(s => s.Writable).Select(s => s.Key))}.");

    /// <summary>The whole file, for capture: {exists, text}.</summary>
    public static JsonObject State() =>
        WslConfigFile.Read(FilePath) is { } text
            ? new JsonObject { ["exists"] = true, ["text"] = text }
            : new JsonObject { ["exists"] = false };

    /// <summary>Sets a setting (or removes it when value is null) and writes the file.</summary>
    public static void Set(string key, string? value)
    {
        var setting = Writable(key);
        if (value is not null && WslConfigFile.Problem(setting, value) is { } problem)
            throw new InvalidOperationException(problem);

        var text = WslConfigFile.Read(FilePath) ?? "";
        File.WriteAllText(FilePath, WslConfigFile.Set(text, setting.Section, setting.Key, value?.Trim()), Utf8NoBom);
    }

    /// <summary>True when the file holds the value (or, for null, doesn't set the key).</summary>
    public static bool Holds(string key, string? value, out string actual)
    {
        var setting = Writable(key);
        var current = WslConfigFile.Read(FilePath) is { } text ? WslConfigFile.Get(text, setting.Section, setting.Key) : null;
        actual = current ?? "(not set)";
        return value is null ? current is null : current is not null && current.Trim('"').Equals(value.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Puts back the file a capture saved.</summary>
    public static void Restore(JsonNode? state)
    {
        if (state?["exists"]?.GetValue<bool>() == true)
            File.WriteAllText(FilePath, state["text"]?.GetValue<string>() ?? "", Utf8NoBom);
        else if (File.Exists(FilePath))
            File.Delete(FilePath);
    }
}
