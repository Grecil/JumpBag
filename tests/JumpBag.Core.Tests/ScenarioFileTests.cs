using System.Text.RegularExpressions;
using JumpBag.Engine;
using YamlDotNet.RepresentationModel;

namespace JumpBag.Core.Tests;

/// <summary>tests/scenarios/scenarios.yaml stays runnable: every scenario plants, cleans up, and expects a real action.</summary>
public sealed class ScenarioFileTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static List<YamlMappingNode> Scenarios()
    {
        var yaml = new YamlStream();
        using var reader = new StreamReader(Path.Combine(RepoRoot(), "tests", "scenarios", "scenarios.yaml"));
        yaml.Load(reader);
        return [.. ((YamlSequenceNode)yaml.Documents[0].RootNode).Children.Cast<YamlMappingNode>()];
    }

    private static string? Text(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? (value as YamlScalarNode)?.Value : null;

    [Fact]
    public void EveryScenarioIsComplete()
    {
        var scenarios = Scenarios();

        Assert.True(scenarios.Count >= 20, $"only {scenarios.Count} scenarios");
        Assert.Equal(scenarios.Count, scenarios.Select(s => Text(s, "id")).Distinct().Count());
        Assert.All(scenarios, s =>
        {
            var id = Text(s, "id");
            Assert.False(string.IsNullOrWhiteSpace(Text(s, "question")), id);
            Assert.False(string.IsNullOrWhiteSpace(Text(s, "plant")), id);
            Assert.False(string.IsNullOrWhiteSpace(Text(s, "cleanup")), id);
            Assert.NotEmpty(((YamlSequenceNode)s.Children[new YamlScalarNode("check")]).Children);
            var expect = (YamlMappingNode)s.Children[new YamlScalarNode("expect")];
            _ = new Regex(Text(expect, "finding")!); // compiles
        });
    }

    [Fact]
    public void ScenarioOutputKeepsProblems()
    {
        // The test project only builds jumpbag.dll and doesn't reference it, so the method is reached by name.
        var cli = Path.Combine(RepoRoot(), "src", "JumpBag.Cli", "bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0-windows", "jumpbag.dll");
        var read = System.Reflection.Assembly.LoadFrom(cli).GetType("ScenarioCommand")!.GetMethod("Findings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

        var (findings, _) = ((List<string>, List<string>))read.Invoke(null, ["""{ "problems": ["The print spooler is disabled."], "findings": ["No default printer is set."] }"""])!;

        Assert.Equal(["The print spooler is disabled.", "No default printer is set."], findings);
    }

    [Fact]
    public void ExpectedActionsExist()
    {
        var actions = ActionCatalog.Load(Path.Combine(RepoRoot(), "packs")).Actions.Select(a => a.Id).ToList();

        foreach (var scenario in Scenarios())
        {
            var expected = Text((YamlMappingNode)scenario.Children[new YamlScalarNode("expect")], "action");
            if (expected is not null)
                Assert.True(actions.Any(a => a.StartsWith(expected, StringComparison.Ordinal)), $"{Text(scenario, "id")}: no action {expected}");
        }
    }
}
