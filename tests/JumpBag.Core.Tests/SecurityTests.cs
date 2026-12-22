using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>
/// Journal entries are checked against the action on undo: a declarative tweak puts back only the values it
/// writes, whatever the saved state says.
/// </summary>
public sealed class SecurityTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-security-tests", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagSecurityTests\{Guid.NewGuid():N}";

    public SecurityTests() => Directory.CreateDirectory(scratch);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath + "-other", throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void UndoRestoresOnlyTheValuesATweakWrites()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", $$"""
                id: demo.flag.set
                version: 1.0.0
                title: Set a flag
                tier: auto-undo
                elevation: none
                reboot: none
                touches: [registry]
                set_registry:
                  - path: 'HKCU:\{{keySubpath}}'
                    name: Flag
                    type: DWord
                    value: '1'
                """);
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var engine = new TransactionEngine(ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!), journal, TestEngineOptions.Safe());
        var run = engine.Run("demo.flag.set", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);

        // Someone edits the saved state to point at a value the action never writes.
        var entry = journal.Load(run.Id)!;
        entry.Captured[0].Args!["path"] = $@"HKCU:\{keySubpath}-other";
        journal.Save(entry);

        var undo = engine.Undo(run.Id, new RunRequest(Approved: true));

        Assert.NotEqual(Outcomes.Undone, undo.Outcome);
        Assert.Contains(undo.Steps, s => s.Detail.Contains("doesn't capture", StringComparison.Ordinal));
        using var other = Registry.CurrentUser.OpenSubKey(keySubpath + "-other");
        Assert.Null(other);
    }
}

/// <summary>
/// An elevated run refuses files another account could change: that account would get administrator rights, and
/// SYSTEM through the dead-man's switch task. You, Administrators and SYSTEM are trusted.
/// </summary>
public sealed class OtherWritersTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "jumpbag-otherwriters-tests", Guid.NewGuid().ToString("N"));

    public OtherWritersTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        // The links only, never what they point to.
        foreach (var link in links)
            Directory.Delete(link);
        Directory.Delete(folder, recursive: true);
    }

    // A made-up account from this PC's domain: a specific other user, not a group.
    private static readonly System.Security.Principal.SecurityIdentifier Other = new("S-1-5-21-1111111111-2222222222-3333333333-1999");

    private readonly List<string> links = [];

    private string Make(params string[] names) => Directory.CreateDirectory(Path.Combine([folder, .. names])).FullName;

    private string Link(string name, string target)
    {
        var link = Path.Combine(folder, name);
        JumpBag.Core.Setup.InstallLayout.PointJunction(link, target);
        links.Add(link);
        return link;
    }

    /// <summary>Lets the other account change this folder (or link) only, or only what's made in it later.</summary>
    private static void LetOtherChange(string path, bool onlyNewItems = false)
    {
        var info = new DirectoryInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(Other, System.Security.AccessControl.FileSystemRights.Modify,
            onlyNewItems ? System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit : System.Security.AccessControl.InheritanceFlags.None,
            onlyNewItems ? System.Security.AccessControl.PropagationFlags.InheritOnly : System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    [Fact]
    public void YourOwnFolderIsFine() => Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(folder));

    [Fact]
    public void AnotherAccountWithWriteAccessIsNamed()
    {
        var file = Path.Combine(folder, "jumpbag.dll");
        File.WriteAllText(file, "x");
        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(Other, System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
        info.SetAccessControl(security);

        var why = JumpBag.Core.Safety.OtherWriters.Check(folder);

        Assert.NotNull(why);
        Assert.Contains(Other.Value, why, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherAccountThatCanRenameTheFolderAboveIsNamed()
    {
        // It could move the folder away and put its own in the same place.
        var inside = Directory.CreateDirectory(Path.Combine(folder, "tools", "jumpbag")).FullName;
        var above = new DirectoryInfo(Path.Combine(folder, "tools"));
        var security = above.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(Other, System.Security.AccessControl.FileSystemRights.Delete, System.Security.AccessControl.AccessControlType.Allow));
        above.SetAccessControl(security);

        Assert.Contains(Other.Value, JumpBag.Core.Safety.OtherWriters.Check(inside), StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderThatDoesntExistYetIsFine() => Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(Path.Combine(folder, "journal-not-created")));

    [Fact]
    public void AJunctionIsJudgedByTheFolderItLeadsTo()
    {
        var target = Make("target");
        LetOtherChange(target);

        Assert.Contains(Other.Value, JumpBag.Core.Safety.OtherWriters.Check(Link("link", target)), StringComparison.Ordinal);
    }

    [Fact]
    public void AJunctionToATrustedFolderPasses()
    {
        // As installed: current leads to versions\<v>, and the packs are below it.
        Make("versions", "1", "packs");
        var link = Link("current", Path.Combine(folder, "versions", "1"));

        Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(link + "\\"));
        Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(Path.Combine(link, "packs")));
    }

    [Fact]
    public void ALinkHigherUpInThePathIsFollowed()
    {
        // The other account can't change the packs, but it can swap the folder that holds them.
        var target = Make("target");
        Make("target", "app", "packs");
        LetOtherChange(target);

        Assert.Contains(Other.Value, JumpBag.Core.Safety.OtherWriters.Check(Path.Combine(Link("link", target), "app", "packs")), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryLinkInAChainIsChecked()
    {
        // Both ends are fine, but the other account can point the middle link elsewhere.
        var middle = Link("middle", Make("target"));
        var first = Link("first", middle);
        Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(first));

        LetOtherChange(middle);

        Assert.Contains(Other.Value, JumpBag.Core.Safety.OtherWriters.Check(first), StringComparison.Ordinal);
    }

    [Fact]
    public void ALinkInsideTheFolderIsFollowed()
    {
        // The way there is checked too, not only what's in the folder it leads to.
        var above = Make("above");
        var target = Make("above", "target");
        var packs = Make("packs");
        Link("packs\\linked", target);
        Link("packs\\back", packs); // back to the folder itself: nothing new to check
        Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(packs));

        LetOtherChange(above);

        Assert.Contains(Other.Value, JumpBag.Core.Safety.OtherWriters.Check(packs), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("journal")]
    public void ALinkThatCantBeFollowedIsRefusedByName(string below)
    {
        var gone = Make("gone");
        var dangling = Link("dangling", gone);
        Directory.Delete(gone);
        var second = Make("second");
        var loop = Link("loop", second);
        Directory.Delete(second);
        Link("second", loop);

        foreach (var link in new[] { dangling, loop })
        {
            var path = Path.Combine(link, below);
            Assert.Contains("is a link that can't be followed", JumpBag.Core.Safety.OtherWriters.Check(path), StringComparison.Ordinal);
            // Making the folder fails here, which must not let the command run. No other account is involved, so none is blamed.
            var refusal = JumpBag.Core.Safety.OtherWriters.Refusal([("The journal", path)]);
            Assert.StartsWith("The journal can't be checked", refusal, StringComparison.Ordinal);
            Assert.Contains(link, refusal, StringComparison.Ordinal);
            Assert.DoesNotContain("account", refusal, StringComparison.Ordinal);
            Assert.NotNull(JumpBag.Core.Safety.OtherWriters.Refusal(packs: folder, journal: path));
        }

        Assert.Contains(dangling, JumpBag.Core.Safety.OtherWriters.Check(Path.Combine(dangling, below)), StringComparison.Ordinal);
        Assert.Contains(loop, JumpBag.Core.Safety.OtherWriters.Check(Path.Combine(loop, below)), StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingJournalFolderIsMadeAndChecked()
    {
        // The folder above passes, but what's made in it lets the other account in.
        var shared = Make("shared");
        LetOtherChange(shared, onlyNewItems: true);
        var journal = Path.Combine(shared, "journal");
        Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(journal));

        var refusal = JumpBag.Core.Safety.OtherWriters.Refusal(packs: folder, journal: journal);

        Assert.True(Directory.Exists(journal));
        Assert.NotNull(refusal);
        Assert.Contains(Other.Value, JumpBag.Core.Safety.OtherWriters.Check(journal), StringComparison.Ordinal);
    }

    [Fact]
    public void AJournalFolderThatCantBeMadeIsARefusal()
    {
        var file = Path.Combine(folder, "journal");
        File.WriteAllText(file, "x");

        Assert.NotNull(JumpBag.Core.Safety.OtherWriters.Refusal(packs: folder, journal: file));
    }
}
