using JumpBag.Core.Setup;

namespace JumpBag.Core.Tests;

/// <summary>jumpbag setup's file steps: a stable server path across upgrades, other people's skills left alone, the first backup kept.</summary>
public sealed class InstallLayoutTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("jumpbag-layout-").FullName;

    public void Dispose()
    {
        var current = new DirectoryInfo(Path.Combine(root, "current"));
        if (current.Exists && current.LinkTarget is not null)
            current.Delete();
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void TheJunctionMovesToTheNewVersionWhileTheOldServerIsInUse()
    {
        var v1 = Directory.CreateDirectory(Path.Combine(root, "0.1.0")).FullName;
        var v2 = Directory.CreateDirectory(Path.Combine(root, "0.2.0")).FullName;
        File.WriteAllText(Path.Combine(v1, "jumpbag-mcp.exe"), "one");
        File.WriteAllText(Path.Combine(v2, "jumpbag-mcp.exe"), "two");
        var current = Path.Combine(root, "current");

        InstallLayout.PointJunction(current, v1);
        using (File.Open(Path.Combine(current, "jumpbag-mcp.exe"), FileMode.Open, FileAccess.Read, FileShare.Read)) // a client running it
            InstallLayout.PointJunction(current, v2);

        Assert.Equal("two", File.ReadAllText(Path.Combine(current, "jumpbag-mcp.exe")));
        Assert.Equal("one", File.ReadAllText(Path.Combine(v1, "jumpbag-mcp.exe"))); // the old version is untouched
    }

    [Fact]
    public void ARealFolderWhereTheJunctionGoesIsLeftAlone()
    {
        var real = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
        File.WriteAllText(Path.Combine(real, "keep.txt"), "x");

        Assert.Throws<IOException>(() => InstallLayout.PointJunction(real, root));
        Assert.True(File.Exists(Path.Combine(real, "keep.txt")));
    }

    // Someone's own skill may well mention JumpBag; only the marker file JumpBag ships makes a folder ours.
    [Fact]
    public void OnlyTheMarkerFileMakesASkillOurs()
    {
        File.WriteAllText(Path.Combine(root, "SKILL.md"), "---\nname: windows\ndescription: My notes, including how I use JumpBag\n---");
        Assert.False(InstallLayout.IsOurSkill(root));

        File.WriteAllText(Path.Combine(root, InstallLayout.SkillMarker), "x");
        Assert.True(InstallLayout.IsOurSkill(root));
    }

    [Fact]
    public void TheShippedSkillHasTheMarker()
    {
        var repo = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(repo, "JumpBag.slnx")))
            repo = Path.GetDirectoryName(repo)!;

        Assert.True(InstallLayout.IsOurSkill(Path.Combine(repo, "skill", "jumpbag")));
    }

    // A user name can hold %, & or ^, which cmd would have read as variables or commands.
    [Fact]
    public void AJunctionPathIsOnlyAPath()
    {
        var odd = Directory.CreateDirectory(Path.Combine(root, "a%PATH%b&c^d")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(odd, "0.1.0")).FullName;
        File.WriteAllText(Path.Combine(target, "jumpbag-mcp.exe"), "one");
        var link = Path.Combine(odd, "current");

        InstallLayout.PointJunction(link, target);

        Assert.Equal("one", File.ReadAllText(Path.Combine(link, "jumpbag-mcp.exe")));
        Assert.Equal(target, new DirectoryInfo(link).LinkTarget?.TrimEnd('\\'));
        new DirectoryInfo(link).Delete();
    }

    [Fact]
    public void TheFirstBackupIsKept()
    {
        var config = Path.Combine(root, "settings.json");
        File.WriteAllText(config, "original");
        InstallLayout.BackUpOnce(config);
        File.WriteAllText(config, "edited by setup");
        InstallLayout.BackUpOnce(config);

        Assert.Equal("original", File.ReadAllText(config + ".jumpbag-backup"));
    }
}
