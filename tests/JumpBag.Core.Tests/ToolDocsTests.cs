using System.Text.RegularExpressions;

namespace JumpBag.Core.Tests;

/// <summary>docs/insight.md lists every MCP tool the server has, so the docs can't fall behind again.</summary>
public sealed partial class ToolDocsTests
{
    [Fact]
    public void TheToolTableListsEveryTool()
    {
        var root = Repo.Root;
        var tools = Directory.EnumerateFiles(Path.Combine(root, "src", "JumpBag.Mcp"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => ToolName().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Distinct()
            .ToList();
        var doc = File.ReadAllText(Path.Combine(root, "docs", "insight.md"));

        Assert.NotEmpty(tools);
        Assert.All(tools, tool => Assert.Contains($"| `{tool}` |", doc, StringComparison.Ordinal));
        Assert.Contains($"All {tools.Count} tools", doc, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"McpServerTool\(Name = ""([a-z_]+)""")]
    private static partial Regex ToolName();
}
