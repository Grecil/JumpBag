using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Which program has a file open, asked of Windows for real files.</summary>
public sealed class FileLocksTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("jumpbag-locks").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void NamesTheProgramThatHasTheFileOpen()
    {
        var file = Path.Combine(folder, "it’s open.txt");
        using (File.Create(file))
        {
            foreach (var path in new[] { file, folder })
            {
                var report = FileLocksCollector.Collect(path);

                Assert.Equal((Environment.ProcessId, "JumpBag itself"), (Assert.Single(report.LockedBy).Pid, report.LockedBy[0].Kind));
                Assert.Contains($"process {Environment.ProcessId}", Assert.Single(report.Findings), StringComparison.Ordinal);
            }
        }

        var free = FileLocksCollector.Collect(file);
        Assert.Empty(free.LockedBy);
        Assert.Contains("No program has this file open", Assert.Single(free.Findings), StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingFileAndAnEmptyFolderAreNotLocked()
    {
        var missing = FileLocksCollector.Collect(Path.Combine(folder, "gone.txt"));
        Assert.False(missing.Exists);
        Assert.Contains("doesn't exist", Assert.Single(missing.Findings), StringComparison.Ordinal);

        var empty = FileLocksCollector.Collect(folder);
        Assert.Equal((true, 0), (empty.Exists, empty.FilesChecked));
        Assert.Contains("works inside the folder", Assert.Single(empty.Findings), StringComparison.Ordinal);
    }

    [Fact]
    public void AServiceIsNamed() =>
        Assert.Contains("the service WSearch", Assert.Single(FileLocksCollector.Findings([new("Windows Search", "SearchIndexer", 9, "service", "WSearch")], folder: false)), StringComparison.Ordinal);
}
