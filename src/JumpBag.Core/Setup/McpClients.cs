using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace JumpBag.Core.Setup;

/// <summary>An MCP client jumpbag setup can register the server with, and where its settings live.</summary>
public sealed record McpClient(string Id, string Name, McpConfigFormat Format, IReadOnlyList<string> ConfigFiles, bool UsesSkill);

public enum McpConfigFormat
{
    /// <summary>{"mcpServers": {"jumpbag": {"command": ...}}}: Claude Desktop and Cursor.</summary>
    McpServersJson,

    /// <summary>{"servers": {"jumpbag": {"type": "stdio", "command": ...}}}: VS Code's mcp.json.</summary>
    VsCodeJson,

    /// <summary>[mcp_servers.jumpbag] in Codex's config.toml.</summary>
    CodexToml,

    /// <summary>Claude Code: registered with "claude mcp add", which keeps its own file.</summary>
    ClaudeCodeCli,
}

/// <summary>The clients setup knows, and the edits it makes to their settings files.</summary>
public static class McpClients
{
    public const string ServerName = "jumpbag";

    public static IReadOnlyList<McpClient> All()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // The Store (packaged) Claude Desktop reads a private copy of its folder when one exists.
        var claudeDesktop = new List<string> { Path.Combine(appData, "Claude", "claude_desktop_config.json") };
        foreach (var package in SafeDirectories(Path.Combine(local, "Packages"), "Claude_*"))
        {
            var folder = Path.Combine(package, "LocalCache", "Roaming", "Claude");
            if (Directory.Exists(folder))
                claudeDesktop.Add(Path.Combine(folder, "claude_desktop_config.json"));
        }

        return
        [
            new("claude-code", "Claude Code", McpConfigFormat.ClaudeCodeCli, [], UsesSkill: true),
            new("claude-desktop", "Claude Desktop", McpConfigFormat.McpServersJson, claudeDesktop, UsesSkill: false),
            new("cursor", "Cursor", McpConfigFormat.McpServersJson, [Path.Combine(home, ".cursor", "mcp.json")], UsesSkill: false),
            new("vscode", "VS Code", McpConfigFormat.VsCodeJson, [Path.Combine(appData, "Code", "User", "mcp.json")], UsesSkill: false),
            new("codex", "Codex", McpConfigFormat.CodexToml, [Path.Combine(home, ".codex", "config.toml")], UsesSkill: false),
        ];
    }

    private static IEnumerable<string> SafeDirectories(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetDirectories(folder, pattern) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Whether Edit would drop comments from this file. Codex's TOML keeps its own.</summary>
    public static bool DropsComments(McpConfigFormat format, string? existing)
    {
        if (format == McpConfigFormat.CodexToml || string.IsNullOrWhiteSpace(existing))
            return false;
        try
        {
            using var withoutComments = JsonDocument.Parse(existing, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = true });
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    /// <summary>
    /// The settings file's text with the jumpbag server added or replaced (command null: removed), everything
    /// else kept. Comments in JSON files are dropped, since the format has none; callers keep a backup.
    /// </summary>
    public static string Edit(McpConfigFormat format, string? existing, string? command) => format switch
    {
        McpConfigFormat.McpServersJson => EditJson(existing, "mcpServers", command is null ? null : new JsonObject { ["command"] = command, ["args"] = new JsonArray() }),
        McpConfigFormat.VsCodeJson => EditJson(existing, "servers", command is null ? null : new JsonObject { ["type"] = "stdio", ["command"] = command, ["args"] = new JsonArray() }),
        McpConfigFormat.CodexToml => EditToml(existing, command),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Claude Code is registered with its own command."),
    };

    private static string EditJson(string? existing, string section, JsonObject? server)
    {
        JsonObject root;
        if (string.IsNullOrWhiteSpace(existing))
            root = [];
        else
            root = JsonNode.Parse(existing, documentOptions: ReadOptions) as JsonObject
                ?? throw new InvalidDataException("The settings file isn't a JSON object, so it was left alone.");

        if (root[section] is not JsonObject servers)
        {
            if (root[section] is not null)
                throw new InvalidDataException($"\"{section}\" in the settings file isn't an object, so it was left alone.");
            servers = [];
            root[section] = servers;
        }

        if (server is null)
        {
            servers.Remove(ServerName);
        }
        else if (servers[ServerName] is JsonObject current)
        {
            // The person's own options (env, timeouts, arguments) stay; only what JumpBag owns is replaced.
            foreach (var (key, value) in server)
            {
                if (key != "args" || !current.ContainsKey(key))
                    current[key] = value!.DeepClone();
            }
        }
        else
        {
            servers[ServerName] = server;
        }

        return root.ToJsonString(WriteOptions) + Environment.NewLine;
    }

    // Codex's TOML is edited line by line, so the person's own text stays as it is. These match our table however it
    // is written ([mcp_servers."jumpbag"] # note) and its sub-tables; a row of an array isn't a table.
    private static readonly Regex TomlTable = new(@"^\s*\[{1,2}[^\[\],=]+\]{1,2}\s*(#.*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex OurTomlTable = new(@"^\s*\[\s*([""']?)mcp_servers\1\s*\.\s*([""']?)jumpbag\2\s*(?<sub>\..+)?\]\s*(#.*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex TomlCommand = new(@"^\s*command\s*=\s*('(?<literal>[^']*)'|""(?<basic>[^""]*)"")\s*(#.*)?$", RegexOptions.CultureInvariant);

    // The same server written another way: as an inline table, with dotted keys, or as an array of tables.
    private static readonly Regex OtherTomlForm = new(@"^\s*(\[\[\s*)?([""']?)mcp_servers\2\s*(=|\.\s*([""']?)jumpbag\4\s*[.=\]])", RegexOptions.CultureInvariant);
    private static readonly Regex OtherTomlFormInServers = new(@"^\s*([""']?)jumpbag\1\s*[.=]", RegexOptions.CultureInvariant);
    private static readonly Regex TomlServers = new(@"^\s*\[\s*([""']?)mcp_servers\1\s*\]", RegexOptions.CultureInvariant);

    private static string[] Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static string EditToml(string? existing, string? command)
    {
        if (command is not null && command.Contains('\'', StringComparison.Ordinal))
            throw new InvalidDataException("The server's path contains a quote, which Codex's settings can't hold as written.");

        var lines = Lines(existing ?? "").ToList();
        var ours = new List<int>(); // every line of our table and its sub-tables
        var tables = new List<int>(); // where our table itself starts: more than one, and Codex can't load the file
        bool inOurs = false, inServers = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (OtherTomlForm.IsMatch(lines[i]) || (inServers && OtherTomlFormInServers.IsMatch(lines[i])))
                throw CantEditToml(command);
            if (TomlTable.IsMatch(lines[i]))
            {
                var table = OurTomlTable.Match(lines[i]);
                inOurs = table.Success;
                inServers = TomlServers.IsMatch(lines[i]);
                if (table.Success && !table.Groups["sub"].Success)
                    tables.Add(i);
            }

            if (inOurs)
                ours.Add(i);
        }

        if (command is null)
        {
            lines = lines.Where((_, i) => !ours.Contains(i)).ToList();
        }
        else if (tables.Count == 0)
        {
            while (lines.Count > 0 && lines[^1].Trim().Length == 0)
                lines.RemoveAt(lines.Count - 1);
            if (lines.Count > 0)
                lines.Add("");
            lines.AddRange(TomlEntry(command));
        }
        else
        {
            // The person's own options (env, timeouts, arguments) stay; only the program is replaced.
            var keys = lines.Skip(tables[0] + 1).TakeWhile(l => !TomlTable.IsMatch(l)).ToList();
            var old = keys.FindIndex(l => l.TrimStart().StartsWith("command", StringComparison.Ordinal));
            if (tables.Count > 1 || (old >= 0 && !TomlCommand.IsMatch(keys[old])))
                throw CantEditToml(command);
            if (old >= 0)
                lines.RemoveAt(tables[0] + 1 + old);
            lines.Insert(tables[0] + 1, TomlEntry(command)[1]);
            if (!keys.Any(l => l.TrimStart().StartsWith("args", StringComparison.Ordinal)))
                lines.Insert(tables[0] + 2, TomlEntry(command)[2]);
        }

        while (lines.Count > 0 && lines[^1].Trim().Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return lines.Count == 0 ? "" : string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    // A TOML literal string: backslashes stay as they are.
    private static string[] TomlEntry(string command) => [$"[mcp_servers.{ServerName}]", $"command = '{command}'", "args = []"];

    private static InvalidDataException CantEditToml(string? command) => new(
        "This file already names jumpbag in a way that setup can't change safely, so it was left as it is. " +
        (command is null
            ? "Remove the jumpbag server from it by hand."
            : $"Change it by hand to this:{Environment.NewLine}{string.Join(Environment.NewLine, TomlEntry(command))}"));

    /// <summary>The command registered for jumpbag in a settings file, or null.</summary>
    public static string? RegisteredCommand(McpConfigFormat format, string? existing)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return null;
        try
        {
            if (format == McpConfigFormat.CodexToml)
            {
                var inOurs = false;
                foreach (var line in Lines(existing))
                {
                    if (TomlTable.IsMatch(line))
                        inOurs = OurTomlTable.Match(line) is { Success: true } ours && !ours.Groups["sub"].Success;
                    else if (inOurs && TomlCommand.Match(line) is { Success: true } command)
                        return command.Groups["literal"].Success ? command.Groups["literal"].Value : command.Groups["basic"].Value.Replace(@"\\", @"\", StringComparison.Ordinal);
                }

                return null;
            }

            var section = format == McpConfigFormat.VsCodeJson ? "servers" : "mcpServers";
            return JsonNode.Parse(existing, documentOptions: ReadOptions)?[section]?[ServerName]?["command"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Whether what "claude mcp get jumpbag" prints names this install's server.</summary>
    public static bool IsOurClaudeEntry(string output, string userRoot)
    {
        var folder = userRoot.Replace('/', '\\').TrimEnd('\\') + '\\';
        return output.Replace('/', '\\').Split('\n').Any(line =>
            line.Contains(folder, StringComparison.OrdinalIgnoreCase)
            && line.Contains("jumpbag-mcp.exe", StringComparison.OrdinalIgnoreCase));
    }
}
