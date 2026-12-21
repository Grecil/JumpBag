using System.Runtime.InteropServices;
using JumpBag.Engine.Checkpoints;

namespace JumpBag.Core.Tests;

/// <summary>What Task Scheduler doesn't show is unknown: never taken for added or removed, and never deleted.</summary>
public sealed class TasksAreaSafetyTests
{
    public sealed class FakeTask(string? path, Exception? dataError = null)
    {
        public string Path => path ?? throw new COMException("no name");
        public bool Enabled => true;
        public string Xml => dataError is null ? "<Task/>" : throw dataError;
    }

    public sealed class FakeCollection<T>(List<T> items)
    {
        public int Count => items.Count;
        public T this[int index] => items[index - 1];
    }

    public sealed class FakeFolder(string path, List<FakeTask> tasks, List<FakeFolder>? subfolders = null, Exception? folderError = null)
    {
        public string Path => path;
        public FakeCollection<FakeTask> GetTasks(int flags) => folderError is not null ? throw folderError : new(tasks);
        public FakeCollection<FakeFolder> GetFolders(int flags) => new(subfolders ?? []);
    }

    private static SavedTask Task(string path, bool enabled = true, string xml = "<Task/>") => new(path, enabled, xml);

    private static List<Change> Compare(bool elevatedThen, TaskSnapshot old, TaskSnapshot now, bool elevatedNow, List<string>? notes = null) =>
        TasksArea.Compare(new CheckpointInfo { Elevated = elevatedThen }, old, now, elevatedNow, notes ?? []);

    [Fact]
    public void NothingIsAddedOrRemovedWhenTaskSchedulerCouldNotBeRead()
    {
        var unknown = new TaskSnapshot { Unreadable = [@"\"] };
        var tasks = new TaskSnapshot { Tasks = [Task(@"\Vendor\A"), Task(@"\Root")] };

        Assert.Empty(Compare(true, unknown, tasks, true));
        Assert.Empty(Compare(true, tasks, unknown, true));
        Assert.Empty(Compare(true, new TaskSnapshot(), tasks, true)); // how a failed reading was saved up to 0.1.0-beta.2
    }

    [Fact]
    public void AnUnreadableTaskIsLeftOutAloneAndAnUnnamedOneWithItsFolder()
    {
        var snapshot = new TaskSnapshot();

        TasksArea.Walk(new FakeFolder(@"\", [], [
            new FakeFolder(@"\Named", [new FakeTask(@"\Named\Good"), new FakeTask(@"\Named\Locked", dataError: new UnauthorizedAccessException())]),
            new FakeFolder(@"\Unnamed", [new FakeTask(@"\Unnamed\Good"), new FakeTask(null)]),
            new FakeFolder(@"\Refused", [], folderError: new COMException("denied")),
        ]), snapshot);

        Assert.Equal([@"\Named\Locked"], snapshot.UnreadableTasks);
        Assert.Equal([@"\Unnamed", @"\Refused"], snapshot.Unreadable);
        Assert.True(snapshot.Knows(@"\Named\Good"));
        Assert.True(snapshot.Knows(@"\Named\New"));
        Assert.False(snapshot.Knows(@"\named\locked"));
        Assert.False(snapshot.Knows(@"\Unnamed\Good"));
        Assert.False(snapshot.Knows(@"\Refused\Sub\Any"));
        Assert.True(snapshot.Knows(@"\RefusedNot\Any"));
    }

    [Fact]
    public void TheWholeReadingFailsWhenTheRootFolderCannotBeRead() =>
        Assert.Throws<COMException>(() => TasksArea.Walk(new FakeFolder(@"\", [], folderError: new COMException("denied")), new TaskSnapshot()));

    [Fact]
    public void ReadsThisPcsTasks()
    {
        var notes = new List<string>();
        var all = TasksArea.Read([], notes);
        var one = TasksArea.Read([@"Microsoft\Windows\Defrag\"], notes);

        Assert.Empty(notes);
        Assert.True(all.Tasks.Count > 20);
        Assert.NotEmpty(one.Tasks);
        Assert.All(one.Tasks, t => Assert.StartsWith(@"\Microsoft\Windows\Defrag\", t.Path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TasksThatOnlyAdministratorsSeeAreNotTakenForAdded()
    {
        var old = new TaskSnapshot { Tasks = [Task(@"\Vendor\Visible", true), Task(@"\Vendor\Gone")] };
        var now = new TaskSnapshot { Tasks = [Task(@"\Vendor\Visible", false), Task(@"\Vendor\AdminOnly"), Task(@"\Microsoft\Windows\Hidden")] };
        var notes = new List<string>();

        var changes = Compare(elevatedThen: false, old, now, elevatedNow: true, notes);

        Assert.Equal([(@"\Vendor\Gone", "removed"), (@"\Vendor\Visible", "changed")], changes.Select(c => (c.Item, c.What)).Order());
        Assert.Contains("2 task(s)", Assert.Single(notes), StringComparison.Ordinal);
    }

    [Fact]
    public void TasksThatOnlyAdministratorsSeeAreNotTakenForRemoved()
    {
        var old = new TaskSnapshot { Tasks = [Task(@"\Vendor\Visible", true), Task(@"\Vendor\AdminOnly")] };
        var now = new TaskSnapshot { Tasks = [Task(@"\Vendor\Visible", false), Task(@"\Mine\Added")] };
        var notes = new List<string>();

        var changes = Compare(elevatedThen: true, old, now, elevatedNow: false, notes);

        Assert.Equal([(@"\Mine\Added", "added"), (@"\Vendor\Visible", "changed")], changes.Select(c => (c.Item, c.What)).Order());
        Assert.Contains("1 task(s)", Assert.Single(notes), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, @"\Vendor\New", true)]
    [InlineData(false, false, @"\Vendor\New", true)]
    [InlineData(false, true, @"\Vendor\New", false)]
    [InlineData(true, true, @"\Locked\Sub\New", false)]
    public void OnlyATaskThatWasNotThereIsDeleted(bool elevatedThen, bool elevatedNow, string path, bool expected) =>
        Assert.Equal(expected, TasksArea.WasNotThere(new CheckpointInfo { Elevated = elevatedThen }, new TaskSnapshot { Unreadable = [@"\Locked"] }, elevatedNow, path));

    [Fact]
    public void ACaptureSaysWhichTasksAreNotThere()
    {
        var info = new CheckpointInfo { Kind = CheckpointKinds.Capture, Elevated = true, Tasks = [@"\Vendor\Here", @"Vendor", @"\Locked\Maybe", @"\Gone\"] };
        var notes = new List<string>();

        TasksArea.Describe(info, new TaskSnapshot { Tasks = [Task(@"\Vendor\Here")], Unreadable = [@"\Locked"] }, notes);

        Assert.Contains(notes, n => n.Contains("1 task(s) or task folder(s) couldn't be read", StringComparison.Ordinal));
        Assert.Contains(@"\Gone isn't there now", Assert.Single(notes, n => n.Contains("isn't there", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    /// <summary>Rollback re-creates a task with the account and logon type its saved definition names.</summary>
    [Theory]
    [InlineData("<UserId>S-1-5-18</UserId><LogonType>ServiceAccount</LogonType>", 5, "S-1-5-18")]
    [InlineData("<UserId>S-1-5-18</UserId>", 5, "S-1-5-18")]
    [InlineData("<UserId>PC\\me</UserId><LogonType>InteractiveToken</LogonType>", 3, "PC\\me")]
    [InlineData("<UserId>PC\\me</UserId><LogonType>S4U</LogonType>", 2, "PC\\me")]
    [InlineData("<GroupId>S-1-5-32-545</GroupId>", 4, "S-1-5-32-545")]
    [InlineData(null, 3, null)]
    public void RestoredTasksRunAsTheirSavedPrincipal(string? principal, int logonType, string? user)
    {
        var principals = principal is null ? "" : $"<Principals><Principal id=\"Author\">{principal}<RunLevel>LeastPrivilege</RunLevel></Principal></Principals>";
        var xml = $"""<?xml version="1.0" encoding="UTF-16"?><Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">{principals}<Actions Context="Author"><Exec><Command>a.exe</Command></Exec></Actions></Task>""";

        Assert.Equal((logonType, user), TasksArea.Principal(xml));
    }
}
