using System.Security.AccessControl;
using System.Security.Principal;
using JumpBag.Core.Setup;
using JumpBag.Core.Watcher;

namespace JumpBag.Core.Tests;

/// <summary>
/// The service writes its folder as SYSTEM, and any account may create folders in ProgramData. So a folder or a link
/// that another account put there first is moved aside, never written to. In these tests, you stand in for SYSTEM.
/// </summary>
public sealed class WatchFolderTests : IDisposable
{
    private static readonly SecurityIdentifier You = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier SomeoneElse = new("S-1-5-21-1111111111-2222222222-3333333333-1999");

    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-watchfolder-tests", Guid.NewGuid().ToString("N"));
    private readonly string elsewhere;
    private readonly string parent;
    private readonly string folder;

    public WatchFolderTests()
    {
        elsewhere = Path.Combine(root, "elsewhere");
        parent = Path.Combine(root, "ProgramData", "JumpBag");
        folder = Path.Combine(parent, "watcher");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(Path.GetDirectoryName(parent)!);
    }

    public void Dispose() => Delete(root);

    /// <summary>Deletes a folder that may be secured: its owner can always change its permissions back.</summary>
    private static void Delete(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.LinkTarget is null)
        {
            var security = new DirectorySecurity();
            security.AddAccessRule(new FileSystemAccessRule(You, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(security);
            foreach (var sub in directory.GetDirectories())
                Delete(sub.FullName);
            foreach (var file in directory.GetFiles())
                file.Delete();
        }

        directory.Delete();
    }

    private static void AssertOnlyAdministratorsCanChange(string path)
    {
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        string[] trusted = [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value, You.Value];
        var writers = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => (r.FileSystemRights & ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)) != 0)
            .Select(r => ((SecurityIdentifier)r.IdentityReference).Value)
            .Distinct();
        Assert.Equal(trusted.Order(), writers.Order());
    }

    [Fact]
    public void ANewFolderAndItsParentCanBeChangedOnlyByAdministrators()
    {
        Assert.Empty(WatchFolder.Secure(folder, You));

        AssertOnlyAdministratorsCanChange(parent);
        AssertOnlyAdministratorsCanChange(folder);
    }

    [Fact]
    public void ItsOwnFilesStayAndAreSecuredToo()
    {
        Directory.CreateDirectory(folder);
        var findings = Path.Combine(folder, "findings.json");
        File.WriteAllText(findings, "[]");

        Assert.Empty(WatchFolder.Secure(folder, You));
        Assert.Empty(WatchFolder.Secure(folder, You)); // the next start

        Assert.Equal("[]", File.ReadAllText(findings));
        AssertOnlyAdministratorsCanChange(findings);
    }

    [Fact]
    public void AnExistingFolderThatLetsUsersWriteIsSecuredToo()
    {
        Directory.CreateDirectory(folder);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var directory = new DirectoryInfo(folder);
        var open = directory.GetAccessControl();
        open.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(open);

        Assert.Empty(WatchFolder.Secure(folder, You));

        Assert.True(new DirectoryInfo(folder).GetAccessControl().AreAccessRulesProtected);
        AssertOnlyAdministratorsCanChange(folder);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinkInItsPlaceIsMovedAsideAndNeverFollowed(bool atParent)
    {
        Directory.CreateDirectory(Path.Combine(elsewhere, "watcher"));
        if (!atParent)
            Directory.CreateDirectory(parent);
        InstallLayout.PointJunction(atParent ? parent : folder, elsewhere);
        Assert.NotNull(new DirectoryInfo(atParent ? parent : folder).LinkTarget);
        var before = new DirectoryInfo(elsewhere).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

        var moved = Assert.Single(WatchFolder.Secure(folder, You));

        Assert.Null(new DirectoryInfo(parent).LinkTarget);
        Assert.Null(new DirectoryInfo(folder).LinkTarget);
        Assert.NotNull(new DirectoryInfo(moved).LinkTarget);
        Assert.Equal(before, new DirectoryInfo(elsewhere).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void AFolderWithALinkInItIsMovedAside()
    {
        Directory.CreateDirectory(folder);
        InstallLayout.PointJunction(Path.Combine(folder, "events.jsonl"), elsewhere);

        Assert.Single(WatchFolder.Secure(folder, You));

        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void AFileInItsPlaceIsMovedAside()
    {
        File.WriteAllText(parent, "x");

        var moved = Assert.Single(WatchFolder.Secure(folder, You));

        Assert.Equal("x", File.ReadAllText(moved));
        Assert.True(Directory.Exists(folder));
    }

    // Making a folder that another account really owns needs administrator rights, so this asks about yours instead.
    [Fact]
    public void AnotherAccountsFolderOrFileIsntTrusted()
    {
        var owner = (SecurityIdentifier)new DirectoryInfo(elsewhere).GetAccessControl().GetOwner(typeof(SecurityIdentifier))!;

        Assert.False(WatchFolder.IsForeign(elsewhere, [owner]));
        Assert.True(WatchFolder.IsForeign(elsewhere, [SomeoneElse]));

        var file = Path.Combine(elsewhere, "findings.json");
        File.WriteAllText(file, "[]");
        Assert.True(WatchFolder.IsForeign(file, [SomeoneElse]));
    }
}
