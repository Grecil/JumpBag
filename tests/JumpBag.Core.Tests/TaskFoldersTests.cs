using System.Runtime.InteropServices;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Task Scheduler's folders, read while programs add and remove tasks in them.</summary>
public sealed class TaskFoldersTests
{
    public sealed class FakeCollection(List<object> items)
    {
        public int Count => items.Count;
        public object this[int index] => items[index - 1];
    }

    public sealed class FakeFolder(string path, string[] tasks, FakeFolder[] folders, params Exception[] errors)
    {
        private readonly Queue<Exception> errors = new(errors);

        public string Path => path;
        public FakeCollection GetTasks(int flags) => errors.TryDequeue(out var error) ? throw error : new([.. tasks]);
        public FakeCollection GetFolders(int flags) => new([.. folders]);
    }

    private static (List<string> Tasks, List<string> Problems) Read(FakeFolder root, Func<string, bool>? skip = null, Action<string>? each = null)
    {
        var tasks = new List<string>();
        var problems = new List<string>();
        TaskFolders.Walk(root, task =>
        {
            each?.Invoke((string)task);
            tasks.Add((string)task);
        }, (path, ex) => problems.Add($"{path}: {ex.GetType().Name}"), skip);
        return (tasks, problems);
    }

    /// <summary>Windows reports "file not found" for the whole folder when one of its tasks goes away at that moment.</summary>
    [Fact]
    public void AFolderThatChangedWhileItWasReadIsReadAgain()
    {
        var (tasks, problems) = Read(new(@"\", ["a", "b"], [new(@"\Vendor", ["c"], [])], new FileNotFoundException(), new FileNotFoundException()));

        Assert.Equal(["a", "b", "c"], tasks);
        Assert.Empty(problems);
    }

    [Fact]
    public void AFolderThatIsGoneOrClosedHidesNoOther()
    {
        Exception[] gone = [.. Enumerable.Range(0, 9).Select(_ => new FileNotFoundException())];
        var (tasks, problems) = Read(new(@"\", ["a"],
            [new(@"\Gone", ["x"], [], gone), new(@"\Closed", ["y"], [], new UnauthorizedAccessException()), new(@"\Odd", ["z"], [], new COMException("odd")), new(@"\Vendor", ["b"], [])]));

        Assert.Equal(["a", "b"], tasks);
        Assert.Equal([@"\Gone: FileNotFoundException", @"\Closed: UnauthorizedAccessException", @"\Odd: COMException"], problems);
    }

    [Fact]
    public void ATaskThatCantBeReadHidesNoOther()
    {
        var (tasks, _) = Read(new(@"\", ["a", "bad", "b"], []), each: task =>
        {
            if (task == "bad")
                throw new FileNotFoundException();
        });

        Assert.Equal(["a", "b"], tasks);
    }

    [Fact]
    public void SkippedFoldersArentOpened()
    {
        var (tasks, problems) = Read(new(@"\", ["a"], [new(@"\Microsoft", ["b"], [new(@"\Microsoft\Windows", ["x"], [], new InvalidOperationException())])]), StartupCollector.IsWindowsTaskFolder);

        Assert.Equal(["a", "b"], tasks);
        Assert.Empty(problems);
    }

    [Fact]
    public void FolderExistsTellsAFolderThatIsThereFromOneThatIsnt()
    {
        Assert.True(JumpBag.Engine.ScheduledTasks.FolderExists(@"\Microsoft\Windows"));
        Assert.False(JumpBag.Engine.ScheduledTasks.FolderExists($@"\JumpBag-no-such-folder-{Guid.NewGuid():N}"));
    }
}
