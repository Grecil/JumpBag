using System.Text.RegularExpressions;

namespace JumpBag.Core.Tests;

/// <summary>Every skill must load in Claude Code and every link in it must work.</summary>
public partial class SkillTests
{
    [GeneratedRegex(@"\]\((?!https?://|#)([^)#\s]+)(#[^)]*)?\)")]
    private static partial Regex RelativeLink();

    public static TheoryData<string> Skills()
    {
        var data = new TheoryData<string>();
        foreach (var dir in Directory.GetDirectories(Path.Combine(Root(), "skill")).Order(StringComparer.Ordinal))
            data.Add(Path.GetFileName(dir));
        return data;
    }

    [Theory]
    [MemberData(nameof(Skills))]
    public void SkillHasValidFrontMatter(string skill)
    {
        var path = Path.Combine(Root(), "skill", skill, "SKILL.md");
        Assert.True(File.Exists(path), $"{skill} has no SKILL.md");

        var lines = File.ReadAllLines(path);
        Assert.Equal("---", lines[0]);
        var end = Array.IndexOf(lines, "---", 1);
        Assert.True(end > 0, $"{skill}: front matter is not closed");

        var fields = lines[1..end]
            .Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim());

        Assert.Equal(skill, fields.GetValueOrDefault("name"));
        var description = fields.GetValueOrDefault("description") ?? "";
        Assert.InRange(description.Length, 80, 1024);
    }

    [Theory]
    [MemberData(nameof(Skills))]
    public void SkillLinksPointAtFilesThatExist(string skill)
    {
        var dir = Path.Combine(Root(), "skill", skill);
        foreach (var file in Directory.GetFiles(dir, "*.md", SearchOption.AllDirectories))
        {
            foreach (Match link in RelativeLink().Matches(File.ReadAllText(file)))
            {
                var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, link.Groups[1].Value));
                Assert.True(File.Exists(target) || Directory.Exists(target), $"{Path.GetRelativePath(dir, file)} links to missing {link.Groups[1].Value}");
            }
        }
    }

    [Fact]
    public void TheExamplePackToCopyStillPassesValidation()
    {
        var report = JumpBag.Core.Packs.PackValidator.Validate(Path.Combine(Root(), "docs", "examples", "example"));

        Assert.False(report.HasErrors, string.Join("\n", report.Issues.Select(i => i.Message)));
    }

    [Fact]
    public void TheRouterListsEveryPlaybook()
    {
        var skill = Path.Combine(Root(), "skill", "windows");
        var router = File.ReadAllText(Path.Combine(skill, "SKILL.md"));
        foreach (var playbook in Directory.GetFiles(Path.Combine(skill, "playbooks"), "*.md"))
            Assert.Contains($"(playbooks/{Path.GetFileName(playbook)})", router, StringComparison.Ordinal);
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return dir!.FullName;
    }
}
