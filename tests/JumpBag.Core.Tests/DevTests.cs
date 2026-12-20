using JumpBag.Core.Developer;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>PATH editing rules, tool resolution, findings, and the dev pack's plans. The real PATH is never written.</summary>
public sealed class DevTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-dev-tests", Guid.NewGuid().ToString("N"));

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

    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    [Fact]
    public void ComparesEntriesTheWayWindowsResolvesThem()
    {
        Assert.Equal(PathVariable.Normalize(@"C:\Windows\system32"), PathVariable.Normalize(@"c:\WINDOWS\System32\"));
        Assert.Equal(PathVariable.Normalize(@"%SystemRoot%\System32"), PathVariable.Normalize(Windows + @"\System32"));
        Assert.Equal(PathVariable.Normalize("\"C:/Tools/bin/\""), PathVariable.Normalize(@"C:\Tools\bin"));
    }

    [Fact]
    public void DedupeKeepsTheFirstSpellingAndDropsWhatTheMachinePathHas()
    {
        var (kept, removed) = PathVariable.Dedupe([@"C:\Tools", @"%SystemRoot%\system32", @"c:\tools\", @"C:\Other"], [Windows + @"\System32"]);

        Assert.Equal([@"C:\Tools", @"C:\Other"], kept);
        Assert.Equal([@"%SystemRoot%\system32", @"c:\tools\"], removed);
    }

    [Fact]
    public void DedupeKeepsVariablesUnexpanded()
    {
        var edited = PathVariableCommand.Edit("machine", "Dedupe", @"%SystemRoot%\system32;%SystemRoot%;C:\WINDOWS\system32", null, "end");

        Assert.Equal(@"%SystemRoot%\system32;%SystemRoot%", edited);
    }

    [Fact]
    public void WindowsFoldersAreNeverRemovedOnlyTheirRepeats()
    {
        var raw = Windows + @"\system32;C:\Tools;" + Windows.ToUpperInvariant() + @"\SYSTEM32";

        Assert.Equal(Windows + @"\system32;C:\Tools", PathVariableCommand.Edit("machine", "Remove", raw, Windows + @"\System32", "end"));
        var error = Assert.Throws<InvalidOperationException>(() => PathVariableCommand.Edit("machine", "Remove", Windows + @"\system32;C:\Tools", Windows + @"\system32", "end"));
        Assert.Contains("Windows needs it", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RemovesEveryCopyOfAnOrdinaryFolder()
    {
        Assert.Equal(@"C:\A;C:\B", PathVariableCommand.Edit("user", "Remove", @"C:\Old;C:\A;c:\old\;C:\B", @"C:\Old", "end"));
        Assert.Throws<InvalidOperationException>(() => PathVariableCommand.Edit("user", "Remove", @"C:\A", @"C:\Missing", "end"));
    }

    [Fact]
    public void AddingMovesAnExistingEntryAndRefusesMissingFolders()
    {
        Directory.CreateDirectory(scratch);

        Assert.Equal($@"{scratch};C:\A;C:\B", PathVariableCommand.Edit("user", "Add", $@"C:\A;{scratch}\;C:\B", scratch, "start"));
        Assert.Equal($@"C:\A;{scratch}", PathVariableCommand.Edit("user", "Add", @"C:\A", scratch, "end"));
        Assert.Throws<InvalidOperationException>(() => PathVariableCommand.Edit("user", "Add", @"C:\A", Path.Combine(scratch, "nope"), "end"));
        Assert.Throws<InvalidOperationException>(() => PathVariableCommand.Edit("user", "Add", @"C:\A", @"C:\A;C:\B", "end"));
    }

    [Fact]
    public void TestModeSaysWhetherAnythingIsLeftToDo()
    {
        Assert.True(PathVariableCommand.Done("machine", "Dedupe", @"C:\A;C:\B", null, "end"));
        Assert.False(PathVariableCommand.Done("machine", "Dedupe", @"C:\A;c:\a", null, "end"));
        Assert.True(PathVariableCommand.Done("user", "Remove", @"C:\A", @"C:\Gone", "end"));
        Assert.False(PathVariableCommand.Done("user", "Remove", @"C:\A;C:\Gone", @"C:\Gone", "end"));
    }

    [Fact]
    public void FindsRepeatsAcrossBothPaths()
    {
        var entries = DevEnvironmentCollector.Entries([Windows + @"\system32", Windows.ToUpperInvariant() + @"\SYSTEM32"], [Windows + @"\System32\", @"C:\No\Such\Folder"]);

        Assert.Null(entries[0].DuplicateOf);
        Assert.Equal("machine", entries[1].DuplicateOf);
        Assert.Equal("machine", entries[2].DuplicateOf);
        Assert.False(entries[3].Exists);
    }

    [Fact]
    public void ResolvesToolsInPathOrderAndSpotsTheStorePlaceholder()
    {
        var realPython = Directory.CreateDirectory(Path.Combine(scratch, "Python312")).FullName;
        var store = Directory.CreateDirectory(Path.Combine(scratch, "Microsoft", "WindowsApps")).FullName;
        File.WriteAllText(Path.Combine(realPython, "python.exe"), "not really");
        File.WriteAllText(Path.Combine(store, "python.exe"), "");
        File.WriteAllText(Path.Combine(store, "python3.exe"), "");

        var tools = DevEnvironmentCollector.Tools(DevEnvironmentCollector.Entries([], [realPython, store]));

        var python = tools.Single(t => t.Name == "python");
        Assert.Equal(Path.Combine(realPython, "python.exe"), python.Path);
        Assert.False(python.StoreStub);
        Assert.Single(python.Hidden);
        var python3 = tools.Single(t => t.Name == "python3");
        Assert.True(python3.StoreStub);
        Assert.Equal("Microsoft Store", python3.InstalledBy);

        // Python's install manager is a real app behind the same zero-byte file.
        Directory.CreateDirectory(Path.Combine(store, "PythonSoftwareFoundation.PythonManager_qbz5n2kfra8p0"));
        Assert.False(DevEnvironmentCollector.IsStoreStub(Path.Combine(store, "python3.exe")));
    }

    [Fact]
    public void ExplainsThePython3PlaceholderAndNamesTheRealPython()
    {
        var report = new DevEnvironmentReport
        {
            Tools =
            [
                new("python", @"C:\Py\python.exe", "3.12.10", null),
                new("python3", @"C:\Users\u\AppData\Local\Microsoft\WindowsApps\python3.exe", null, "Microsoft Store") { StoreStub = true },
            ],
            LongPathsEnabled = true,
        };

        var finding = Assert.Single(DevEnvironmentCollector.Findings(report));
        Assert.Contains("opens the Store instead of Python; your real Python is C:\\Py\\python.exe", finding, StringComparison.Ordinal);
        Assert.Contains("App execution aliases", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void LeavesFoldersInstallersCreateLaterAlone()
    {
        Assert.True(DevEnvironmentCollector.CreatedOnDemand(@"%USERPROFILE%\.dotnet\tools"));
        Assert.True(DevEnvironmentCollector.CreatedOnDemand(@"C:\Users\u\go\bin\"));
        Assert.False(DevEnvironmentCollector.CreatedOnDemand(@"C:\Program Files\OldApp\bin"));

        var report = new DevEnvironmentReport { Path = [new("user", @"%USERPROFILE%\.dotnet\tools", false), new("user", @"C:\Gone\bin", false)], LongPathsEnabled = true };
        var finding = Assert.Single(DevEnvironmentCollector.Findings(report));
        Assert.Contains(@"C:\Gone\bin (user)", finding, StringComparison.Ordinal);
        Assert.DoesNotContain(".dotnet", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void WarnsWhenAToolkitIsNewerThanTheDriver()
    {
        var report = new DevEnvironmentReport { Gpu = new GpuInfo { Driver = "531.0", CudaSupported = "12.1", CudaToolkits = ["v11.8", "v12.4"], WslCudaLibrary = true }, LongPathsEnabled = true };

        var finding = Assert.Single(DevEnvironmentCollector.Findings(report));
        Assert.StartsWith("CUDA toolkit v12.4 is newer than the driver supports", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsThisMachineWithoutChangingIt()
    {
        var userBefore = PathVariable.Raw("user");
        var report = DevEnvironmentCollector.Collect();

        Assert.NotEmpty(report.Path);
        Assert.Equal(userBefore, PathVariable.Raw("user"));
        Assert.All(report.Tools, t => Assert.True(File.Exists(t.Path)));
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    [Fact]
    public void TheCmdletAnswersTestModeInsideTheLockedDownSession()
    {
        var action = ActionCatalog.Load(Packs()).Find("dev.path.remove")!;
        using var session = new ScriptSession();

        var output = session.Invoke(Path.Combine(action.ActionsDirectory, "dev.ps1"), "TestUserRemoved", new Dictionary<string, object?> { ["entry"] = @"C:\JumpBag\Test\Never\On\Path" }, action.Manifest.Commands);

        Assert.Equal(true, output.Last());
    }

    [Theory]
    [InlineData("dev.path.dedupe", "")]
    [InlineData("dev.path.dedupe-machine", "")]
    [InlineData("dev.path.remove", @"entry=C:\Old\bin")]
    [InlineData("dev.path.remove-machine", @"entry=C:\Old\bin")]
    [InlineData("dev.path.add", @"entry=C:\Tools;position=start")]
    [InlineData("dev.long-paths.enable", "")]
    [InlineData("dev.developer-mode.enable", "")]
    public void EveryActionPlansCleanly(string actionId, string raw)
    {
        var parameters = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var plan = engine.Plan(actionId, parameters);

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
    }
}
