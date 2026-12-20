using System.Text.Json.Nodes;
using JumpBag.Core.Setup;

namespace JumpBag.Core.Tests;

/// <summary>jumpbag setup's edits to MCP clients' settings: add or replace our server, keep everything else.</summary>
public sealed class McpClientsTests
{
    private const string Server = @"C:\Users\x\AppData\Local\JumpBag\mcp\0.2.0\jumpbag-mcp.exe";

    [Fact]
    public void CreatesAClaudeDesktopOrCursorFile()
    {
        var json = JsonNode.Parse(McpClients.Edit(McpConfigFormat.McpServersJson, null, Server))!;

        Assert.Equal(Server, json["mcpServers"]!["jumpbag"]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void KeepsOtherServersAndSettings()
    {
        const string Existing = """
            {
              // a comment, as VS Code allows
              "mcpServers": { "other": { "command": "other.exe" } },
              "globalShortcut": "Ctrl+Space",
            }
            """;

        var json = JsonNode.Parse(McpClients.Edit(McpConfigFormat.McpServersJson, Existing, Server))!;

        Assert.Equal("other.exe", json["mcpServers"]!["other"]!["command"]!.GetValue<string>());
        Assert.Equal("Ctrl+Space", json["globalShortcut"]!.GetValue<string>());
        Assert.Equal(Server, McpClients.RegisteredCommand(McpConfigFormat.McpServersJson, json.ToJsonString()));
    }

    [Fact]
    public void ReplacesAndRemovesOurServer()
    {
        var first = McpClients.Edit(McpConfigFormat.McpServersJson, """{ "mcpServers": { "other": { "command": "o.exe" } } }""", @"C:\old\jumpbag-mcp.exe");
        var second = McpClients.Edit(McpConfigFormat.McpServersJson, first, Server);
        var removed = McpClients.Edit(McpConfigFormat.McpServersJson, second, null);

        Assert.Equal(Server, McpClients.RegisteredCommand(McpConfigFormat.McpServersJson, second));
        Assert.Null(McpClients.RegisteredCommand(McpConfigFormat.McpServersJson, removed));
        Assert.NotNull(JsonNode.Parse(removed)!["mcpServers"]!["other"]);
    }

    [Fact]
    public void VsCodeUsesServersWithAType()
    {
        var json = JsonNode.Parse(McpClients.Edit(McpConfigFormat.VsCodeJson, """{ "inputs": [] }""", Server))!;

        Assert.Equal("stdio", json["servers"]!["jumpbag"]!["type"]!.GetValue<string>());
        Assert.NotNull(json["inputs"]);
    }

    [Fact]
    public void RefusesAFileThatIsntAnObject() =>
        Assert.Throws<InvalidDataException>(() => McpClients.Edit(McpConfigFormat.McpServersJson, "[1, 2]", Server));

    [Fact]
    public void CodexGetsATomlTableAndKeepsTheRest()
    {
        const string Existing = """
            model = "o4"

            [mcp_servers.jumpbag]
            command = 'C:\old\jumpbag-mcp.exe'
            args = []

            [mcp_servers.jumpbag.env]
            X = "1"

            [mcp_servers.other]
            command = "other.exe"
            """;

        var updated = McpClients.Edit(McpConfigFormat.CodexToml, Existing, Server);

        Assert.Contains("model = \"o4\"", updated, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.other]", updated, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\old", updated, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.jumpbag.env]", updated, StringComparison.Ordinal);
        Assert.Contains("X = \"1\"", updated, StringComparison.Ordinal);
        Assert.Single(updated.Split('\n'), l => l.Trim() == "[mcp_servers.jumpbag]");
        Assert.Contains($"command = '{Server}'", updated, StringComparison.Ordinal); // literal string: backslashes as they are
        Assert.Equal(Server, McpClients.RegisteredCommand(McpConfigFormat.CodexToml, updated));
    }

    [Fact]
    public void RemovingFromCodexLeavesOtherTables()
    {
        var added = McpClients.Edit(McpConfigFormat.CodexToml, "[mcp_servers.other]\ncommand = \"o.exe\"\n", Server);
        var removed = McpClients.Edit(McpConfigFormat.CodexToml, added, null);

        Assert.Null(McpClients.RegisteredCommand(McpConfigFormat.CodexToml, removed));
        Assert.Contains("[mcp_servers.other]", removed, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryClientHasAFormatAndClaudeCodeGetsTheSkill()
    {
        var clients = McpClients.All();

        Assert.Equal(["claude-code", "claude-desktop", "cursor", "vscode", "codex"], clients.Select(c => c.Id));
        Assert.All(clients.Where(c => c.Format != McpConfigFormat.ClaudeCodeCli), c => Assert.NotEmpty(c.ConfigFiles));
        Assert.True(clients.Single(c => c.Id == "claude-code").UsesSkill);
    }
}
