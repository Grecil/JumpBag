namespace JumpBag.Core.Tests;

/// <summary>Files several JumpBag processes share: a save replaces the file even while another process reads it.</summary>
public sealed class AtomicFileTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("jumpbag-atomic-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void WriteReplacesAFileAReaderHasOpen()
    {
        var path = Path.Combine(root, "state.json");
        AtomicFile.Write(path, "a");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) // how AtomicFile.Read opens it
            AtomicFile.Write(path, "b");

        Assert.Equal("b", AtomicFile.Read(path));
    }

    [Fact]
    public void WriteWaitsOutAReaderThatBlocksTheSwap()
    {
        var path = Path.Combine(root, "state.json");
        AtomicFile.Write(path, "a");

        var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); // how File.ReadAllText opens it
        // A thread of its own, not the pool: a busy test run could starve a pool task past the retries.
        var closing = new Thread(() =>
        {
            Thread.Sleep(200);
            reader.Dispose();
        });
        closing.Start();
        try
        {
            AtomicFile.Write(path, "b");
        }
        finally
        {
            closing.Join();
        }

        Assert.Equal("b", AtomicFile.Read(path));
    }

    [Fact]
    public void WriteThroughASymbolicLinkKeepsTheLink()
    {
        var target = Path.Combine(root, "real.wslconfig");
        var link = Path.Combine(root, ".wslconfig");
        AtomicFile.Write(target, "a");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // Creating a symbolic link needs Developer Mode or administrator rights on Windows.
        }

        AtomicFile.Write(link, "b");

        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal("b", AtomicFile.Read(target));
    }

    [Fact]
    public void ASaveGoesThroughWhileAnotherHoldsTheOldTempName()
    {
        var path = Path.Combine(root, "state.json");
        AtomicFile.Write(path, "old");

        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None)) // another process saving the same file
            AtomicFile.Write(path, "new");

        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public void ReadSeesTheWholeFile()
    {
        var path = Path.Combine(root, "state.json");
        const string text = "{\"name\": \"Café Grüße ✓ 日本\"}\n";

        AtomicFile.Write(path, text);

        Assert.Equal(text, AtomicFile.Read(path));
    }
}
