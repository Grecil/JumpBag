using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;

namespace JumpBag.Core.Tests;

public sealed class FilesAreaSafetyTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "jumpbag-files-safety-tests", Guid.NewGuid().ToString("N"));
    private readonly List<string> restrictedDirs = [];
    private readonly Journal journal;
    private readonly TimeMachine machine;

    public FilesAreaSafetyTests()
    {
        Directory.CreateDirectory(scratch);
        journal = new Journal(Path.Combine(scratch, "journal"));
        machine = new TimeMachine(new CheckpointStore(Path.Combine(scratch, "checkpoints")), journal) { IsElevated = () => false };
    }

    public void Dispose()
    {
        foreach (var dir in restrictedDirs)
            AllowListing(dir);
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private CheckpointInfo CaptureFiles(params string[] roots) =>
        machine.Create(new CheckpointRequest("test", CheckpointKinds.Capture, ["files"], [], roots));

    private void DenyListing(string dir)
    {
        var security = new DirectoryInfo(dir).GetAccessControl();
        var user = WindowsIdentity.GetCurrent().User!;
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ListDirectory, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
        new DirectoryInfo(dir).SetAccessControl(security);
        restrictedDirs.Add(dir);
    }

    private static void AllowListing(string dir)
    {
        if (!Directory.Exists(dir))
            return;
        try
        {
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            var user = WindowsIdentity.GetCurrent().User!;
            security.RemoveAccessRuleAll(new FileSystemAccessRule(user, FileSystemRights.ListDirectory, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
            info.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void OverlappingPathsStoreEachFileOnceAndDiffCleanly()
    {
        var root = Path.Combine(scratch, "overlap");
        var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
        var a = Path.Combine(root, "a.txt");
        var b = Path.Combine(sub, "b.txt");
        File.WriteAllText(a, "alpha");
        File.WriteAllText(b, "beta");

        var checkpoint = CaptureFiles(root, sub, a, b);
        var snapshot = JsonSerializer.Deserialize<FilesSnapshot>(
            File.ReadAllText(Path.Combine(machine.Store.FolderOf(checkpoint.Id), "files.json")),
            CheckpointStore.Json)!;

        Assert.Equal(2, snapshot.Files.Count);
        Assert.Empty(machine.Diff(checkpoint).Changes);

        File.WriteAllText(b, "beta-edited");
        var change = Assert.Single(machine.Diff(checkpoint).Changes);
        Assert.Equal(b, change.Item);
        Assert.Equal("changed", change.What);
    }

    [Fact]
    public void OldCheckpointWithDuplicateFilesStillDiffsOnce()
    {
        var root = Path.Combine(scratch, "legacy");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "hosts");
        File.WriteAllText(file, "old");

        var checkpoint = CaptureFiles(file);
        var jsonPath = Path.Combine(machine.Store.FolderOf(checkpoint.Id), "files.json");
        var snapshot = JsonSerializer.Deserialize<FilesSnapshot>(File.ReadAllText(jsonPath), CheckpointStore.Json)!;
        // Simulate a checkpoint written before deduplication: one copy without a blob and one with a blob.
        var saved = Assert.Single(snapshot.Files);
        snapshot.Files = [saved with { Blob = null }, saved];
        snapshot.Roots.Add(snapshot.Roots[0]);
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(snapshot, CheckpointStore.Json));

        File.WriteAllText(file, "new");
        var change = Assert.Single(machine.Diff(checkpoint).Changes);
        Assert.Equal("changed", change.What);
        Assert.Null(change.CantPutBack);

        File.Delete(file);
        var removed = Assert.Single(machine.Diff(checkpoint).Changes);
        Assert.Equal("removed", removed.What);
        Assert.Null(removed.CantPutBack);
    }

    [Fact]
    public void RollbackMovesNewerVersionAsideWhenBeforeRollbackHasNoCopy()
    {
        var root = Path.Combine(scratch, "no-before-copy");
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "doc.txt");
        File.WriteAllText(target, "old");

        var checkpoint = CaptureFiles(root);
        File.WriteAllText(target, "newer-version");
        var changes = machine.Diff(checkpoint).Changes;
        Assert.Single(changes);

        var log = new RestoreLog();
        new FilesArea().Restore(checkpoint, machine.Store.FolderOf(checkpoint.Id), changes, log);

        var entry = Assert.Single(log.Results);
        Assert.True(entry.Ok);
        Assert.Equal("old", File.ReadAllText(target));
        var setAsideDir = Path.Combine(machine.Store.FolderOf(checkpoint.Id), FilesArea.SetAsideFolder);
        Assert.True(Directory.Exists(setAsideDir));
        var moved = Directory.GetFiles(setAsideDir).SingleOrDefault(f => File.ReadAllText(f) == "newer-version");
        Assert.NotNull(moved);
        Assert.Contains(moved!, entry.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(log.Notes, n => n.Contains(setAsideDir, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RollbackLeavesNewerFileAloneWhenMovingAsideFails()
    {
        var root = Path.Combine(scratch, "locked-newer");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "doc.txt");
        File.WriteAllText(file, "old");

        var checkpoint = CaptureFiles(root);
        var folder = machine.Store.FolderOf(checkpoint.Id);
        File.WriteAllText(file, "newer");
        var changes = machine.Diff(checkpoint).Changes;
        Assert.Single(changes);

        var log = new RestoreLog();
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            new FilesArea().Restore(checkpoint, folder, changes, log);
        }

        var entry = Assert.Single(log.Results);
        Assert.False(entry.Ok);
        Assert.Equal("newer", File.ReadAllText(file));
    }

    [Fact]
    public void RollbackUsesBeforeRollbackCopyWhenValidAndSetsAsideWhenMissingOrStale()
    {
        var root = Path.Combine(scratch, "before-copy");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "doc.txt");
        File.WriteAllText(file, "old");

        var checkpoint = CaptureFiles(root);
        File.WriteAllText(file, "newer");
        var changes = machine.Diff(checkpoint).Changes;
        Assert.Single(changes);

        // 1. Valid copy in before-rollback: overwrites directly without creating set-aside.
        var beforeValid = machine.Create(new CheckpointRequest("before", CheckpointKinds.BeforeRollback, ["files"], [], [root]));
        var validLog = new RestoreLog { Before = machine.Store.FolderOf(beforeValid.Id) };
        new FilesArea().Restore(checkpoint, machine.Store.FolderOf(checkpoint.Id), changes, validLog);
        Assert.True(Assert.Single(validLog.Results).Ok);
        Assert.Equal("old", File.ReadAllText(file));
        Assert.False(Directory.Exists(Path.Combine(machine.Store.FolderOf(checkpoint.Id), FilesArea.SetAsideFolder)));

        // 2. Copy in before-rollback has Blob = null: newer version is moved aside.
        File.WriteAllText(file, "newer-no-blob");
        var beforeMissing = machine.Create(new CheckpointRequest("before2", CheckpointKinds.BeforeRollback, ["files"], [], [root]));
        var beforeJson = Path.Combine(machine.Store.FolderOf(beforeMissing.Id), "files.json");
        var beforeSnap = JsonSerializer.Deserialize<FilesSnapshot>(File.ReadAllText(beforeJson), CheckpointStore.Json)!;
        beforeSnap.Files = [beforeSnap.Files[0] with { Blob = null }];
        File.WriteAllText(beforeJson, JsonSerializer.Serialize(beforeSnap, CheckpointStore.Json));

        var missingLog = new RestoreLog { Before = machine.Store.FolderOf(beforeMissing.Id) };
        new FilesArea().Restore(checkpoint, machine.Store.FolderOf(checkpoint.Id), changes, missingLog);
        Assert.True(Assert.Single(missingLog.Results).Ok);
        Assert.Equal("old", File.ReadAllText(file));
        var setAsideDir = Path.Combine(machine.Store.FolderOf(checkpoint.Id), FilesArea.SetAsideFolder);
        Assert.Contains(Directory.GetFiles(setAsideDir), f => File.ReadAllText(f) == "newer-no-blob");

        // 3. Copy in before-rollback is stale (file changed after before-rollback): newer version is moved aside.
        File.WriteAllText(file, "newer-after-before");
        var staleLog = new RestoreLog { Before = machine.Store.FolderOf(beforeValid.Id) };
        new FilesArea().Restore(checkpoint, machine.Store.FolderOf(checkpoint.Id), changes, staleLog);
        Assert.True(Assert.Single(staleLog.Results).Ok);
        Assert.Equal("old", File.ReadAllText(file));
        Assert.Contains(Directory.GetFiles(setAsideDir), f => File.ReadAllText(f) == "newer-after-before");
    }

    [Fact]
    public void RollbackDoesNotMoveNewerFileAsideWhenOldCopyIsMissing()
    {
        var root = Path.Combine(scratch, "missing-old-blob");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "doc.txt");
        File.WriteAllText(file, "old");

        var checkpoint = CaptureFiles(root);
        var folder = machine.Store.FolderOf(checkpoint.Id);
        File.WriteAllText(file, "newer");
        var changes = machine.Diff(checkpoint).Changes;
        File.Delete(Path.Combine(folder, "files", "000000"));

        var log = new RestoreLog();
        new FilesArea().Restore(checkpoint, folder, changes, log);

        Assert.False(Assert.Single(log.Results).Ok);
        Assert.Equal("newer", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(Path.Combine(folder, FilesArea.SetAsideFolder)));
    }

    [Fact]
    public void AFileAddedInAFolderThatCouldntBeListedThenIsNeverTakenAway()
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, "unreadable-root")).FullName;
        File.WriteAllText(Path.Combine(root, "mine.txt"), "mine");
        DenyListing(root);
        var checkpoint = CaptureFiles(root);
        AllowListing(root);

        Assert.Contains(checkpoint.Notes, n => n.Contains(root, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(machine.Diff(checkpoint).Changes);
    }

    [Fact]
    public void FolderThatCouldntBeListedAtCaptureIsLeftOutAtDiff()
    {
        var root = Path.Combine(scratch, "unreadable-capture");
        var okDir = Directory.CreateDirectory(Path.Combine(root, "ok")).FullName;
        var secretDir = Directory.CreateDirectory(Path.Combine(root, "secret")).FullName;
        var okFile = Path.Combine(okDir, "ok.txt");
        var secretFile = Path.Combine(secretDir, "secret.txt");
        File.WriteAllText(okFile, "ok-old");
        File.WriteAllText(secretFile, "secret-data");
        DenyListing(secretDir);

        var checkpoint = CaptureFiles(root);
        Assert.Contains(checkpoint.Notes, n => n.Contains(secretDir, StringComparison.OrdinalIgnoreCase));

        AllowListing(secretDir);
        File.WriteAllText(okFile, "ok-new");
        var diff = machine.Diff(checkpoint);

        Assert.DoesNotContain(diff.Changes, c => c.Item.Equals(secretFile, StringComparison.OrdinalIgnoreCase));
        var change = Assert.Single(diff.Changes);
        Assert.Equal(okFile, change.Item);
        Assert.Contains(diff.Notes, n => n.Contains("couldn't be listed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FolderThatCouldntBeListedAtDiffIsLeftOut()
    {
        var root = Path.Combine(scratch, "unreadable-diff");
        var okDir = Directory.CreateDirectory(Path.Combine(root, "ok")).FullName;
        var secretDir = Directory.CreateDirectory(Path.Combine(root, "secret")).FullName;
        var okFile = Path.Combine(okDir, "ok.txt");
        var secretFile = Path.Combine(secretDir, "secret.txt");
        File.WriteAllText(okFile, "ok-old");
        File.WriteAllText(secretFile, "secret-data");

        var checkpoint = CaptureFiles(root);
        DenyListing(secretDir);
        File.WriteAllText(okFile, "ok-new");

        var diff = machine.Diff(checkpoint);

        Assert.DoesNotContain(diff.Changes, c => c.Item.Equals(secretFile, StringComparison.OrdinalIgnoreCase));
        var change = Assert.Single(diff.Changes);
        Assert.Equal(okFile, change.Item);
        Assert.Contains(diff.Notes, n => n.Contains(secretDir, StringComparison.OrdinalIgnoreCase));
    }
}
