using JumpBag.Core.Packs;

namespace JumpBag.Core.Tests;

public class RepositoryPacksTests
{
    [Fact]
    public void EveryPackInTheRepository_PassesValidation()
    {
        var packsDir = Path.Combine(FindRepositoryRoot(), "packs");
        var packs = Directory.GetDirectories(packsDir);
        Assert.NotEmpty(packs);

        foreach (var dir in packs)
        {
            var report = PackValidator.Validate(dir);
            var details = string.Join(Environment.NewLine, report.Issues.Select(i => $"{i.Code} {i.File}:{i.Line} {i.Message}"));
            Assert.False(report.HasErrors, $"{dir}{Environment.NewLine}{details}");
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Could not find the repository root (JumpBag.slnx).");
    }
}
