using System.Text.Json.Nodes;
using JumpBag.Core.Setup;

namespace JumpBag.Core.Tests;

/// <summary>Safe updates to existing MCP client configs: no duplicate Codex tables, user options kept, Claude ownership checked.</summary>
public sealed class McpClientsUpdateTests
{
    private const string OldServer = @"C:\Users\x\AppData\Local\JumpBag\versions\0.1.0\jumpbag-mcp.exe";
    private const string NewServer = @"C:\Users\x\AppData\Local\JumpBag\current\jumpbag-mcp.exe";
    private const string UserRoot = @"C:\Users\x\AppData\Local\JumpBag";

    [Theory]
    [InlineData("[mcp_servers.jumpbag] # mine")]
    [InlineData("[mcp_servers.\"jumpbag\"]")]
    [InlineData("[mcp_servers.'jumpbag']")]
    [InlineData("[ mcp_servers . jumpbag ]")]
    public void UpdatesMatchingCodexHeaderWithoutDuplicatingIt(string header)
    {
        var existing = $"""
            model = "o4"

            {header}
            command = '{OldServer}'
            startup_timeout_sec = 30
            """;

        var updated = McpClients.Edit(McpConfigFormat.CodexToml, existing, NewServer);

        Assert.Single(updated.Split('\n'), l => l.TrimStart().StartsWith('['));
        Assert.Contains($"command = '{NewServer}'", updated, StringComparison.Ordinal);
        Assert.Contains("startup_timeout_sec = 30", updated, StringComparison.Ordinal);
        Assert.Contains("args = []", updated, StringComparison.Ordinal);
        Assert.DoesNotContain(OldServer, updated, StringComparison.Ordinal);
        Assert.Equal(NewServer, McpClients.RegisteredCommand(McpConfigFormat.CodexToml, updated));
    }

    [Fact]
    public void KeepsUserOptionsAndSubTablesInCodex()
    {
        var existing = $"""
            [mcp_servers.jumpbag]
            command = '{OldServer}'
            startup_timeout_sec = 45
            tool_timeout_sec = 120
            enabled = true
            args = ["--keep"]

            [mcp_servers.jumpbag.env]
            JUMPBAG_CHECKPOINTS = 'D:\cp'

            [mcp_servers.other]
            command = 'other.exe'
            """;

        var updated = McpClients.Edit(McpConfigFormat.CodexToml, existing, NewServer);

        Assert.Contains($"command = '{NewServer}'", updated, StringComparison.Ordinal);
        Assert.Contains("startup_timeout_sec = 45", updated, StringComparison.Ordinal);
        Assert.Contains("tool_timeout_sec = 120", updated, StringComparison.Ordinal);
        Assert.Contains("enabled = true", updated, StringComparison.Ordinal);
        Assert.Contains("args = [\"--keep\"]", updated, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.jumpbag.env]", updated, StringComparison.Ordinal);
        Assert.Contains("JUMPBAG_CHECKPOINTS = 'D:\\cp'", updated, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.other]", updated, StringComparison.Ordinal);
        Assert.Single(updated.Split('\n'), l => l.TrimStart().StartsWith("[mcp_servers.jumpbag]", StringComparison.Ordinal));
    }

    [Fact]
    public void LeavesDuplicateOrAmbiguousCodexConfigsAloneAndShowsWhatToAdd()
    {
        var cases = new[]
        {
            $"[mcp_servers.jumpbag]\ncommand = '{OldServer}'\n\n[mcp_servers.jumpbag]\ncommand = '{OldServer}'\n",
            $"mcp_servers.jumpbag = {{ command = '{OldServer}', args = [] }}\n",
            $"mcp_servers.jumpbag.command = '{OldServer}'\n",
            $"[mcp_servers]\njumpbag = {{ command = '{OldServer}' }}\n",
            $"[mcp_servers]\njumpbag.command = '{OldServer}'\n",
            $"mcp_servers = {{ jumpbag = {{ command = '{OldServer}' }} }}\n",
            $"[[mcp_servers.jumpbag]]\ncommand = '{OldServer}'\n",
            $"[mcp_servers.jumpbag]\ncommand = \"\"\"\n{OldServer}\n\"\"\"\n",
        };

        foreach (var existing in cases)
        {
            var ex = Assert.Throws<InvalidDataException>(() => McpClients.Edit(McpConfigFormat.CodexToml, existing, NewServer));
            Assert.Contains("[mcp_servers.jumpbag]", ex.Message, StringComparison.Ordinal);
            Assert.Contains($"command = '{NewServer}'", ex.Message, StringComparison.Ordinal);
            Assert.Contains("args = []", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RemovingCommentedOrQuotedCodexEntryRemovesSubTablesButKeepsSimilarNames()
    {
        var existing = $"""
            [mcp_servers."jumpbag"] # note
            command = '{OldServer}'

            [mcp_servers."jumpbag".env]
            A = '1'

            [mcp_servers.jumpbag_other]
            command = 'other.exe'
            """;

        var removed = McpClients.Edit(McpConfigFormat.CodexToml, existing, null);

        Assert.DoesNotContain(OldServer, removed, StringComparison.Ordinal);
        Assert.DoesNotContain(".env", removed, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.jumpbag_other]", removed, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsCodexCommandWithTrailingCommentOrBasicEscapes()
    {
        Assert.Equal(OldServer, McpClients.RegisteredCommand(McpConfigFormat.CodexToml,
            $"[mcp_servers.jumpbag] # note\ncommand = '{OldServer}' # exe\n"));
        Assert.Equal(OldServer, McpClients.RegisteredCommand(McpConfigFormat.CodexToml,
            "[mcp_servers.\"jumpbag\"]\ncommand = \"C:\\\\Users\\\\x\\\\AppData\\\\Local\\\\JumpBag\\\\versions\\\\0.1.0\\\\jumpbag-mcp.exe\"\n"));
    }

    [Fact]
    public void CodexTakesAPathWithAnApostrophe()
    {
        const string Server = @"C:\Users\Zoë O'Neil\AppData\Local\JumpBag\current\jumpbag-mcp.exe";

        var added = McpClients.Edit(McpConfigFormat.CodexToml, "", Server);
        var again = McpClients.Edit(McpConfigFormat.CodexToml, added, Server);

        Assert.Contains(@"command = ""C:\\Users\\Zoë O'Neil\\AppData\\Local\\JumpBag\\current\\jumpbag-mcp.exe""", added, StringComparison.Ordinal);
        Assert.Equal(Server, McpClients.RegisteredCommand(McpConfigFormat.CodexToml, added));
        Assert.Equal(added, again);
        Assert.Equal("", McpClients.Edit(McpConfigFormat.CodexToml, added, null));
    }

    [Fact]
    public void KeepsUserOptionsInMcpServersJson()
    {
        var existing = $$"""
            {
              "mcpServers": {
                "jumpbag": {
                  "command": "{{OldServer.Replace("\\", "\\\\")}}",
                  "env": { "FOO": "bar" },
                  "timeout": 60
                }
              }
            }
            """;

        var json = JsonNode.Parse(McpClients.Edit(McpConfigFormat.McpServersJson, existing, NewServer))!;
        var entry = json["mcpServers"]!["jumpbag"]!.AsObject();

        Assert.Equal(NewServer, entry["command"]!.GetValue<string>());
        Assert.Empty(entry["args"]!.AsArray());
        Assert.Equal("bar", entry["env"]!["FOO"]!.GetValue<string>());
        Assert.Equal(60, entry["timeout"]!.GetValue<int>());
    }

    [Fact]
    public void KeepsUserOptionsInVsCodeJson()
    {
        var existing = $$"""
            {
              "servers": {
                "jumpbag": {
                  "type": "sse",
                  "command": "{{OldServer.Replace("\\", "\\\\")}}",
                  "args": ["--custom"],
                  "envFile": "${workspaceFolder}/.env"
                }
              }
            }
            """;

        var json = JsonNode.Parse(McpClients.Edit(McpConfigFormat.VsCodeJson, existing, NewServer))!;
        var entry = json["servers"]!["jumpbag"]!.AsObject();

        Assert.Equal("stdio", entry["type"]!.GetValue<string>());
        Assert.Equal(NewServer, entry["command"]!.GetValue<string>());
        Assert.Equal("--custom", entry["args"]![0]!.GetValue<string>());
        Assert.Equal("${workspaceFolder}/.env", entry["envFile"]!.GetValue<string>());
    }

    [Fact]
    public void ChecksWhetherAClaudeCodeEntryBelongsToThisInstall()
    {
        Assert.True(McpClients.IsOurClaudeEntry($"jumpbag:\n  Command: {NewServer}\n", UserRoot));
        Assert.True(McpClients.IsOurClaudeEntry($"jumpbag:\n  Command: {NewServer.Replace('\\', '/')}\n", UserRoot));
        Assert.False(McpClients.IsOurClaudeEntry("jumpbag:\n  Command: C:\\Other\\jumpbag-mcp.exe\n", UserRoot));
        Assert.False(McpClients.IsOurClaudeEntry($"jumpbag:\n  Command: {UserRoot}-other\\current\\jumpbag-mcp.exe\n", UserRoot));
        Assert.False(McpClients.IsOurClaudeEntry($"jumpbag:\n  Command: {UserRoot}\\other-server.exe\n", UserRoot));
    }
}
