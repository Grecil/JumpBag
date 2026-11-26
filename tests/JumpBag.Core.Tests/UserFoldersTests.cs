using JumpBag.Core.Settings;

namespace JumpBag.Core.Tests;

/// <summary>Where the person's folders live, and whether OneDrive really backs them up.</summary>
public sealed class UserFoldersTests
{
    private const string Profile = @"C:\Users\alex";

    private static UserFolder F(string name, string path, int items = 10, bool exists = true) =>
        new(name, path, UserFoldersCollector.Classify(path, Profile, [@"C:\Users\alex\OneDrive"]), exists, exists ? items : null);

    private static UserFoldersReport Report(OneDriveState oneDrive, List<LeftoverFolder>? leftovers = null, params UserFolder[] folders) => new()
    {
        Folders = [.. folders],
        OneDrive = oneDrive,
        Leftovers = leftovers ?? [],
    };

    private static readonly OneDriveState Working = new(true, "desktop app", true, ["personal"], 1);
    private static readonly UserFolder[] BackedUp =
    [
        F("Desktop", @"C:\Users\alex\OneDrive\Desktop"),
        F("Documents", @"C:\Users\alex\OneDrive\Documents"),
        F("Pictures", @"C:\Users\alex\OneDrive\Pictures"),
        F("Downloads", @"C:\Users\alex\Downloads"),
    ];

    [Theory]
    [InlineData(@"C:\Users\alex\OneDrive\Desktop", "OneDrive")]
    [InlineData(@"C:\Users\alex\OneDrive - Contoso\Documents", "OneDrive")] // a work account's folder
    [InlineData(@"C:\Users\alex\Documents", "local")]
    [InlineData(@"D:\Pictures", "elsewhere")]
    [InlineData(@"\\nas\home\alex\Documents", "elsewhere")]
    public void ClassifiesWhereAFolderLives(string path, string location) =>
        Assert.Equal(location, UserFoldersCollector.Classify(path, Profile, [@"C:\Users\alex\OneDrive"]));

    [Fact]
    public void SaysNothingWhenOneDriveBacksUpTheMainFolders() => Assert.Empty(UserFoldersCollector.Findings(Report(Working, null, BackedUp)));

    [Theory]
    [InlineData(false, 0, 0, "isn't installed any more", "winget install Microsoft.OneDrive")]
    [InlineData(true, 0, 0, "no account is signed in", "sign in")]
    [InlineData(true, 1, 0, "isn't syncing", "finish setting up")]
    public void FoldersInOneDriveWithoutOneDriveArentBackedUp(bool installed, int accounts, int roots, string state, string fix)
    {
        var od = new OneDriveState(installed, installed ? "desktop app" : null, false, [.. Enumerable.Repeat("personal", accounts)], roots);

        var finding = UserFoldersCollector.Findings(Report(od, null, BackedUp))[0];

        Assert.Contains("Desktop, Documents, Pictures live in the OneDrive folder (30 item(s)", finding, StringComparison.Ordinal);
        Assert.Contains(state, finding, StringComparison.Ordinal);
        Assert.Contains(fix, finding, StringComparison.Ordinal);
        Assert.Contains("Restore Default", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void OneDriveSetUpButNotRunningIsSaid()
    {
        var finding = Assert.Single(UserFoldersCollector.Findings(Report(Working with { Running = false }, null, BackedUp)));
        Assert.Contains("isn't running", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderPointingNowhereIsExplained()
    {
        var finding = Assert.Single(UserFoldersCollector.Findings(Report(Working, null, [.. BackedUp, F("Videos", @"E:\Videos", exists: false)])));
        Assert.Contains("location is not available", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void FilesLeftInTheOldLocalFolderAreFound()
    {
        var finding = Assert.Single(UserFoldersCollector.Findings(Report(Working, [new LeftoverFolder("Documents", @"C:\Users\alex\Documents", 5)], BackedUp)));

        Assert.Contains("still holds 5 item(s)", finding, StringComparison.Ordinal);
        Assert.Contains("aren't backed up", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void NamesMainFoldersOneDriveLeavesOut()
    {
        var finding = Assert.Single(UserFoldersCollector.Findings(Report(Working, null, F("Desktop", @"C:\Users\alex\OneDrive\Desktop"), F("Documents", @"C:\Users\alex\Documents"), F("Pictures", @"C:\Users\alex\Pictures"))));
        Assert.Contains("but not Documents, Pictures", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutOneDriveAtAllLocalFoldersAreFine()
    {
        var none = new OneDriveState(false, null, false, [], 0);
        Assert.Empty(UserFoldersCollector.Findings(Report(none, null, F("Desktop", @"C:\Users\alex\Desktop"), F("Documents", @"C:\Users\alex\Documents"))));
    }
}
