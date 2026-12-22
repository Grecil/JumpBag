namespace JumpBag.Core.Tests;

internal static class Repo
{
    /// <summary>The checkout these tests run from: the folder with JumpBag.slnx above the test's own.</summary>
    public static string Root { get; } = Find();

    private static string Find()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Could not find the repository root (JumpBag.slnx).");
    }
}
