using System.Text.RegularExpressions;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>docs/insight.md lists every MCP tool, and docs/pack-authoring.md every engine cmdlet, so the docs can't fall behind again.</summary>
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

    [Fact]
    public void PackAuthoringNamesEveryEngineCmdlet()
    {
        // PowerShell's own cmdlets are in the state too: only the ones this assembly brings need a word.
        var cmdlets = ScriptSession.CreateState().Commands
            .OfType<System.Management.Automation.Runspaces.SessionStateCmdletEntry>()
            .Where(c => c.ImplementingType.Assembly == typeof(ScriptSession).Assembly)
            .Select(c => c.Name)
            .ToList();
        var doc = File.ReadAllText(Path.Combine(Repo.Root, "docs", "pack-authoring.md"));
        var missing = cmdlets.Where(name => !doc.Contains(name, StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(cmdlets);
        Assert.Equal([], missing);
    }

    [GeneratedRegex(@"McpServerTool\(Name = ""([a-z_]+)""")]
    private static partial Regex ToolName();
}
