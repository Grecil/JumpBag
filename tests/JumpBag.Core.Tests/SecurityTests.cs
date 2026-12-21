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

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void YourOwnFolderIsFine() => Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(folder));

    [Fact]
    public void AnotherAccountWithWriteAccessIsNamed()
    {
        // A made-up account from this PC's domain: a specific other user, not a group.
        var other = new System.Security.Principal.SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-1999");
        var file = Path.Combine(folder, "jumpbag.dll");
        File.WriteAllText(file, "x");
        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(other, System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
        info.SetAccessControl(security);

        var why = JumpBag.Core.Safety.OtherWriters.Check(folder);

        Assert.NotNull(why);
        Assert.Contains(other.Value, why, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherAccountThatCanRenameTheFolderAboveIsNamed()
    {
        // It could move the folder away and put its own in the same place.
        var other = new System.Security.Principal.SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-1999");
        var inside = Directory.CreateDirectory(Path.Combine(folder, "tools", "jumpbag")).FullName;
        var above = new DirectoryInfo(Path.Combine(folder, "tools"));
        var security = above.GetAccessControl();
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(other, System.Security.AccessControl.FileSystemRights.Delete, System.Security.AccessControl.AccessControlType.Allow));
        above.SetAccessControl(security);

        Assert.Contains(other.Value, JumpBag.Core.Safety.OtherWriters.Check(inside), StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderThatDoesntExistYetIsFine() => Assert.Null(JumpBag.Core.Safety.OtherWriters.Check(Path.Combine(folder, "journal-not-created")));
}
