using JumpBag.Core.Insight;
using JumpBag.Core.Safety;

namespace JumpBag.Core.Tests;

/// <summary>The disk drill-down's labels and hotspots, on a made-up profile in a scratch folder.</summary>
public sealed class FolderUsageTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-folder-tests", Guid.NewGuid().ToString("N"));
    private readonly string profile;
    private readonly AppIndex apps;
    private readonly FolderKinds kinds;

    public FolderUsageTests()
    {
        profile = Path.Combine(scratch, "Users", "Tester");
        Directory.CreateDirectory(profile);
        apps = new AppIndex
        {
            Families = new(StringComparer.OrdinalIgnoreCase) { "Contoso.Notes_abc123" },
            Names = [(AppIndex.Key("Discord"), "Discord")],
            InUse = [(Path.Combine(profile, @"AppData\Roaming\npm"), "In use: it's on PATH")],
        };
        kinds = new FolderKinds(profile, apps);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Make(string relative, int bytes = 0, string? file = null)
    {
        var folder = Path.Combine(profile, relative);
        Directory.CreateDirectory(folder);
        if (file is not null)
            File.WriteAllBytes(Path.Combine(folder, file), new byte[bytes]);
        return folder;
    }

    [Fact]
    public void AppDataIsTheAppsWhenAnAppMatchesAndALeftoverOtherwise()
    {
        var discord = kinds.KindOf(Make(@"AppData\Roaming\discord\Local Storage"));
        Assert.Equal("app", discord.Label);
        Assert.Null(discord.Leftover);
        Assert.Contains("Discord", discord.Detail);

        Assert.Null(kinds.KindOf(Make(@"AppData\Roaming\npm\node_modules")).Leftover); // on PATH: in use
        Assert.Equal("app", kinds.KindOf(Make(@"AppData\Roaming\npm\node_modules")).Label); // an app's, not rebuildable

        var gone = kinds.KindOf(Make(@"AppData\Local\OldTool"));
        Assert.Equal(("app", FolderStop.FromAbove), (gone.Label, gone.Stop));
        Assert.NotNull(gone.Leftover);
    }

    [Fact]
    public void StorePackagesAreInstalledOnlyWhenRegistered()
    {
        Assert.Null(kinds.KindOf(Make(@"AppData\Local\Packages\Contoso.Notes_abc123")).Leftover);
        Assert.StartsWith("no Store app", kinds.KindOf(Make(@"AppData\Local\Packages\Fabrikam.Gone_xyz789")).Leftover);
    }

    [Fact]
    public void YourFilesAreYoursUnlessABuildToolRebuildsThem()
    {
        Assert.Equal("personal", kinds.KindOf(Make(@"Documents\photos")).Label);
        Assert.Equal("Your files.", kinds.KindOf(Make(@"Documents\photos")).Detail);

        Make(@"code\web", 1, "package.json");
        Assert.Equal(("rebuildable", FolderStop.Always), (kinds.KindOf(Make(@"code\web\node_modules")).Label, kinds.KindOf(Make(@"code\web\node_modules")).Stop));
        Assert.Equal("rebuildable", kinds.KindOf(Make(@"code\web\node_modules\left-pad\lib")).Label); // inside stays rebuildable
        Assert.Equal("repo", kinds.KindOf(Make(@"code\web\.git\objects")).Label);

        // Without package.json, npm install has no list to put them back from.
        Assert.Equal("personal", kinds.KindOf(Make(@"code\old\node_modules")).Label);

        Assert.Equal("personal", kinds.KindOf(Make(@"code\py\venv")).Label); // not a virtual environment without pyvenv.cfg
        Make(@"code\py\venv", 1, "pyvenv.cfg");
        Assert.Equal("rebuildable", kinds.KindOf(Path.Combine(profile, @"code\py\venv")).Label);

        Assert.Equal("personal", kinds.KindOf(Make(@"code\rs\target")).Label);
        Make(@"code\rs", 1, "Cargo.toml");
        Assert.Equal("rebuildable", kinds.KindOf(Path.Combine(profile, @"code\rs\target")).Label);

        // A "build" folder beside a build file can also hold a project's own scripts: only what a build leaves in it tells.
        Make(@"code\cpp", 1, "CMakeLists.txt");
        Make(@"code\cpp\build", 1, "package.cmake");
        Assert.Equal("personal", kinds.KindOf(Path.Combine(profile, @"code\cpp\build")).Label);
        Make(@"code\cpp\build", 1, "CMakeCache.txt");
        Assert.Equal("rebuildable", kinds.KindOf(Path.Combine(profile, @"code\cpp\build")).Label);
        Make(@"code\java", 1, "build.gradle.kts");
        Make(@"code\java\build", 1, "release.sh");
        Assert.Equal("personal", kinds.KindOf(Path.Combine(profile, @"code\java\build")).Label);
        Make(@"code\java\build\classes");
        Assert.Equal("rebuildable", kinds.KindOf(Path.Combine(profile, @"code\java\build")).Label);
    }

    [Fact]
    public void CachesAreKnownByCatalogAndByChromiumsNames()
    {
        // The catalog's folders are found when the labels are made, as at the start of every scan.
        var folder = Make(@"AppData\Local\Google\Chrome\User Data\Profile 1\Cache");
        var chrome = new FolderKinds(profile, apps).KindOf(folder);
        Assert.Equal("cache", chrome.Label);
        Assert.Contains("app=chrome", chrome.Detail);

        Assert.Equal("cache", kinds.KindOf(Make(@"AppData\Roaming\SomeElectronApp\GPUCache")).Label);
        Assert.Equal("app", kinds.KindOf(Make(@"AppData\Roaming\SomeElectronApp\Local Storage")).Label);

        // "Cache" and "ShaderCache" are common names. They're a web cache only beside Chromium's own folders.
        Assert.Equal("cache", kinds.KindOf(Make(@"AppData\Roaming\SomeElectronApp\Cache")).Label);
        var guess = kinds.KindOf(Make(@"AppData\Roaming\Contoso Mail\Cache"));
        Assert.Equal("app", guess.Label);
        Assert.Contains("by its name", guess.Detail, StringComparison.Ordinal);
        Assert.NotNull(Hazards.Delete(Path.Combine(profile, @"AppData\Roaming\Contoso Mail\Cache"), kinds));
        Assert.Equal("cache", kinds.KindOf(Make(@"AppData\Local\Temp\x")).Label);
        var redirected = new FolderKinds(profile, apps, temp: Path.Combine(scratch, "elsewhere") + @"\");
        Assert.Equal("cache", redirected.KindOf(Make(@"AppData\Local\Temp\x")).Label);
        Assert.Equal("cache", redirected.KindOf(Path.Combine(scratch, @"elsewhere\y")).Label);
        Assert.Contains("cache=npm", kinds.KindOf(Make(@"AppData\Local\npm-cache")).Detail);
    }

    [Fact]
    public void EveryCatalogCacheIsUnderTheProfile()
    {
        foreach (var cache in FolderKinds.Catalog)
        {
            Assert.NotEmpty(cache.Paths);
            Assert.All(cache.Paths, p => Assert.Matches(@"^%(LOCALAPPDATA|APPDATA|USERPROFILE)%\\.+", p));
        }

        Assert.Equal(FolderKinds.Catalog.Count, FolderKinds.Catalog.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public void WindowsAndOtherAccountsAreNotBrokenDown()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Equal(("windows", FolderStop.Always), (kinds.KindOf(Path.Combine(windows, @"System32\drivers")).Label, kinds.KindOf(windows).Stop));
        Assert.Equal("cache", kinds.KindOf(Path.Combine(windows, "Temp")).Label);
        Assert.Equal("windows", kinds.KindOf(Path.Combine(Path.GetPathRoot(windows)!, "pagefile.sys")).Label);
        Assert.Equal("windows", kinds.KindOf(Path.Combine(Path.GetPathRoot(windows)!, "System Volume Information")).Label);
        Assert.Equal("other-account", kinds.KindOf(Path.Combine(scratch, @"Users\Someone\Documents")).Label);
        Assert.Equal("personal", kinds.KindOf(Path.Combine(scratch, @"Users\Public\Videos")).Label);
    }

    [Fact]
    public void HotspotsAreWhereTheSpaceSits()
    {
        const int MB = 1 << 20;
        var data = Make(@"Documents\data");
        Make(@"Documents\data\videos", 5 * MB, "a.mp4");
        Make(@"Documents\data\videos", 3 * MB, "b.mp4");
        Make(@"Documents\data\web\node_modules\big", 4 * MB, "x.bin");
        Make(@"Documents\data\web", 1, "package.json");
        Make(@"Documents\data\web", 10, "package.json");
        Make(@"Documents\data\small", 10_000, "c.txt");
        var hidden = Path.Combine(data, "stash.bin");
        File.WriteAllBytes(hidden, new byte[2 * MB]);
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var report = FolderUsageCollector.Collect(data, 30, 10, kinds);

        Assert.False(report.Partial, string.Join(" ", report.Notes));
        Assert.Equal(14L * MB + 10_010, report.Bytes);
        var videos = Assert.Single(report.Hotspots, h => h.Path.EndsWith("videos", StringComparison.Ordinal));
        Assert.Equal(("files", 8L * MB), (videos.Breakdown, videos.Bytes));
        var modules = Assert.Single(report.Hotspots, h => h.Path.EndsWith("node_modules", StringComparison.Ordinal));
        Assert.Equal(("none", "rebuildable"), (modules.Breakdown, modules.Label));
        var rest = Assert.Single(report.Hotspots, h => h.Path == data);
        Assert.True(rest.Rest);
        Assert.Equal(2L * MB + 10_000, rest.Bytes);
        Assert.DoesNotContain(report.Hotspots, h => h.Path.EndsWith("big", StringComparison.Ordinal)); // inside node_modules

        var stash = Assert.Single(report.LargestFiles, f => f.Path == hidden);
        Assert.Contains("hidden", stash.Flags!);
    }

    [Fact]
    public void APathInsideAFolderNotBrokenDownGetsThatFoldersTotal()
    {
        Make(@"code\web\node_modules\pkg\lib", 1000, "index.js");
        Make(@"code\web", 1, "package.json");

        var report = FolderUsageCollector.Collect(Path.Combine(profile, @"code\web\node_modules\pkg"), 30, 5, kinds);

        Assert.Equal(Path.Combine(profile, @"code\web\node_modules"), report.Path);
        Assert.NotNull(report.NotBrokenDown);
        Assert.Equal(1000, report.Bytes);
        Assert.Contains(report.Notes, n => n.Contains("isn't broken down", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAppsFolderIsOneTotalFromAboveButBrokenDownWhenAskedFor()
    {
        const int MB = 1 << 20;
        Make(@"AppData\Roaming\SomeElectronApp\Cache", 2 * MB, "data_1");
        Make(@"AppData\Roaming\SomeElectronApp\Code Cache");
        Make(@"AppData\Roaming\SomeElectronApp\blobs", 3 * MB, "blob");

        var above = FolderUsageCollector.Collect(Path.Combine(profile, @"AppData\Roaming"), 30, 5, kinds);
        var app = Assert.Single(above.Hotspots, h => h.Path.EndsWith("SomeElectronApp", StringComparison.Ordinal));
        Assert.Equal("none", app.Breakdown);
        Assert.Equal("cache", Assert.Single(app.Inside!).Category);

        var direct = FolderUsageCollector.Collect(Path.Combine(profile, @"AppData\Roaming\SomeElectronApp"), 30, 5, kinds);
        Assert.Contains(direct.Hotspots, h => h.Path.EndsWith("blobs", StringComparison.Ordinal) && h.Label == "app");
        Assert.Contains(direct.Hotspots, h => h.Path.EndsWith("Cache", StringComparison.Ordinal) && h.Label == "cache");
    }
}

/// <summary>Deleting is a hazard unless it's a cache or rebuildable: the same labels as the drill-down, for actions and exec alike.</summary>
public sealed class DeleteHazardTests
{
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    [Theory]
    [InlineData(@"Documents\taxes.pdf", "personal-data")]
    [InlineData(@"AppData\Roaming\Microsoft\Word", "app-data")]
    [InlineData(@"AppData\Local\Temp\setup.log", null)]
    [InlineData(@".nuget\packages\newtonsoft.json", null)]
    public void InTheProfile(string relative, string? kind) =>
        Assert.Equal(kind, Hazards.Delete(Path.Combine(Profile, relative))?.Kind);

    [Fact]
    public void WindowsAndDrivesAreSystemFiles()
    {
        Assert.Equal("system-files", Hazards.Delete(Path.Combine(Windows, @"WinSxS\Backup"))?.Kind);
        Assert.Null(Hazards.Delete(Path.Combine(Windows, @"Temp\x.tmp")));
        Assert.Equal("system-files", Hazards.Delete(Path.GetPathRoot(Windows)!)?.Kind);
        Assert.Equal("system-files", Hazards.Delete(Path.Combine(Path.GetPathRoot(Windows)!, "hiberfil.sys"))?.Kind);
    }

    [Fact]
    public void RebuildableFoldersAreNotHazards()
    {
        var project = Path.Combine(Path.GetTempPath(), "agent-delete-tests", Guid.NewGuid().ToString("N"), "app");
        Directory.CreateDirectory(project);
        try
        {
            // Under %TEMP% everything is a cache, so the project goes in a made-up profile.
            var kinds = new FolderKinds(Path.Combine(Path.GetDirectoryName(project)!, "Users", "Tester"), new AppIndex { Families = [], Names = [], InUse = [] });
            File.WriteAllText(Path.Combine(project, "package.json"), "{}");
            Assert.Null(Hazards.Delete(Path.Combine(project, "node_modules"), kinds));
            Assert.Equal("personal-data", Hazards.Delete(Path.Combine(project, ".git"), kinds)?.Kind);
            Assert.Equal("personal-data", Hazards.Delete(Path.Combine(project, "src"), kinds)?.Kind);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(project)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("powershell.exe", new[] { "-Command", @"Remove-Item -Recurse -Force $env:USERPROFILE\Documents\old" }, "personal-data")]
    [InlineData("powershell.exe", new[] { "-Command", @"rm $env:TEMP\x -Recurse" }, null)]
    [InlineData("powershell.exe", new[] { "-Command", @"Remove-Item -Path C:\Windows\Logs -Recurse" }, "system-files")]
    [InlineData("powershell.exe", new[] { "-Command", @"Remove-Item $env:TEMP\* -Include *.log" }, null)]
    [InlineData("powershell.exe", new[] { "-Command", @"Remove-Item $env:TEMP\foo -Recurse -Force -ErrorAction SilentlyContinue -ev oops" }, null)]
    [InlineData("powershell.exe", new[] { "-Command", @"Remove-Item -ErrorAction:Stop $env:USERPROFILE\Documents\old" }, "personal-data")]
    // Remove-Item gets its paths from the pipeline: what Get-ChildItem or Get-Item lists is what's deleted.
    [InlineData("powershell.exe", new[] { "-Command", @"Get-ChildItem $env:USERPROFILE\Documents -Recurse | Remove-Item -Recurse -Force" }, "personal-data")]
    [InlineData("powershell.exe", new[] { "-Command", @"gci -Path C:\Windows\Logs -Filter *.log | Where-Object Length -gt 1MB | ri -Force" }, "system-files")]
    [InlineData("powershell.exe", new[] { "-Command", @"dir $env:USERPROFILE\Documents | ForEach-Object { Remove-Item $_.FullName }" }, "personal-data")]
    [InlineData("powershell.exe", new[] { "-Command", @"Get-ChildItem -Depth 2 $env:USERPROFILE\Documents *.txt | Remove-Item" }, "personal-data")]
    [InlineData("powershell.exe", new[] { "-Command", @"Get-ChildItem $env:TEMP -Recurse | Remove-Item -Recurse -Force" }, null)]
    [InlineData("powershell.exe", new[] { "-Command", @"Get-ChildItem $env:USERPROFILE\Documents | ForEach-Object { Remove-Item $env:TEMP\x }" }, null)] // deletes something else
    [InlineData("powershell.exe", new[] { "-Command", @"Get-ChildItem $env:USERPROFILE\Documents | Measure-Object" }, null)] // only lists
    [InlineData("cmd.exe", new[] { "/c", @"rd /s /q %USERPROFILE%\Pictures" }, "personal-data")]
    [InlineData("cmd.exe", new[] { "/c", @"del /f /q %TEMP%\*.tmp" }, null)]
    public void ExecDeletionsAreLabeledTheSameWay(string program, string[] arguments, string? kind)
    {
        var found = JumpBag.Engine.Session.ExecRunner.FindHazards(program, arguments);
        if (kind is null)
            Assert.Empty(found);
        else
            Assert.Contains(found, h => h.Kind == kind);
    }

    /// <summary>A variable in a path is expanded before the path counts as relative, wherever the command runs.</summary>
    [Fact]
    public void AVariableInACmdPathIsNotARelativePath()
    {
        var pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");

        var found = Assert.Single(JumpBag.Engine.Session.ExecRunner.FindHazards("cmd.exe", ["/c", @"rd /s /q %USERPROFILE%\Pictures"], AppContext.BaseDirectory));

        Assert.EndsWith(": " + pictures, found.What, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// C:\PROGRA~1 is C:\Program Files, and %TEMP% is C:\Users\LONGNA~1\... for an account with a long name. Windows
    /// always makes the first on the system drive; where short names are off, there's nothing to check.
    /// </summary>
    [Fact]
    public void ShortNamesAreTheFoldersTheyStandFor()
    {
        var drive = Path.GetPathRoot(Environment.SystemDirectory)!;
        if (!Directory.Exists(Path.Combine(drive, "PROGRA~1")))
            return;

        foreach (var rest in new[] { "", @"\not-there\x", @"\*", @"\*.txt", @"\a?b\c" })
        {
            Assert.Equal("system-files", Hazards.Path(Path.Combine(drive, "PROGRA~1" + rest))?.Kind);
            Assert.EndsWith(@"\Program Files" + rest, Hazards.Delete(Path.Combine(drive, "PROGRA~1" + rest))?.What, StringComparison.Ordinal);
        }
    }
}
