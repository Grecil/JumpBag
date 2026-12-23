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
    public void AReleaseUsesItsOwnPacksEvenInsideACheckout()
    {
        // A folder that looks like this project's checkout (a cloned repository, say) mustn't swap in its own
        // scripts under the names of actions the person trusts.
        var release = Directory.CreateDirectory(Path.Combine(root, "release", "packs")).Parent!.FullName;
        var checkout = Directory.CreateDirectory(Path.Combine(root, "checkout", "packs")).Parent!.FullName;
        File.WriteAllText(Path.Combine(checkout, "JumpBag.slnx"), "");

        Assert.Equal(Path.Combine(release, "packs"), InstallLayout.PacksRoot(release, checkout, Path.Combine(root, "installed")));
    }

    [Fact]
    public void ADevelopmentBuildUsesTheCheckoutItRunsInOrElseTheInstalledPacks()
    {
        var build = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName; // no packs beside it
        var checkout = Directory.CreateDirectory(Path.Combine(root, "checkout", "packs")).Parent!.FullName;
        File.WriteAllText(Path.Combine(checkout, "JumpBag.slnx"), "");
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere", "packs")).Parent!.FullName; // no JumpBag.slnx
        var installed = Path.Combine(root, "installed");

        Assert.Equal(Path.Combine(checkout, "packs"), InstallLayout.PacksRoot(build, checkout, installed));
        Assert.Equal(Path.Combine(installed, "packs"), InstallLayout.PacksRoot(build, elsewhere, installed));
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
        Assert.True(InstallLayout.IsOurSkill(Path.Combine(Repo.Root, "skill", "jumpbag")));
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

    // A running program holds its file open, so it can't be opened exclusively; that marks its folder as in use,
    // however the program was started (through current or not).
    [Fact]
    public void AnEarlierVersionStaysWhileAProgramRunsFromIt()
    {
        var running = Directory.CreateDirectory(Path.Combine(root, "versions", "0.1.0-1")).FullName;
        var idle = Directory.CreateDirectory(Path.Combine(root, "versions", "0.1.0-2")).FullName;
        File.WriteAllText(Path.Combine(running, "jumpbag-mcp.exe"), "one");
        File.WriteAllText(Path.Combine(idle, "jumpbag-mcp.exe"), "two");
        Directory.CreateDirectory(Path.Combine(idle, "packs"));

        List<string> kept;
        using (File.Open(Path.Combine(running, "jumpbag-mcp.exe"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            kept = InstallLayout.RemoveUnused([running, idle, Path.Combine(root, "never-made")]);

        Assert.Equal([running], kept);
        Assert.True(File.Exists(Path.Combine(running, "jumpbag-mcp.exe")));
        Assert.False(Directory.Exists(idle));
    }

    // The old install's mcp folder held the old current junction: removing the folder removes the junction only.
    [Fact]
    public void RemovingAnOldFolderLeavesWhatAJunctionInItPointsTo()
    {
        var target = Directory.CreateDirectory(Path.Combine(root, "versions", "0.2.0-1")).FullName;
        File.WriteAllText(Path.Combine(target, "jumpbag-mcp.exe"), "new");
        var old = Directory.CreateDirectory(Path.Combine(root, "mcp")).FullName;
        InstallLayout.PointJunction(Path.Combine(old, "current"), target);

        Assert.Empty(InstallLayout.RemoveUnused([old]));
        Assert.False(Directory.Exists(old));
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "jumpbag-mcp.exe")));
    }

    [Fact]
    public void ACopySetupDidNotInstallSaysWhenTheClientsUseAnotherVersion()
    {
        var userRoot = Path.Combine(root, "JumpBag");
        var download = Directory.CreateDirectory(Path.Combine(root, "Downloads", "jumpbag")).FullName;
        File.WriteAllText(Path.Combine(download, "jumpbag-mcp.exe"), "x");
        var installedExe = Path.Combine(userRoot, "current", "jumpbag.exe");

        string? Note(string self, string version, string? installed) =>
            InstallLayout.UpgradeNote(self, version, userRoot, exe => exe == installedExe ? installed : throw new InvalidOperationException(exe));

        Assert.Contains("isn't set up yet", Note(download, "0.2.0+abc", null));
        Assert.Null(Note(download, "0.2.0+abc", "0.2.0+abc"));
        Assert.Equal("This is JumpBag 0.2.0, but setup installed 0.1.0, which your AI clients use: run 'jumpbag setup' to update them.",
            Note(download, "0.2.0+1234567890abcdef", "0.1.0+fedcba0987654321"));
        Assert.Contains("This is JumpBag 0.2.0+1234567, but setup installed 0.2.0+fedcba0", Note(download, "0.2.0+1234567890abcdef", "0.2.0+fedcba0987654321"));

        // The installed copy itself, and a development build (no MCP server beside it), say nothing.
        Assert.Null(Note(Path.Combine(userRoot, "versions", "0.1.0-1"), "0.2.0", "0.1.0"));
        Assert.Null(Note(Directory.CreateDirectory(Path.Combine(root, "bin")).FullName, "0.2.0", null));
    }

    [Fact]
    public void ASettingsFileWithCommentsGetsAnotherBackupBecauseAnEditDropsThem()
    {
        var config = Path.Combine(root, "mcp.json");
        File.WriteAllText(config, "{ }");
        InstallLayout.BackUp(config, losesComments: false);
        File.WriteAllText(config, "{ /* mine */ }");
        var withComments = InstallLayout.BackUp(config, losesComments: true);
        Assert.NotEqual(config + ".jumpbag-backup", withComments);
        Assert.Equal(File.ReadAllText(config), File.ReadAllText(withComments)); // the one setup names

        var backups = Directory.GetFiles(root, "mcp.json.jumpbag-backup*").Select(File.ReadAllText).Order(StringComparer.Ordinal);
        Assert.Equal(["{ /* mine */ }", "{ }"], backups);
    }

    [Theory]
    [InlineData("{ \"servers\": {}, }", false)] // a comma at the end is no comment
    [InlineData("{ // mine\n \"servers\": {} }", true)]
    [InlineData("{ \"a\": \"http://x\" }", false)]
    [InlineData(null, false)]
    public void KnowsWhenAnEditWouldDropComments(string? existing, bool drops) =>
        Assert.Equal(drops, McpClients.DropsComments(McpConfigFormat.VsCodeJson, existing));

    [Fact]
    public void MirroringAFolderRemovesWhatIsGoneAndNeverLeavesItWithoutItsMarker()
    {
        var from = Directory.CreateDirectory(Path.Combine(root, "from", "playbooks")).Parent!.FullName;
        File.WriteAllText(Path.Combine(from, InstallLayout.SkillMarker), "");
        File.WriteAllText(Path.Combine(from, "SKILL.md"), "new");
        File.WriteAllText(Path.Combine(from, "playbooks", "wsl.md"), "new");
        var to = Directory.CreateDirectory(Path.Combine(root, "to", "playbooks", "gone")).Parent!.Parent!.FullName;
        File.WriteAllText(Path.Combine(to, InstallLayout.SkillMarker), "");
        File.WriteAllText(Path.Combine(to, "SKILL.md"), "old");
        File.WriteAllText(Path.Combine(to, "playbooks", "old.md"), "old");
        File.WriteAllText(Path.Combine(to, "playbooks", "gone", "x.md"), "old");

        using (File.Open(Path.Combine(to, "SKILL.md"), FileMode.Open, FileAccess.Read, FileShare.Read)) // an editor has it open
            Assert.Throws<IOException>(() => InstallLayout.Mirror(from, to));
        Assert.True(InstallLayout.IsOurSkill(to)); // so the next setup can finish it

        InstallLayout.Mirror(from, to);

        Assert.Equal("new", File.ReadAllText(Path.Combine(to, "SKILL.md")));
        Assert.Equal([InstallLayout.SkillMarker, "SKILL.md", @"playbooks\wsl.md"], Directory.GetFiles(to, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(to, f)).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(to, "playbooks", "gone")));
    }

    [Fact]
    public void InstalledFilesLoseTheDownloadedMark()
    {
        var from = Directory.CreateDirectory(Path.Combine(root, "from")).FullName;
        File.WriteAllText(Path.Combine(from, "a.exe"), "x");
        File.WriteAllText(Path.Combine(from, "a.exe:Zone.Identifier"), "[ZoneTransfer]\r\nZoneId=3");
        File.WriteAllText(Path.Combine(from, "b.exe"), "x"); // never had a mark

        InstallLayout.Mirror(from, Path.Combine(root, "to"));

        Assert.True(File.Exists(Path.Combine(root, "to", "b.exe")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(root, "to", "a.exe")));
        Assert.False(File.Exists(Path.Combine(root, "to", "a.exe:Zone.Identifier")));
        Assert.True(File.Exists(Path.Combine(from, "a.exe:Zone.Identifier")));
    }

    [Fact]
    public void ASkillWithAnOpenFileIsStillOursOnTheNextRemoval()
    {
        var skill = Directory.CreateDirectory(Path.Combine(root, "skill", "playbooks")).Parent!.FullName;
        File.WriteAllText(Path.Combine(skill, InstallLayout.SkillMarker), "");
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "x");

        using (File.Open(Path.Combine(skill, "SKILL.md"), FileMode.Open, FileAccess.Read, FileShare.Read)) // an editor has it open
            Assert.Throws<IOException>(() => InstallLayout.RemoveSkill(skill));
        Assert.True(InstallLayout.IsOurSkill(skill));

        InstallLayout.RemoveSkill(skill);
        Assert.False(Directory.Exists(skill));
    }

    [Fact]
    public void TheFirstBackupIsKept()
    {
        var config = Path.Combine(root, "settings.json");
        File.WriteAllText(config, "original");
        InstallLayout.BackUp(config, losesComments: false);
        File.WriteAllText(config, "edited by setup");
        InstallLayout.BackUp(config, losesComments: false);

        Assert.Equal("original", File.ReadAllText(config + ".jumpbag-backup"));
    }
}
