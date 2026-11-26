using System.Text.Json;
using System.Text.Json.Nodes;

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

        servers.Remove(ServerName);
        if (server is not null)
            servers[ServerName] = server;
        return root.ToJsonString(WriteOptions) + Environment.NewLine;
    }

    private static string EditToml(string? existing, string? command)
    {
        const string Header = "[mcp_servers." + ServerName + "]";
        var lines = (existing ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();

        // Remove our table and its keys (up to the next table header), and any sub-tables of it.
        var kept = new List<string>();
        var skipping = false;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
                skipping = trimmed == Header || trimmed.StartsWith("[mcp_servers." + ServerName + ".", StringComparison.Ordinal);
            if (!skipping)
                kept.Add(line);
        }

        while (kept.Count > 0 && kept[^1].Trim().Length == 0)
            kept.RemoveAt(kept.Count - 1);

        if (command is not null)
        {
            if (command.Contains('\'', StringComparison.Ordinal))
                throw new InvalidDataException("The server's path contains a quote, which Codex's settings can't hold as written.");
            if (kept.Count > 0)
                kept.Add("");
            kept.Add(Header);
            kept.Add($"command = '{command}'"); // a TOML literal string: backslashes stay as they are
            kept.Add("args = []");
        }

        return kept.Count == 0 ? "" : string.Join(Environment.NewLine, kept) + Environment.NewLine;
    }

    /// <summary>The command registered for jumpbag in a settings file, or null.</summary>
    public static string? RegisteredCommand(McpConfigFormat format, string? existing)
    {
        if (string.IsNullOrWhiteSpace(existing))
            return null;
        try
        {
            if (format == McpConfigFormat.CodexToml)
            {
                var lines = existing.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                var inTable = false;
                foreach (var line in lines.Select(l => l.Trim()))
                {
                    if (line.StartsWith('['))
                        inTable = line == "[mcp_servers." + ServerName + "]";
                    else if (inTable && line.StartsWith("command", StringComparison.Ordinal) && line.IndexOf('=') is var eq and > 0)
                        return line[(eq + 1)..].Trim().Trim('\'', '"');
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
}
