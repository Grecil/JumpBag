using System.Text.RegularExpressions;
using JumpBag.Core.Packs;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

public partial class RepositoryPacksTests
{
    [Fact]
    public void EveryPackInTheRepository_PassesValidation()
    {
        var packsDir = Path.Combine(Repo.Root, "packs");
        var packs = Directory.GetDirectories(packsDir);
        Assert.NotEmpty(packs);

        foreach (var dir in packs)
        {
            var report = PackValidator.Validate(dir);
            var details = string.Join(Environment.NewLine, report.Issues.Select(i => $"{i.Code} {i.File}:{i.Line} {i.Message}"));
            Assert.False(report.HasErrors, $"{dir}{Environment.NewLine}{details}");
        }
    }

    [Fact]
    public void EveryWindows11ActionChecksTheBuild()
    {
        var actions = ActionCatalog.Load(Path.Combine(Repo.Root, "packs")).Actions
            .Where(a => a.Manifest.Title!.Contains("(Windows 11)", StringComparison.Ordinal)).ToList();

        Assert.NotEmpty(actions);
        Assert.All(actions, a => Assert.Contains(a.Manifest.Preconditions, p =>
            p.TryGetValue("os_build_at_least", out var build) && Convert.ToInt32(build, System.Globalization.CultureInfo.InvariantCulture) >= 22000));
    }

    /// <summary>There is one skill, jumpbag, and its playbooks: a pack's text that names another sends the agent nowhere.</summary>
    [Fact]
    public void ShippedTextsNameOnlyRealPlaybooks()
    {
        var playbooks = Path.Combine(Repo.Root, "skill", "jumpbag", "playbooks");
        var wrong = Directory.EnumerateFiles(Path.Combine(Repo.Root, "packs"), "*.yaml", SearchOption.AllDirectories)
            .SelectMany(file =>
            {
                var text = File.ReadAllText(file);
                return OldSkillName().Matches(text).Select(m => m.Value)
                    .Concat(PlaybookName().Matches(text).SelectMany(m => m.Groups.Values.Skip(1)).Where(g => g.Success).Select(g => g.Value).Where(name => !File.Exists(Path.Combine(playbooks, $"{name}.md"))))
                    .Select(name => $"{Path.GetRelativePath(Repo.Root, file)}: {name}");
            })
            .ToList();

        Assert.Empty(wrong);
    }

    [GeneratedRegex(@"\bwindows-[a-z-]+\b")]
    private static partial Regex OldSkillName();

    [GeneratedRegex(@"\b(?:([a-z-]+)\s+and\s+)?([a-z-]+)\s+playbooks?\b")]
    private static partial Regex PlaybookName();
}
