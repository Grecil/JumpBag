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

    [Theory]
    [InlineData("---\nname: windows\ndescription: Diagnose, explain and fix this Windows PC with JumpBag's read-only tools\n---", true)]
    [InlineData("---\nname: windows\ndescription: My own notes about Windows\n---", false)]
    public void OnlyJumpBagsOwnSkillCountsAsOurs(string skill, bool ours)
    {
        File.WriteAllText(Path.Combine(root, "SKILL.md"), skill);

        Assert.Equal(ours, InstallLayout.IsOurSkill(root));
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
