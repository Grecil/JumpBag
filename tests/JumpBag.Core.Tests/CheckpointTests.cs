using System.Text.Json;
using System.Text.Json.Nodes;
using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>
/// Checkpoint, diff and rollback for real, on a key and a folder of this test's own: what was changed outside
/// JumpBag is listed, put back, and the rollback itself can be rolled back.
/// </summary>
public sealed class CheckpointTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "jumpbag-checkpoint-tests", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagCheckpointTests\{Guid.NewGuid():N}";
    private readonly Journal journal;
    private readonly TimeMachine machine;

    public CheckpointTests()
    {
        Directory.CreateDirectory(Path.Combine(scratch, "folder"));
        journal = new Journal(Path.Combine(scratch, "journal"));
        machine = new TimeMachine(new CheckpointStore(Path.Combine(scratch, "checkpoints")), journal) { IsElevated = () => false };

        using var key = Registry.CurrentUser.CreateSubKey(keySubpath);
        key.SetValue("Flag", 1, RegistryValueKind.DWord);
        key.SetValue("Text", "hello", RegistryValueKind.String);
        key.SetValue("Path", @"%USERPROFILE%\x", RegistryValueKind.ExpandString);
        key.SetValue("List", new[] { "a", "b" }, RegistryValueKind.MultiString);
        key.SetValue("Bytes", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
        key.SetValue("Big", 1L << 40, RegistryValueKind.QWord);
        using var child = key.CreateSubKey("Child");
        child.SetValue("Inner", "kept", RegistryValueKind.String);

        File.WriteAllText(Path.Combine(scratch, "folder", "a.txt"), "first");
        File.WriteAllText(Path.Combine(scratch, "folder", "b.txt"), "second");
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string Key => $@"HKCU\{keySubpath}";

    private CapturedState FlagCapture() =>
        new("registry_value", JsonNode.Parse($$"""{"path":"HKCU:\\{{keySubpath.Replace(@"\", @"\\", StringComparison.Ordinal)}}","name":"Flag"}"""), new JsonObject());

    private CheckpointInfo Capture(string kind = CheckpointKinds.Capture) =>
        machine.Create(new CheckpointRequest("test", kind, ["registry", "files"], [Key], [Path.Combine(scratch, "folder")]));

    private void ChangeEverything()
    {
        using var key = Registry.CurrentUser.OpenSubKey(keySubpath, writable: true)!;
        key.SetValue("Flag", 0, RegistryValueKind.DWord);       // changed
        key.DeleteValue("Text");                                  // removed
        key.SetValue("Added", "new", RegistryValueKind.String);   // added
        key.SetValue("List", new[] { "a" }, RegistryValueKind.MultiString);
        key.DeleteSubKeyTree("Child");                            // key removed
        using (var deep = key.CreateSubKey(@"Fresh\Deep"))        // key added
            deep.SetValue("X", 1, RegistryValueKind.DWord);
        using (key.CreateSubKey("Empty"))                         // an empty key: left out
        {
        }

        File.WriteAllText(Path.Combine(scratch, "folder", "a.txt"), "edited");
        File.Delete(Path.Combine(scratch, "folder", "b.txt"));
        File.WriteAllText(Path.Combine(scratch, "folder", "c.txt"), "added");
    }

    [Fact]
    public void DiffListsWhatChangedOutsideJumpBag()
    {
        var checkpoint = Capture();
        Assert.Empty(machine.Diff(checkpoint).Changes);

        ChangeEverything();
        var changes = machine.Diff(checkpoint).Changes;

        Assert.Contains(changes, c => c.What == "changed" && c.Item == $@"{Key}\Flag" && c.Before == "1" && c.After == "0");
        Assert.Contains(changes, c => c.What == "removed" && c.Item == $@"{Key}\Text" && c.Before == "\"hello\"");
        Assert.Contains(changes, c => c.What == "added" && c.Item == $@"{Key}\Added");
        Assert.Contains(changes, c => c.What == "changed" && c.Item == $@"{Key}\List");
        Assert.Contains(changes, c => c.What == "removed" && c.Item == $@"{Key}\Child");
        Assert.Contains(changes, c => c.What == "added" && c.Item == $@"{Key}\Fresh"); // the top of what was added, once
        Assert.DoesNotContain(changes, c => c.Item.EndsWith(@"\Fresh\Deep", StringComparison.Ordinal));
        Assert.DoesNotContain(changes, c => c.Item.EndsWith(@"\Empty", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Area == "files" && c.What == "changed" && c.Item.EndsWith("a.txt", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Area == "files" && c.What == "removed" && c.Item.EndsWith("b.txt", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Area == "files" && c.What == "added" && c.Item.EndsWith("c.txt", StringComparison.Ordinal));
        Assert.All(changes, c => Assert.Null(c.By)); // nothing in the journal made them
    }

    [Fact]
    public void RollbackPutsEverythingBackAndCanItselfBeRolledBack()
    {
        var checkpoint = Capture();
        ChangeEverything();

        var result = machine.Rollback(checkpoint);

        Assert.True(result.Complete, string.Join("\n", result.Results.Where(r => !r.Ok).Select(r => $"{r.Change.Item}: {r.Detail}")));
        Assert.Empty(machine.Diff(checkpoint).Changes);
        using (var key = Registry.CurrentUser.OpenSubKey(keySubpath)!)
        {
            Assert.Equal(1, key.GetValue("Flag"));
            Assert.Equal("hello", key.GetValue("Text"));
            Assert.Equal(@"%USERPROFILE%\x", key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
            Assert.Equal(RegistryValueKind.ExpandString, key.GetValueKind("Path"));
            Assert.Equal(new[] { "a", "b" }, key.GetValue("List"));
            Assert.Equal(new byte[] { 1, 2, 3 }, key.GetValue("Bytes"));
            Assert.Equal(1L << 40, key.GetValue("Big"));
            Assert.Null(key.GetValue("Added"));
            Assert.Null(key.OpenSubKey("Fresh"));
            Assert.Equal("kept", key.OpenSubKey("Child")!.GetValue("Inner"));
        }

        Assert.Equal("first", File.ReadAllText(Path.Combine(scratch, "folder", "a.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(scratch, "folder", "b.txt")));
        Assert.False(File.Exists(Path.Combine(scratch, "folder", "c.txt")));

        // The journal records the rollback, and the state before it is a checkpoint of its own.
        var entry = journal.Load(result.Entry.Id)!;
        Assert.Equal(TimeMachine.RollbackActionId, entry.ActionId);
        Assert.Equal(Outcomes.Committed, entry.Outcome);
        Assert.Equal(CheckpointKinds.BeforeRollback, result.Before.Kind);

        var again = machine.Rollback(result.Before);
        Assert.True(again.Complete);
        using (var key = Registry.CurrentUser.OpenSubKey(keySubpath)!)
            Assert.Equal(0, key.GetValue("Flag"));
        Assert.Equal("added", File.ReadAllText(Path.Combine(scratch, "folder", "c.txt")));
    }

    [Fact]
    public void AFileThatCouldntBeCopiedIsNeverTakenForOneAddedSince()
    {
        var locked = Path.Combine(scratch, "folder", "locked.db");
        File.WriteAllText(locked, "someone's data");
        CheckpointInfo checkpoint;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            checkpoint = Capture();

        Assert.Contains(checkpoint.Notes, n => n.Contains("locked", StringComparison.Ordinal));
        Assert.DoesNotContain(machine.Diff(checkpoint).Changes, c => c.Item == locked);

        File.WriteAllText(Path.Combine(scratch, "folder", "c.txt"), "added");
        Assert.True(machine.Rollback(checkpoint).Complete);
        Assert.Equal("someone's data", File.ReadAllText(locked));
    }

    [Fact]
    public void AFileAddedSinceIsSetAsideNotDeletedAndKeptFromPruning()
    {
        var checkpoint = Capture();
        File.WriteAllText(Path.Combine(scratch, "folder", "c.txt"), "work");

        Assert.True(machine.Rollback(checkpoint).Complete);

        Assert.False(File.Exists(Path.Combine(scratch, "folder", "c.txt")));
        var aside = Directory.GetFiles(Path.Combine(machine.Store.FolderOf(checkpoint.Id), "set-aside"));
        Assert.Equal("work", File.ReadAllText(Assert.Single(aside)));
        Assert.True(machine.Store.HoldsSetAside(checkpoint.Id));
        for (var i = 0; i < 3; i++)
            Capture();
        machine.Store.Prune(keep: 1);
        Assert.NotNull(machine.Store.Find(checkpoint.Id));
    }

    private CheckpointInfo CaptureFiles(string root) =>
        machine.Create(new CheckpointRequest("test", CheckpointKinds.Capture, ["files"], [], [root]));

    /// <summary>Local Group Policy's folder, usually missing until a tool writes Registry.pol with LGPO.exe.</summary>
    [Fact]
    public void AFolderMissingAtCheckpointThatAppearsLaterIsSetAside()
    {
        var root = Path.Combine(scratch, "GroupPolicy");
        var checkpoint = CaptureFiles(root);

        Directory.CreateDirectory(Path.Combine(root, "Machine"));
        File.WriteAllText(Path.Combine(root, "Machine", "Registry.pol"), "PReg");
        File.WriteAllText(Path.Combine(root, "gpt.ini"), "[General]");

        var changes = machine.Diff(checkpoint).Changes;
        Assert.Contains(changes, c => c.Area == "files" && c.What == "added" && c.Item == Path.Combine(root, "Machine", "Registry.pol"));
        Assert.Contains(changes, c => c.Area == "files" && c.What == "added" && c.Item == Path.Combine(root, "gpt.ini"));

        Assert.True(machine.Rollback(checkpoint).Complete);
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(machine.Store.FolderOf(checkpoint.Id), "set-aside")).Length);
        Assert.Empty(machine.Diff(checkpoint).Changes);
    }

    /// <summary>GroupPolicy is a hidden folder: hidden files in it are saved, compared and put back, still hidden.</summary>
    [Fact]
    public void HiddenFilesInAHiddenFolderArePutBack()
    {
        var root = Path.Combine(scratch, "GroupPolicy");
        var user = Directory.CreateDirectory(Path.Combine(root, "User"));
        var pol = Path.Combine(user.FullName, "Registry.pol");
        File.WriteAllText(pol, "before");
        File.SetAttributes(pol, FileAttributes.Hidden);
        user.Attributes |= FileAttributes.Hidden;
        new DirectoryInfo(root).Attributes |= FileAttributes.Hidden;
        var checkpoint = CaptureFiles(root);
        Assert.Empty(machine.Diff(checkpoint).Changes);

        File.SetAttributes(pol, FileAttributes.Normal);
        File.WriteAllText(pol, "the tool's policies");
        File.SetAttributes(pol, FileAttributes.Hidden);

        Assert.Contains(machine.Diff(checkpoint).Changes, c => c.What == "changed" && c.Item == pol);
        Assert.True(machine.Rollback(checkpoint).Complete);
        Assert.Equal("before", File.ReadAllText(pol));
        Assert.True(File.GetAttributes(pol).HasFlag(FileAttributes.Hidden));
        Assert.Empty(machine.Diff(checkpoint).Changes);
    }

    [Fact]
    public void DefaultFilesIncludeLocalGroupPolicy() =>
        Assert.Contains(Path.Combine(Environment.SystemDirectory, "GroupPolicy"), FilesArea.DefaultFiles);

    [Fact]
    public void AnInterruptedChangeBlocksRollback()
    {
        var checkpoint = Capture();
        ChangeEverything();
        journal.Save(new JournalEntry { Id = "20991231-000000-crash1", Started = DateTimeOffset.Now, ActionId = "x.y", Outcome = Outcomes.Applying });

        var refusal = Assert.Throws<EngineException>(() => machine.Rollback(checkpoint));

        Assert.Contains("interrupted", refusal.Message, StringComparison.Ordinal);
        using var key = Registry.CurrentUser.OpenSubKey(keySubpath)!;
        Assert.Equal(0, key.GetValue("Flag"));
    }

    [Fact]
    public void AnInterruptedRollbackIsFinishedByRunningItAgain()
    {
        var checkpoint = Capture();
        ChangeEverything();
        var crashed = new JournalEntry
        {
            Id = "20991231-000000-crash2",
            Started = DateTimeOffset.Now,
            ActionId = TimeMachine.RollbackActionId,
            Outcome = Outcomes.Applying,
            Parameters = new Dictionary<string, string> { ["checkpoint"] = checkpoint.Id, ["before"] = "x" },
        };
        journal.Save(crashed);

        var result = machine.Rollback(checkpoint);

        Assert.True(result.Complete);
        Assert.Equal(result.Entry.Id, journal.Load(crashed.Id)!.UndoneBy);
        Assert.Empty(journal.MarkInterrupted()); // nothing left blocking jumpbag run
    }

    [Fact]
    public void ARollbackEntryIsUndoneByRollingBackNotByUndo()
    {
        var checkpoint = Capture();
        ChangeEverything();
        var result = machine.Rollback(checkpoint);
        var engine = new TransactionEngine(ActionCatalog.Load(Directory.CreateDirectory(Path.Combine(scratch, "packs")).FullName), journal, TestEngineOptions.Safe());

        var refusal = Assert.Throws<EngineException>(() => engine.Undo(result.Entry.Id, new RunRequest(Approved: true)));

        Assert.Contains($"jumpbag rollback {result.Before.Id}", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DiffNamesTheJumpBagActionThatMadeAChange()
    {
        var checkpoint = Capture();
        using (var key = Registry.CurrentUser.OpenSubKey(keySubpath, writable: true)!)
            key.SetValue("Flag", 5, RegistryValueKind.DWord);
        var entry = new JournalEntry
        {
            Id = "20991231-000000-abcdef",
            Started = DateTimeOffset.Now,
            ActionId = "registry.user-value.set",
            Outcome = Outcomes.Committed,
            Captured = [new CapturedState("registry_value", System.Text.Json.Nodes.JsonNode.Parse($$"""{"path":"HKCU:\\{{keySubpath.Replace(@"\", @"\\", StringComparison.Ordinal)}}","name":"Flag"}"""), new System.Text.Json.Nodes.JsonObject())],
        };
        journal.Save(entry);

        var change = Assert.Single(machine.Diff(checkpoint).Changes);

        Assert.Equal("20991231-000000-abcdef registry.user-value.set", change.By);
    }

    [Fact]
    public void DiffAttributeSkipsEntriesMarkedUndone()
    {
        var checkpoint = Capture();
        using (var key = Registry.CurrentUser.OpenSubKey(keySubpath, writable: true)!)
            key.SetValue("Flag", 5, RegistryValueKind.DWord);
        journal.Save(new JournalEntry
        {
            Id = "20991231-000000-undone",
            Started = DateTimeOffset.Now,
            ActionId = "registry.user-value.set",
            Outcome = Outcomes.Committed,
            UndoneBy = "20991231-000001-undo",
            Captured = [FlagCapture()],
        });

        var change = Assert.Single(machine.Diff(checkpoint).Changes);

        Assert.Null(change.By);
    }

    [Fact]
    public void RollbackDoesNotMarkLaterJournalEntriesAsUndone()
    {
        var checkpoint = machine.Create(new CheckpointRequest("full", CheckpointKinds.Checkpoint, ["registry"], [Key]));
        using (var key = Registry.CurrentUser.OpenSubKey(keySubpath, writable: true)!)
            key.SetValue("Flag", 5, RegistryValueKind.DWord);
        journal.Save(new JournalEntry { Id = "20991231-000000-later1", Started = DateTimeOffset.Now, ActionId = "x.y", Outcome = Outcomes.Committed, Captured = [FlagCapture()] });

        var result = machine.Rollback(checkpoint);

        Assert.True(result.Complete);
        Assert.Null(journal.Load("20991231-000000-later1")!.UndoneBy);
    }

    [Fact]
    public void RefusesWhileASafetyStopIsActive()
    {
        var checkpoint = Capture();
        ChangeEverything();
        journal.SetSafetyStop("test");

        Assert.Throws<EngineException>(() => machine.Rollback(checkpoint));

        using var key = Registry.CurrentUser.OpenSubKey(keySubpath)!;
        Assert.Equal(0, key.GetValue("Flag"));
    }

    [Fact]
    public void RefusesAnotherAccountsCheckpoint()
    {
        var checkpoint = Capture();
        ChangeEverything();
        checkpoint.UserSid = "S-1-5-21-1111111111-2222222222-3333333333-1999";
        machine.Store.Save(checkpoint);

        var refusal = Assert.Throws<EngineException>(() => machine.Rollback(checkpoint));

        Assert.Contains("another account", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdminChangesNeedAnElevatedRollback()
    {
        var diff = new DiffResult(Capture(), [new Change { Area = "services", Item = "x start type", What = "changed", NeedsAdmin = true }], []);

        Assert.Contains("administrator rights", machine.WhyNot(diff.Checkpoint, diff), StringComparison.Ordinal);
    }

    [Fact]
    public void FindsCheckpointsByIdPrefixOrName()
    {
        var named = machine.Create(new CheckpointRequest("before debloat", CheckpointKinds.Checkpoint, ["registry"], [Key]));
        Capture();

        Assert.Equal(named.Id, machine.Store.Find("before debloat")!.Id);
        Assert.Equal(named.Id, machine.Store.Find(named.Id[..20])!.Id);
        Assert.Equal(named.Id, machine.Store.Find(null)!.Id); // the newest full checkpoint, not the newer capture
    }

    [Fact]
    public void KeepsTheNewestCheckpoints()
    {
        for (var i = 0; i < 3; i++)
            Capture();

        machine.Create(new CheckpointRequest("baseline", CheckpointKinds.Checkpoint, ["registry"], [Key]));

        var deleted = machine.Store.Prune(keep: 2);

        Assert.Single(deleted); // one of the three captures; the full checkpoint is counted on its own
        Assert.Equal(3, machine.Store.List().Count);
        Assert.NotNull(machine.Store.Find("baseline"));
    }

    /// <summary>A record as another account could write it: a folder of its own, but any id and date it likes.</summary>
    private static void Plant(CheckpointStore store, string folder, string id, DateTimeOffset created)
    {
        var path = Directory.CreateDirectory(Path.Combine(store.Directory, folder)).FullName;
        File.WriteAllText(Path.Combine(path, "checkpoint.json"), JsonSerializer.Serialize(new CheckpointInfo { Id = id, Name = "planted", Created = created }, CheckpointStore.Json));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(@"..\neighbour")]
    public void ARecordThatNamesAnotherFolderIsNotACheckpointAndPruningLeavesThatFolderAlone(string id)
    {
        var store = new CheckpointStore(Path.Combine(scratch, "outer", "checkpoints"));
        var neighbour = Directory.CreateDirectory(Path.Combine(scratch, "outer", "neighbour")).FullName;
        for (var i = 0; i < 3; i++)
            Plant(store, $"old{i}", id, DateTimeOffset.UnixEpoch.AddDays(i));

        Assert.Empty(store.List());
        Assert.Null(store.Find("planted"));
        Assert.Empty(store.Prune(keep: 1));
        Assert.True(Directory.Exists(store.Directory));
        Assert.True(Directory.Exists(neighbour));
    }

    [Fact]
    public void ARecordThatCarriesAnotherCheckpointsIdIsNotFound()
    {
        var real = Capture();
        Plant(machine.Store, "planted", real.Id, DateTimeOffset.Now.AddDays(1));

        Assert.Equal("test", machine.Store.Find(real.Id)!.Name);
        Assert.Single(machine.Store.List());
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".. ")]
    [InlineData("...")]
    [InlineData(@"..\neighbour")]
    [InlineData("../neighbour")]
    [InlineData(@"inside\deeper")]
    [InlineData("C:")]
    public void DeleteRefusesAnIdThatIsntAFolderNameInTheStore(string id)
    {
        var store = new CheckpointStore(Path.Combine(scratch, "outer", "checkpoints"));
        var neighbour = Directory.CreateDirectory(Path.Combine(scratch, "outer", "neighbour")).FullName;
        var deeper = Directory.CreateDirectory(Path.Combine(store.Directory, "inside", "deeper")).FullName;

        Assert.False(store.Delete(id));
        Assert.True(Directory.Exists(neighbour));
        Assert.True(Directory.Exists(deeper));
        Assert.True(store.Delete("inside"));
    }
}

/// <summary>What diff leaves out, and how it shows what it doesn't: no real system state is touched.</summary>
public class CheckpointAreaTests
{
    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{GUID}\Count")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs")]
    [InlineData(@"HKCU\Software\Classes\Local Settings\MuiCache")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\bam\State\UserSettings")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{x}\{y}")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\EventLog\Application\VSSetup")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\hivelist")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Signature Updates")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Exclusions")] // the defender area's, read and written through Defender itself
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged")]
    public void LeavesOutWhatChangesByItself(string key) => Assert.True(RegistryArea.IsNoise(key));

    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\DiagTrack")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps")]
    public void KeepsWhereTweaksLive(string key) => Assert.False(RegistryArea.IsNoise(key));

    /// <summary>Where WinUtil, Win11Debloat and hand tweaks write, measured in a sandbox: saved, and not taken for noise.</summary>
    [Theory]
    [InlineData(@"HKCU\AppEvents\Schemes\Apps\.Default\DeviceConnect\.Current")]
    [InlineData(@"HKCU\Console\%%Startup")]
    [InlineData(@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings")]
    [InlineData(@"HKCU\Software\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy")]
    [InlineData(@"HKCU\Software\Microsoft\input\TIPC")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore")]
    [InlineData(@"HKLM\SYSTEM\Maps")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\CPSS\Store\AllowTelemetry")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\WindowsMitigation")]
    [InlineData(@"HKLM\SOFTWARE\Classes\CABFolder\Shell\runas")]
    [InlineData(@"HKLM\SOFTWARE\Classes\Msi.Package\shell\Extract")]
    public void DefaultRootsCoverWhereTweaksLive(string key)
    {
        Assert.Contains(RegistryArea.DefaultRoots, r => RegistryArea.Under(key, r));
        Assert.False(RegistryArea.IsNoise(key));
    }

    /// <summary>What Windows changed by itself while no tool ran (the sandbox's control run), and can't always be written back.</summary>
    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Winlogon\Notifications\Components\TrustedInstaller", "Events")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\DsmSvc\State", "SessionNumber")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\NcbService\NCBKapiNlmCache\2", "Data")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\WmiApRpl\Performance", "First Counter")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "SecureBootTelemetryState")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Srp\Gp", "LastSmartlockerEnabled")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Srp\Gp", "RuleCount")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR", "KGLToGCSUpdatedRevision")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "LastIndex")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "RPSessionInterval")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "FirstRun")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore\Volatile", "Any")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.7z\OpenWithList", "a")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.zst\OpenWithProgids", "7-Zip.zst")]
    // From the clean Windows 11 VM.
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer", "GlobalAssocChangedCounter")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "GlobalAssocChangedCounter")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Autologger\WPR_initiated_DiagTrackMiniLogger_WPR System Collector", "GUID")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Autologger\WPR_initiated_DiagTrackMiniLogger_WPR System Collector", "MinimumBuffers")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Autologger\WPR_initiated_DiagTrackMiniLogger_WPR System Collector", "MaximumBuffers")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting", "PreviousTelemetryMode")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\rdyboost\Parameters", "BootPlan")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\rdyboost\Parameters", "ReadyBootPlanAge")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\rdyboost\Parameters", "EffectivePends")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\rdyboost\Diagnostics", "ReadyBootTrainingCountSinceLastServicing")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\IsolationSession\Data2", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\UsageSubscriptions\1914535564", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Overrides\4\1914535564", "ImpressionTime")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "BucketHash")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "ConfidenceLevel")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "ConfidenceUpdateType")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "LastParsedBucketDataVersion")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "TaskState")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "UEFICA2023Status")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "WindowsUEFICA2023Capable")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing\DeviceAttributes", "Any")]
    // Left after rollback in every VM run: Windows writes them again straight away.
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Spynet", "LastMAPSFailureTimeString")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\ClientCache\{8B24B027-1DEE-BABB-9A95-3517DFB9C552}", "CWSCookie")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\LastOnlineScanTimeForAppCategory\855E8A7C-ECB4-4CA3-B045-1DFA50104289", "23F6AC41-7701-46EF-81FE-D3BC61D011BF")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR\Debug", "ErrorHistoryEntry_0")]
    public void WindowsOwnBookkeepingIsNoise(string key, string value) =>
        Assert.True(RegistryArea.IsNoise(key) || RegistryArea.IsNoiseValue(key, value));

    /// <summary>Real settings next to that bookkeeping stay in the diff, even where Windows itself changed them.</summary>
    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "SystemRestorePointCreationFrequency")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "AvailableUpdates")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Winlogon\Notifications\Components\TrustedInstaller", "DllName")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.txt\UserChoice", "ProgId")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\Windows.SystemToast.SecurityAndMaintenance", "Enabled")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\BITS", "Start")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\BITS", "DelayedAutostart")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer", "FirstRun")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot", "AvailableUpdates")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Overrides\4\1914535564", "EnabledState")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Autologger\DiagTrack-Listener", "Start")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Autologger\WPR_initiated_DiagTrackMiniLogger_WPR System Collector", "Start")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\rdyboost", "Start")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Spynet", "SpynetReporting")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Spynet", "SubmitSamplesConsent")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update", "AUOptions")]
    // Microsoft's SBAT opt-out for dual-boot PCs is set by hand.
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\SBAT", "OptOut")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\IsolationSession", "Start")]
    public void SettingsNextToBookkeepingStay(string key, string value)
    {
        Assert.False(RegistryArea.IsNoise(key));
        Assert.False(RegistryArea.IsNoiseValue(key, value));
    }

    [Fact]
    public void WindowsOwnTaskTogglesAreNoise()
    {
        var path = @"\Microsoft\Windows\WindowsAI\ClickToDo\ModelCachingIdle";
        Assert.True(TasksArea.IsNoise(path));
        Assert.Empty(TasksArea.Compare([new(path, true, "<Task/>")], [new(path, false, "<Task/>")]));
        Assert.False(TasksArea.IsNoise(@"\Microsoft\Windows\AppID\PolicyConverter"));
    }

    [Theory]
    [InlineData(@"\JumpBag\boot-trial")]
    [InlineData(@"\JumpBag\deadman-123")]
    [InlineData(@"\JumpBag\Defender real-time protection back on")]
    public void JumpBagSafetyTasksAreNoise(string path)
    {
        Assert.True(TasksArea.IsNoise(path));
        Assert.Empty(TasksArea.Compare([], [new(path, true, "<Task/>")]));
    }

    private static RegistrySnapshot Snapshot(string key, string name, RegValue value) => new()
    {
        Roots = [key],
        Keys = new(StringComparer.OrdinalIgnoreCase) { [key] = new(StringComparer.OrdinalIgnoreCase) { [name] = value } },
    };

    [Fact]
    public void ShowsServiceStartTypesByName()
    {
        const string key = @"HKLM\SYSTEM\CurrentControlSet\Services\DiagTrack";
        var change = Assert.Single(RegistryArea.Compare(Snapshot(key, "Start", new RegValue("DWord", "2")), Snapshot(key, "Start", new RegValue("DWord", "4")), new CheckpointInfo()));

        Assert.Equal("services", change.Area);
        Assert.Equal("DiagTrack start type", change.Item);
        Assert.Equal("Automatic (2)", change.Before);
        Assert.Equal("Disabled (4)", change.After);
        Assert.True(change.NeedsAdmin);
    }

    [Fact]
    public void ShowsFirewallRulesByName()
    {
        const string key = @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        var old = new RegistrySnapshot { Roots = [key], Keys = new(StringComparer.OrdinalIgnoreCase) { [key] = new(StringComparer.OrdinalIgnoreCase) } };
        var rule = new RegValue("String", "v2.33|Action=Block|Active=TRUE|Dir=Out|RA4=203.0.113.9|Name=JumpBag test block|");

        var change = Assert.Single(RegistryArea.Compare(old, Snapshot(key, "{1234}", rule), new CheckpointInfo()));

        Assert.Equal("firewall", change.Area);
        Assert.Equal("firewall rule 'JumpBag test block' ({1234})", change.Item);
        Assert.Equal("Action=Block Active=TRUE Dir=Out RA4=203.0.113.9", change.After);
    }

    /// <summary>
    /// What Windows writes when it registers a Store app for the user (a new account's first minutes, a Store update):
    /// left out, so rollback doesn't strip a working app of its file types, protocols and background tasks.
    /// </summary>
    [Theory]
    [InlineData(@"HKCU\Software\Classes\Extensions\ContractId\Windows.BackgroundTasks\PackageId\Clipchamp.Clipchamp_4.5.10920.0_x64__yxz26nhyzhsrt", "Any")]
    [InlineData(@"HKCU\Software\Classes\PackagedCom\Package\MSTeams_26304.1207.5384.858_x64__8wekyb3d8bbwe", "Any")]
    [InlineData(@"HKCU\Software\Classes\PackagedCom\Package", "MaxInstallOrder")]
    [InlineData(@"HKLM\SOFTWARE\Classes\PackagedCom\Package\MSTeams_26304.1207.5384.858_x64__8wekyb3d8bbwe", "Any")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Authentication\LogonUI\Notifications\BackgroundCapability\S-1-15-2-1288279408-4010470124-2163985056-447644096-1946037256-752919663-3751275627", "Any")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Package Installation\Microsoft.Todos_8wekyb3d8bbwe", "Any")]
    [InlineData(@"HKCU\Software\Classes\.3fr\OpenWithProgids", "AppXk0g4vb8gvt7b93tg50ybcy892pge6jmt")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Search", "InstalledPackagedAppsRevision")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Search", "InstalledWin32AppsRevision")]
    public void StoreAppRegistrationIsNoise(string key, string value) =>
        Assert.True(RegistryArea.IsNoise(key) || RegistryArea.IsNoiseValue(key, value));

    /// <summary>A tool's file-type choices next to app registration stay: the default program, other Open With entries, an AppX ProgID's own values.</summary>
    [Theory]
    [InlineData(@"HKCU\Software\Classes\.mp4", "")]
    [InlineData(@"HKCU\Software\Classes\.mp4\OpenWithProgids", "VLC.mp4")]
    [InlineData(@"HKCU\Software\Classes\AppX43hnxtbyyps62jhe9sqpdzxn1790zetc", "ProgrammaticAccessOnly")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled")]
    public void FileTypeChoicesNextToAppRegistrationStay(string key, string value)
    {
        Assert.False(RegistryArea.IsNoise(key));
        Assert.False(RegistryArea.IsNoiseValue(key, value));
    }

    [Fact]
    public void LeavesOutWhatRegisteringAStoreAppAddsButNotWhatAToolChanges()
    {
        const string rules = @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        const string appRule = "Clipchamp.Clipchamp_yxz26nhyzhsrtS-1-5-21-2159273791-2031369154-3061520889-1000-In-Block";
        const string goneRule = "MSTeams_8wekyb3d8bbweS-1-5-21-2159273791-2031369154-3061520889-1000-Out-Allow-InternetClient";
        const string keptRule = "Microsoft.WindowsCamera_8wekyb3d8bbweS-1-5-21-2159273791-2031369154-3061520889-1000-Out-Allow-Intranet-Authenticated";
        const string progId = @"HKCU\Software\Classes\AppX43hnxtbyyps62jhe9sqpdzxn1790zetc";
        const string newProgId = @"HKCU\Software\Classes\AppX07yddh4hf7wp93dp1gs5tkf13n28v1c9";
        RegValue Rule(string action) => new("String", $"v2.33|Action={action}|Active=TRUE|Dir=Out|Name=App|");
        RegValue Text(string text) => new("String", text);
        var old = new RegistrySnapshot
        {
            Roots = [rules, @"HKCU\Software\Classes"],
            Keys = new(StringComparer.OrdinalIgnoreCase)
            {
                [rules] = new(StringComparer.OrdinalIgnoreCase) { [goneRule] = Rule("Allow"), [keptRule] = Rule("Allow") },
                [progId] = new(StringComparer.OrdinalIgnoreCase) { ["AppUserModelID"] = Text("Microsoft.Windows.Photos_8wekyb3d8bbwe!App") },
            },
        };
        var now = new RegistrySnapshot
        {
            Roots = old.Roots,
            Keys = new(StringComparer.OrdinalIgnoreCase)
            {
                [rules] = new(StringComparer.OrdinalIgnoreCase) { [appRule] = Rule("Block"), [keptRule] = Rule("Block"), ["{1234}"] = Rule("Block") },
                [progId] = new(StringComparer.OrdinalIgnoreCase) { ["AppUserModelID"] = Text("Microsoft.Windows.Photos_8wekyb3d8bbwe!App"), ["ProgrammaticAccessOnly"] = Text("") },
                [newProgId] = new(StringComparer.OrdinalIgnoreCase) { ["AppUserModelID"] = Text("Clipchamp.Clipchamp_yxz26nhyzhsrt!App") },
                [@"HKCU\Software\Classes\ms-photos"] = new(StringComparer.OrdinalIgnoreCase) { [""] = Text("URL:ms-photos"), ["URL Protocol"] = Text("") },
                [@"HKCU\Software\Classes\toolproto"] = new(StringComparer.OrdinalIgnoreCase) { [""] = Text("URL:toolproto"), ["URL Protocol"] = Text("") },
                [@"HKCU\Software\Classes\toolproto\shell\open\command"] = new(StringComparer.OrdinalIgnoreCase) { [""] = Text("tool.exe %1") },
            },
        };

        var changes = RegistryArea.Compare(old, now, new CheckpointInfo());

        // Windows' own rules for a Store app come and go with the app; one changed since is still shown.
        Assert.DoesNotContain(changes, c => c.Item.Contains(appRule, StringComparison.Ordinal));
        Assert.DoesNotContain(changes, c => c.Item.Contains(goneRule, StringComparison.Ordinal));
        Assert.Contains(changes, c => c.What == "changed" && c.Item.Contains(keptRule, StringComparison.Ordinal));
        Assert.Contains(changes, c => c.What == "added" && c.Item.Contains("{1234}", StringComparison.Ordinal));
        // A new app's ProgID and bare protocol key are registration; a tool's value in an existing ProgID, and a
        // protocol with a handler of its own, are changes.
        Assert.DoesNotContain(changes, c => c.Item.StartsWith(newProgId, StringComparison.Ordinal));
        Assert.DoesNotContain(changes, c => c.Item.EndsWith(@"\ms-photos", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.What == "added" && c.Item == $@"{progId}\ProgrammaticAccessOnly");
        Assert.Contains(changes, c => c.What == "added" && c.Item == @"HKCU\Software\Classes\toolproto");
    }

    /// <summary>
    /// A new account's first minutes: Windows registers the Store apps installed for all users. Those aren't the
    /// user's changes; a provisioned app a tool removed for everyone is.
    /// </summary>
    [Fact]
    public void StoreAppsWindowsSetsUpForTheUserAreNotChanges()
    {
        SavedApp Store(string name, string version) => new(name, version, "store", null);
        var old = new List<SavedApp> { Store("Microsoft.WindowsCalculator", "11.2502.2.0"), Store("Microsoft.Todos", "0.176.7601.0"), Store("Microsoft.YourPhone", "0.26062.148.0") };
        var now = new List<SavedApp>
        {
            Store("Microsoft.WindowsCalculator", "11.2502.2.0"),
            Store("Clipchamp.Clipchamp", "4.5.10920.0"),     // provisioned then: Windows finishing setup
            Store("Microsoft.BingNews", "1.0.2.0"),          // provisioned then: Windows finishing setup
            Store("Vendor.Sideloaded", "1.0.0.0"),           // not provisioned: the user's
            Store("Microsoft.YourPhone", "0.26062.148.0"),   // deprovisioned only: the user keeps it
        };
        string[] then =
        [
            "Clipchamp.Clipchamp_4.5.10920.0_x64__yxz26nhyzhsrt",
            "Microsoft.BingNews_1.0.2.0_x64__8wekyb3d8bbwe",
            "Microsoft.Todos_0.176.7601.0_x64__8wekyb3d8bbwe",
            "Microsoft.PowerAutomateDesktop_1.0.2046.0_neutral_~_8wekyb3d8bbwe",
            "Microsoft.WindowsCalculator_11.2502.2.0_x64__8wekyb3d8bbwe",
            "Microsoft.YourPhone_0.26062.148.0_x64__8wekyb3d8bbwe",
        ];
        string[] after = ["Clipchamp.Clipchamp_4.5.10920.0_x64__yxz26nhyzhsrt", "Microsoft.BingNews_1.0.2.0_x64__8wekyb3d8bbwe", "Microsoft.WindowsCalculator_11.2502.2.0_x64__8wekyb3d8bbwe"];
        var notes = new List<string>();

        var changes = AppsArea.Compare(old, now, then, after, notes);

        Assert.DoesNotContain(changes, c => c.Item.Contains("Clipchamp", StringComparison.Ordinal) || c.Item.Contains("BingNews", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("2 Store app(s)", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.What == "added" && c.Item == "Store app Vendor.Sideloaded");
        // Removed for the user (listed once, as before) and for all users without ever being the user's.
        Assert.Single(changes, c => c.Item.Contains("Microsoft.Todos", StringComparison.Ordinal));
        var gone = Assert.Single(changes, c => c.Item.Contains("PowerAutomateDesktop", StringComparison.Ordinal));
        Assert.Equal("removed", gone.What);
        Assert.Equal("1.0.2046.0", gone.Before);
        Assert.Contains("reinstall", gone.CantPutBack, StringComparison.Ordinal);
        // Removed for all users only ("remove for new users"): the user still has it, so its files aren't gone.
        var deprovisioned = Assert.Single(changes, c => c.Item.Contains("Microsoft.YourPhone", StringComparison.Ordinal));
        Assert.Equal("removed", deprovisioned.What);
        Assert.Contains("new accounts won't get it", deprovisioned.CantPutBack, StringComparison.Ordinal);
        Assert.DoesNotContain("files are gone", deprovisioned.CantPutBack, StringComparison.Ordinal);

        // A checkpoint saved before JumpBag read provisioned apps behaves as it did.
        var legacy = AppsArea.Compare(old, now, null, after, []);
        Assert.Contains(legacy, c => c.Item == "Store app Clipchamp.Clipchamp" && c.What == "added");
        Assert.DoesNotContain(legacy, c => c.Item.Contains("PowerAutomateDesktop", StringComparison.Ordinal));
    }

    /// <summary>
    /// SecureBoot\AvailableUpdates is a request register: Windows clears each bit once that Secure Boot update is
    /// applied, and sets bits itself when it rolls out an update. Bits cleared since aren't a change; bits set since
    /// show, but rollback never writes the value: it can't tell Windows' request from a tool's.
    /// </summary>
    [Theory]
    [InlineData(1026, 0, false)]
    [InlineData(0x402, 0x400, false)]
    [InlineData(0x402, null, false)]
    [InlineData(0, 0x5944, true)]
    [InlineData(0x400, 0x5944, true)]
    [InlineData(null, 0x40, true)]  // requested since, where there was no value
    public void SecureBootUpdateRequestsShowOnlyWhenSetAndAreNeverPutBack(int? then, int? now, bool shown)
    {
        const string key = @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot";
        RegistrySnapshot Make(int? bits)
        {
            var snapshot = Snapshot(key, "HighConfidenceOptOut", new RegValue("DWord", "0"));
            if (bits is { } value)
                snapshot.Keys[key]["AvailableUpdates"] = new RegValue("DWord", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return snapshot;
        }

        var changes = RegistryArea.Compare(Make(then), Make(now), new CheckpointInfo());

        var request = changes.SingleOrDefault(c => c.Item.EndsWith(@"\AvailableUpdates", StringComparison.Ordinal));
        Assert.Equal(shown, request is not null);
        if (request is not null)
            Assert.Equal("Secure Boot update requests are Windows' own; rollback leaves them alone", request.CantPutBack);
    }

    /// <summary>
    /// SBAT servicing's own record, seen added with nothing running in the clean VM, is left out (deleting it could
    /// start SBAT servicing again); OptOut, which dual-boot users set by hand, is a setting.
    /// </summary>
    [Theory]
    [InlineData(null, new[] { "Revision", "Status" }, false)]          // added without OptOut
    [InlineData(null, new[] { "Revision", "OptOut" }, true)]           // added with OptOut
    [InlineData(new[] { "Revision" }, null, false)]                     // removed without OptOut
    [InlineData(new[] { "OptOut=0" }, new[] { "OptOut=1" }, true)]      // OptOut changed
    [InlineData(new[] { "Revision=1", "OptOut=1" }, new[] { "Revision=2", "OptOut=1" }, false)] // another value changed
    public void SbatServicingIsNoiseButItsOptOutIsNot(string[]? then, string[]? now, bool shown)
    {
        const string root = @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot";
        const string sbat = root + @"\SBAT";
        RegistrySnapshot Make(string[]? values)
        {
            var snapshot = new RegistrySnapshot { Roots = [root], Keys = new(StringComparer.OrdinalIgnoreCase) { [root] = new(StringComparer.OrdinalIgnoreCase) { ["AvailableUpdates"] = new("DWord", "0") } } };
            if (values is not null)
                snapshot.Keys[sbat] = values.Select(v => v.Split('=')).ToDictionary(p => p[0], p => new RegValue("DWord", p.Length > 1 ? p[1] : "1"), StringComparer.OrdinalIgnoreCase);
            RegistryArea.DropNoise(snapshot); // as Diff reads them
            return snapshot;
        }

        var changes = RegistryArea.Compare(Make(then), Make(now), new CheckpointInfo());

        Assert.Equal(shown, changes.Any(c => c.Item.Contains(@"\SBAT", StringComparison.Ordinal)));
    }

    [Fact]
    public void SbatInstalledThisBootIsNoise() =>
        Assert.True(RegistryArea.IsNoise(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\SBInstalledInCurrentBootCycle"));

    [Fact]
    public void ImportingTheFirewallPolicyWaitsWhenStoreAppsGotRulesSince()
    {
        string[] saved = ["{1234}", "MSTeams_8wekyb3d8bbweS-1-5-21-1-2-3-1000-In-Block"];
        Assert.False(RegistryArea.StoreAppRulesAddedSince(saved, [.. saved, "{5678}"]));
        Assert.True(RegistryArea.StoreAppRulesAddedSince(saved, [.. saved, "Clipchamp.Clipchamp_yxz26nhyzhsrtS-1-5-21-1-2-3-1000-Out-Block"]));
    }

    [Fact]
    public void ImportingTheFirewallPolicyWaitsWhenAnUpdateMadeARuleAgain()
    {
        const string rules = @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        static RegValue Rule(string app) => new("String", $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=5353|App={app}|Name=Contoso|");
        static Dictionary<string, RegValue> Rules(params (string Name, RegValue Value)[] items) => items.ToDictionary(i => i.Name, i => i.Value, StringComparer.OrdinalIgnoreCase);

        Assert.True(RegistryArea.ImportWouldDropRules(rules,
            Rules(("{2}", Rule(@"C:\Program Files\WindowsApps\Claude_18.35363.2.0_x64__pzs8sxrjxfjjc\app\Claude.exe"))),
            Rules(("{6}", Rule(@"C:\Program Files\WindowsApps\Claude_19.39161.4.0_x64__pzs8sxrjxfjjc\app\Claude.exe")))));
        Assert.False(RegistryArea.ImportWouldDropRules(rules,
            Rules(("{2}", Rule(@"C:\Contoso\a.exe"))),
            Rules(("{6}", Rule(@"C:\Contoso\b.exe")))));
    }

    [Fact]
    public void PuttingBackACoreServiceDisabledIsNoHazardButDisablingOneIs()
    {
        const string key = @"HKLM\SYSTEM\CurrentControlSet\Services\RpcSs";

        // RpcSs was turned off since: putting back Automatic turns it on.
        var turnedOff = Assert.Single(RegistryArea.Compare(Snapshot(key, "Start", new RegValue("DWord", "2")), Snapshot(key, "Start", new RegValue("DWord", "4")), new CheckpointInfo()));
        Assert.Null(turnedOff.Hazard);

        // The checkpoint had it off: putting that back is the hazard.
        var turnedOn = Assert.Single(RegistryArea.Compare(Snapshot(key, "Start", new RegValue("DWord", "4")), Snapshot(key, "Start", new RegValue("DWord", "2")), new CheckpointInfo()));
        Assert.Equal("core-service", turnedOn.Hazard?.Kind);
    }

    [Fact]
    public void ReadsTheBootConfigurationListing()
    {
        const string before = """
            Windows Boot Manager
            --------------------
            identifier              {9dea862c-5cdd-4e70-acc1-f32b344d4795}
            device                  partition=\Device\HarddiskVolume1
            description             Windows Boot Manager
            displayorder            {791a51f2-f159-11f1-aa59-00155d4a8601}
                                    {b2721d73-1db4-4c62-bf78-c548a880142d}
            timeout                 30

            Windows Boot Loader
            -------------------
            identifier              {791a51f2-f159-11f1-aa59-00155d4a8601}
            description             Windows 11
            hypervisorlaunchtype    Auto
            """;
        var after = before.Replace("timeout                 30", "timeout                 7", StringComparison.Ordinal).Replace("hypervisorlaunchtype    Auto", "hypervisorlaunchtype    Off", StringComparison.Ordinal);

        var parsed = BootArea.Parse(before);
        var changes = BootArea.Compare(parsed, BootArea.Parse(after));

        Assert.Equal(["device", "description", "displayorder", "timeout"], parsed["{9dea862c-5cdd-4e70-acc1-f32b344d4795}"].Keys); // not the next title
        Assert.Equal("{791a51f2-f159-11f1-aa59-00155d4a8601}, {b2721d73-1db4-4c62-bf78-c548a880142d}", parsed["{9dea862c-5cdd-4e70-acc1-f32b344d4795}"]["displayorder"]);
        Assert.Contains(changes, c => c.Item == "boot entry {9dea862c-5cdd-4e70-acc1-f32b344d4795} (Windows Boot Manager): timeout" && c.Before == "30" && c.After == "7");
        Assert.Contains(changes, c => c.Item.EndsWith("(Windows 11): hypervisorlaunchtype", StringComparison.Ordinal) && c.After == "Off");
        Assert.All(changes, c => Assert.Equal("boot", c.Hazard?.Kind)); // putting the boot configuration back is a boot hazard
    }

    /// <summary>
    /// The firmware keeps these itself: Windows gives them new ids, and a USB stick or another system adds its own.
    /// The type in the title isn't translated.
    /// </summary>
    [Fact]
    public void TheFirmwaresOwnBootEntriesAreLeftOut()
    {
        const string before = """
            Startverwaltung für Firmware
            -----------------------------
            Bezeichner              {a5a30fa2-3d06-4e9f-b5f4-a01df9d1fcba}
            displayorder            {9dea862c-5cdd-4e70-acc1-f32b344d4795}
                                    {791a51ee-f159-11f1-aa59-00155d4a8601}
            timeout                 0

            Windows-Start-Manager
            ---------------------
            Bezeichner              {9dea862c-5cdd-4e70-acc1-f32b344d4795}
            timeout                 30

            Firmwareanwendung (101fffff)
            ----------------------------
            Bezeichner              {791a51ee-f159-11f1-aa59-00155d4a8601}
            description             EFI SCSI Device
            """;
        var after = before.Replace("791a51ee", "13861b73", StringComparison.Ordinal).Replace("timeout                 30", "timeout                 7", StringComparison.Ordinal);

        var change = Assert.Single(BootArea.Compare(BootArea.Parse(before), BootArea.Parse(after)));

        Assert.EndsWith(": timeout", change.Item, StringComparison.Ordinal);
    }

    /// <summary>The boot manager's list names the added entry until it is put back: deleting that entry first, or after a failure, leaves a list that points at nothing.</summary>
    [Theory]
    [InlineData(null, "copy {bootmgr}|delete {new}")]
    [InlineData("refused", "copy {bootmgr}")]
    public void AnAddedBootEntryIsDeletedOnlyOnceTheSavedOnesAreBack(string? failure, string steps)
    {
        const string before = "Windows Boot Manager\n--------------------\nidentifier              {bootmgr}\ndisplayorder            {old}\n";
        const string after = "Windows Boot Manager\n--------------------\nidentifier              {bootmgr}\ndisplayorder            {new}\n\nWindows Boot Loader\n-------------------\nidentifier              {new}\n";
        var changes = BootArea.Compare(BootArea.Parse(before), BootArea.Parse(after));
        changes.Reverse();
        var done = new List<string>();
        var log = new RestoreLog();

        BootArea.Restore(changes, log, id => { done.Add("copy " + id); return failure; }, id => { done.Add("delete " + id); return null; });

        Assert.Equal(steps, string.Join('|', done));
        Assert.Equal(2, log.Results.Count);
        Assert.All(log.Results, r => Assert.Equal(failure is null, r.Ok));
    }

    [Fact]
    public void ABootEntryAfterAFirmwareOneIsReadWhateverItsTitle()
    {
        const string listing = "Firmware Application (101fffff)\n-------------------------------\nidentifier              {fw}\n\n-------------------\nidentifier              {loader}\n";
        Assert.Equal("{loader}", Assert.Single(BootArea.Parse(listing)).Key);
    }

    [Fact]
    public void ComparesScheduledTasks()
    {
        SavedTask Task(string path, bool enabled, string xml = "<Task/>") => new(path, enabled, xml);
        var old = new List<SavedTask>
        {
            Task(@"\Microsoft\Windows\Feedback\Siuf\DmClient", true),
            Task(@"\Microsoft\Windows\Maps\MapsUpdateTask", true),
            Task(@"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan", true, "<Task>old</Task>"),
            Task(@"\Vendor\Updater", true, "<Task>old</Task>"),
        };
        var now = new List<SavedTask>
        {
            Task(@"\Microsoft\Windows\Feedback\Siuf\DmClient", false),
            Task(@"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan", true, "<Task>rewritten by Windows Update</Task>"),
            Task(@"\Vendor\Updater", true, "<Task>new</Task>"),
            Task(@"\JumpBagTest\Added", true),
        };

        var changes = TasksArea.Compare(old, now);

        Assert.Contains(changes, c => c.Item == @"\Microsoft\Windows\Feedback\Siuf\DmClient" && c.Before == "on" && c.After == "off");
        Assert.Contains(changes, c => c.Item == @"\Microsoft\Windows\Maps\MapsUpdateTask" && c.What == "removed");
        Assert.Contains(changes, c => c.Item == @"\Vendor\Updater" && c.What == "changed");
        Assert.Contains(changes, c => c.Item == @"\JumpBagTest\Added" && c.What == "added");
        Assert.DoesNotContain(changes, c => c.Item.Contains("UpdateOrchestrator", StringComparison.Ordinal));

        // A task made to delete itself once it expires isn't missed.
        var expiring = new List<SavedTask> { Task(@"\Microsoft\Windows\Registry\rgnupdt-run", true, "<Task><Settings><DeleteExpiredTaskAfter>PT0S</DeleteExpiredTaskAfter></Settings></Task>") };
        Assert.Empty(TasksArea.Compare(expiring, []));
    }

    [Fact]
    public void ComparesPowerPlansByTheirEffectiveValues()
    {
        const string balanced = "381b4222-f694-41f0-9685-ff5bb260df2e", video = "7516b95f-f776-4464-8c53-06167f40cc99", idle = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        PowerSnapshot Snapshot(uint ac, string active, params string[] extra) => new()
        {
            Active = active,
            Schemes = new[] { balanced }.Concat(extra).ToDictionary(s => s, s => s == balanced ? "Balanced" : "Ultimate"),
            Settings = [new PowerSetting(balanced, video, idle, "Turn off display after", ac, 180)],
        };

        var changes = PowerArea.Compare(Snapshot(300, balanced), Snapshot(0, "e9a42b02-d5df-448d-aa00-03f14749eb61", "e9a42b02-d5df-448d-aa00-03f14749eb61"));

        Assert.Contains(changes, c => c.Item == "Balanced: Turn off display after (plugged in)" && c.Before == "300" && c.After == "0");
        Assert.DoesNotContain(changes, c => c.Item.Contains("on battery", StringComparison.Ordinal));
        Assert.Contains(changes, c => c.Item == "active power plan" && c.Before == "Balanced" && c.After == "Ultimate");
        Assert.Contains(changes, c => c.What == "added" && c.Item.StartsWith("power plan Ultimate", StringComparison.Ordinal));
    }
}
