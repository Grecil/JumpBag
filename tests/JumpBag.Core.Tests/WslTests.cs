using JumpBag.Core.Virtualization;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>.wslconfig parsing and editing, the WSL error table, findings, and the guarded wsl.exe arguments.</summary>
public class WslTests
{
    private const string Sample = "# my settings\r\n[wsl2]\r\nmemory=4GB  # half\r\nprocessors=2\r\n\r\n[experimental]\r\nautoMemoryReclaim=gradual\r\n";

    [Fact]
    public void ParsesSectionsKeysAndComments()
    {
        var entries = WslConfigFile.Parse(Sample);

        Assert.Equal(3, entries.Count);
        Assert.Equal(("wsl2", "memory", "4GB", 3), (entries[0].Section, entries[0].Key, entries[0].Value, entries[0].Line));
        Assert.Equal("gradual", WslConfigFile.Get(Sample, "experimental", "autoMemoryReclaim"));
        Assert.Null(WslConfigFile.Get(Sample, "wsl2", "swap"));
    }

    [Fact]
    public void ReplacesAValueAndKeepsEverythingElse()
    {
        var updated = WslConfigFile.Set(Sample, "wsl2", "memory", "8GB");

        Assert.Equal(Sample.Replace("memory=4GB  # half", "memory=8GB", StringComparison.Ordinal), updated);
    }

    [Fact]
    public void AddsToTheEndOfItsSectionOrAddsTheSection()
    {
        var withSwap = WslConfigFile.Set(Sample, "wsl2", "swap", "0");
        Assert.Contains("processors=2\r\nswap=0\r\n\r\n[experimental]", withSwap, StringComparison.Ordinal);

        var withGeneral = WslConfigFile.Set(Sample, "general", "instanceIdleTimeout", "-1");
        Assert.EndsWith("autoMemoryReclaim=gradual\r\n\r\n[general]\r\ninstanceIdleTimeout=-1\r\n", withGeneral, StringComparison.Ordinal);

        Assert.Equal("[wsl2]" + Environment.NewLine + "memory=6GB" + Environment.NewLine, WslConfigFile.Set("", "wsl2", "memory", "6GB"));
    }

    [Fact]
    public void RemovesASettingAndItsDuplicates()
    {
        var doubled = "[wsl2]\nmemory=4GB\nswap=0\nMemory=6GB\n";

        Assert.Equal("[wsl2]\nmemory=8GB\nswap=0\n", WslConfigFile.Set(doubled, "wsl2", "memory", "8GB"));
        Assert.Equal("[wsl2]\nswap=0\n", WslConfigFile.Set(doubled, "wsl2", "memory", null));
        Assert.Equal(doubled, WslConfigFile.Set(doubled, "wsl2", "processors", null));
    }

    [Fact]
    public void TheFirstOfTwoSameKeysCounts() =>
        Assert.Equal("4GB", WslConfigFile.Settings("[wsl2]\nmemory=4GB\nmemory=8GB\n")["wsl2.memory"]);

    [Fact]
    public void TheFirstOfTwoValuesCountsAlsoInARepeatedSection()
    {
        // WSL keeps the first value it reads for a key, and warns about the others.
        const string twice = "[wsl2]\nmemory=4GB\n[experimental]\nsparseVhd=true\n[WSL2]\nmemory=16GB\nswap=0\n";

        Assert.Equal("4GB", WslConfigFile.Get(twice, "wsl2", "memory"));
        Assert.Contains(WslConfigFile.Problems(twice), p => p.Contains("memory is set 2 times", StringComparison.Ordinal) && p.Contains("uses the first one (line 2)", StringComparison.Ordinal));

        Assert.Equal("[wsl2]\nmemory=8GB\n[experimental]\nsparseVhd=true\n[WSL2]\nswap=0\n", WslConfigFile.Set(twice, "wsl2", "memory", "8GB"));
        Assert.Equal("[wsl2]\n[experimental]\nsparseVhd=true\n[WSL2]\nswap=0\n", WslConfigFile.Set(twice, "wsl2", "memory", null));
        Assert.Equal(twice.Replace("swap=0", "swap=2GB", StringComparison.Ordinal), WslConfigFile.Set(twice, "wsl2", "swap", "2GB")); // only in the second
    }

    [Fact]
    public void FindsWhatWslWouldSilentlyIgnore()
    {
        var problems = WslConfigFile.Problems("[wsl2]\nmemroy=4GB\nsparseVhd=true\nmemory=lots\nlocalhostForwarding=yes\n[experimental]\nautoMemoryReclaim=sometimes\n");

        Assert.Contains(problems, p => p.Contains("doesn't know 'memroy'", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("sparseVhd belongs under [experimental]", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("memory takes a size", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("localhostForwarding takes true or false", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("autoMemoryReclaim takes disabled, gradual, dropCache", StringComparison.Ordinal));
        Assert.Empty(WslConfigFile.Problems(Sample));
    }

    [Theory]
    [InlineData("8GB", 8L * 1024 * 1024 * 1024)]
    [InlineData("512MB", 512L * 1024 * 1024)]
    [InlineData("1.5GB", 1536L * 1024 * 1024)]
    [InlineData("lots", null)]
    public void ReadsSizes(string value, long? bytes) => Assert.Equal(bytes, WslConfigFile.Bytes(value));

    [Fact]
    public void TellsTheTwoRequiredFeatureErrorsApart()
    {
        var feature = Assert.Single(WslErrors.Match("WslRegisterDistribution failed with error: 0x80370114\nError: 0x80370114 The operation could not be started because a required feature is not installed."));
        Assert.Equal("0x80370114", feature.Code);
        Assert.Contains(feature.Causes, c => c.Contains("vmcompute.exe", StringComparison.Ordinal));

        var firmware = Assert.Single(WslErrors.Match("Error: 0x80370102 The virtual machine could not be started because a required feature is not installed."));
        Assert.Equal("0x80370102", firmware.Code);
    }

    [Theory]
    [InlineData("Error code: Wsl/Service/CreateInstance/MountVhd/ERROR_FILE_NOT_FOUND", "MountVhd/ERROR_FILE_NOT_FOUND")]
    [InlineData("Failed to attach disk 'C:\\wsl\\ext4.vhdx' to WSL2: The system cannot find the file specified.\nError code: Wsl/Service/CreateInstance/MountDisk/HCS/ERROR_FILE_NOT_FOUND", "MountVhd/ERROR_FILE_NOT_FOUND")]
    [InlineData("Wsl/Service/CreateInstance/MountVhd/HCS/ERROR_SHARING_VIOLATION", "MountVhd/ERROR_SHARING_VIOLATION")]
    [InlineData("Catastrophic failure Error code: Wsl/Service/E_UNEXPECTED", "0x8000ffff")]
    [InlineData("WslRegisterDistribution failed with error: 0x8007019e", "0x8007019e")]
    [InlineData("WSL 2 requires an update to its kernel component.", "0x800701bc")]
    public void MatchesKnownErrors(string text, string code) => Assert.Contains(WslErrors.Match(text), e => e.Code == code);

    [Fact]
    public void SaysNothingForUnknownOrEmptyErrors()
    {
        Assert.Empty(WslErrors.Match("something else entirely"));
        Assert.Empty(WslErrors.Match(null));
    }

    [Fact]
    public void DecodesExploitProtectionOverrides()
    {
        var cfgOff = new byte[16];
        cfgOff[5] = 0x2;
        Assert.Equal("Control Flow Guard forced off", WslCollector.ExploitOverrides(cfgOff));

        var cfgOnAndMore = new byte[16];
        cfgOnAndMore[5] = 0x1;
        cfgOnAndMore[1] = 0x10;
        Assert.Equal("Control Flow Guard forced on, other settings overridden", WslCollector.ExploitOverrides(cfgOnAndMore));

        Assert.Null(WslCollector.ExploitOverrides(new byte[16]));
        Assert.Null(WslCollector.ExploitOverrides(null));
    }

    private static WslReport Report(VirtualizationInfo? virtualization = null, WslInfo? wsl = null, List<VmApp>? apps = null) => new()
    {
        Virtualization = virtualization ?? new VirtualizationInfo
        {
            FirmwareEnabled = true,
            HypervisorRunning = true,
            Features = [new("VirtualMachinePlatform", "", "on"), new("Microsoft-Hyper-V-All", "", "off"), new("HypervisorPlatform", "", "off")],
        },
        Wsl = wsl ?? new WslInfo { Kind = "store", Distros = [new("Ubuntu", 2, true, "installed", @"C:\wsl\Ubuntu", 5, false)], DefaultDistro = "Ubuntu" },
        VmApps = apps ?? [],
        SystemDriveFreeGb = 100,
    };

    [Fact]
    public void AHealthySetupHasNoFindings() => Assert.Empty(WslCollector.Problems(Report()).Concat(WslCollector.Findings(Report())));

    [Fact]
    public void ExplainsFirmwareVirtualizationOff()
    {
        var report = Report(virtualization: new VirtualizationInfo { FirmwareEnabled = false, HypervisorRunning = false, Features = [new("VirtualMachinePlatform", "", "on")] });

        Assert.StartsWith("Virtualization is turned off in the firmware", Assert.Single(WslCollector.Problems(report)), StringComparison.Ordinal);
        Assert.Contains(WslCollector.Relate(Assert.Single(WslErrors.Match("0x80370102")), report), f => f == "Firmware virtualization: OFF.");
    }

    [Theory]
    [InlineData("off")]
    [InlineData("on")] // the feature alone isn't a use
    public void FirmwareVirtualizationOffIsNoProblemWhenNothingUsesIt(string platform)
    {
        var report = Report(virtualization: new VirtualizationInfo { FirmwareEnabled = false, HypervisorRunning = false, Features = [new("VirtualMachinePlatform", "", platform)] }, wsl: new WslInfo { Kind = "not installed" });

        Assert.Empty(WslCollector.Problems(report));
        Assert.Contains(WslCollector.Findings(report), f => f.StartsWith("Virtualization is turned off in the firmware", StringComparison.Ordinal));
    }

    [Fact]
    public void AHypervisorTurnedOffAtBootOrADisabledServiceIsAProblem()
    {
        var off = Report(virtualization: new VirtualizationInfo { FirmwareEnabled = true, HypervisorRunning = false, HypervisorLaunchType = "Off", Features = [new("VirtualMachinePlatform", "", "on")] });
        Assert.StartsWith("The boot configuration turns the hypervisor off", Assert.Single(WslCollector.Problems(off)), StringComparison.Ordinal);
        Assert.Empty(WslCollector.Findings(off)); // not also "no hypervisor is running"

        var disabled = Report(wsl: new WslInfo { Kind = "store", ServiceName = "WSLService", Service = new("Stopped", "Disabled") });
        Assert.Equal("The WSL service is disabled (WSLService: stopped, start disabled), so WSL fails with 0x80070422: services.start-type.set name=WSLService start_type=Automatic.", Assert.Single(WslCollector.Problems(disabled)));
    }

    [Theory]
    [InlineData(null, "Service: not found.")]
    [InlineData("WSLService", "Service: WSLService: stopped, start disabled.")]
    public void TheDisabledServiceErrorSaysHowTheServiceIsNow(string? service, string expected)
    {
        var report = Report(wsl: new WslInfo { Kind = "store", ServiceName = service, Service = service is null ? null : new("Stopped", "Disabled") });

        Assert.Contains(expected, WslCollector.Relate(Assert.Single(WslErrors.Match("0x80070422")), report));
    }

    [Fact]
    public void OffersTheFeatureWhenVirtualMachinePlatformIsOff()
    {
        var report = Report(virtualization: new VirtualizationInfo { FirmwareEnabled = true, Features = [new("VirtualMachinePlatform", "", "off")] });

        Assert.Contains(WslCollector.Findings(report), f => f.Contains("wsl.feature.set feature=VirtualMachinePlatform state=on", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsAMissingDiskAndOffersToForgetIt()
    {
        var gone = new WslDistro("Ubuntu-22.04", 2, false, "installed", @"D:\wsl\Ubuntu", null, true) { DiskPath = @"D:\wsl\Ubuntu\ext4.vhdx" };
        var report = Report(wsl: new WslInfo { Kind = "store", Distros = [gone] });

        var finding = Assert.Single(WslCollector.Problems(report));
        Assert.Contains("ERROR_FILE_NOT_FOUND", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("undo puts it back", finding, StringComparison.Ordinal);
        Assert.Contains("wsl.distro.forget name=Ubuntu-22.04", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void PointsOutDockersDistroAsTheDefault()
    {
        var docker = new WslDistro("docker-desktop", 2, true, "installed", @"C:\docker", 0.1, false);
        var report = Report(wsl: new WslInfo { Kind = "store", Distros = [docker], DefaultDistro = "docker-desktop" });

        Assert.Contains(WslCollector.Findings(report), f => f.StartsWith("The only distro is Docker Desktop's internal one", StringComparison.Ordinal));
    }

    [Fact]
    public void NamesTheDistroToMakeTheDefault()
    {
        var docker = new WslDistro("docker-desktop", 2, true, "installed", @"C:\docker", 0.1, false);
        var ubuntu = new WslDistro("Ubuntu", 2, false, "installed", @"C:\u", 4, false);
        var report = Report(wsl: new WslInfo { Kind = "store", Distros = [docker, ubuntu], DefaultDistro = "docker-desktop" });

        Assert.Contains(WslCollector.Findings(report), f => f.EndsWith("wsl.default.set name=Ubuntu.", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsVirtualBoxBesideTheHypervisor()
    {
        var slow = WslCollector.Findings(Report(apps: [new("VirtualBox", "7.1.4")]));
        Assert.Contains(slow, f => f.Contains("green turtle", StringComparison.Ordinal) && f.Contains("HypervisorPlatform state=on", StringComparison.Ordinal));

        var old = WslCollector.Findings(Report(apps: [new("VirtualBox", "5.2.44")]));
        Assert.Contains(old, f => f.Contains("can't run while Windows' hypervisor is on", StringComparison.Ordinal));

        var vmware = WslCollector.Findings(Report(apps: [new("VMware Workstation", "15.5.1")]));
        Assert.Contains(vmware, f => f.Contains("VMware 15.5.5 and later", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsThisMachineWithoutStartingWsl()
    {
        var report = WslCollector.Collect("0x80370114");

        Assert.Equal(WslCollector.FeatureNames.Length, report.Virtualization.Features.Count);
        Assert.All(report.Wsl.Distros, d => Assert.False(string.IsNullOrWhiteSpace(d.Name)));
        Assert.Equal("0x80370114", Assert.Single(report.Error).Code);
    }

    [Theory]
    [InlineData("SetDefault", "Ubuntu-24.04", null, "--set-default Ubuntu-24.04")]
    [InlineData("Move", "Ubuntu", @"D:\WSL\Ubuntu folder", @"--manage Ubuntu --move D:\WSL\Ubuntu folder")]
    [InlineData("Shutdown", null, null, "--shutdown")]
    [InlineData("Running", null, null, "--list --running --quiet")]
    public void BuildsOnlyManagementArguments(string operation, string? distro, string? location, string expected) =>
        Assert.Equal(expected, string.Join(' ', WslManagementCommand.Arguments(operation, distro, location)));

    [Theory]
    [InlineData("Terminate", "-e", null)]
    [InlineData("SetDefault", "Ubuntu bash -c id", null)]
    [InlineData("Unregister", "", null)]
    [InlineData("Move", "Ubuntu", @"..\elsewhere")]
    [InlineData("Move", "Ubuntu", "--exec")]
    public void RefusesArgumentsThatCouldRunCommands(string operation, string distro, string? location) =>
        Assert.Throws<ArgumentException>(() => WslManagementCommand.Arguments(operation, distro, location));
}

/// <summary>The wsl pack through the engine. .wslconfig changes go to a scratch file, never the real one.</summary>
public sealed class WslPackTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-wsl-tests", Guid.NewGuid().ToString("N"));

    public WslPackTests()
    {
        Directory.CreateDirectory(scratch);
        WslConfigWriter.PathOverride = Path.Combine(scratch, ".wslconfig");
    }

    public void Dispose()
    {
        WslConfigWriter.PathOverride = null;
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Packs() => Path.Combine(Repo.Root, "packs");

    private TransactionEngine Engine() =>
        new(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

    [Fact]
    public void ASettingIsWrittenAndUndoneExactly()
    {
        var original = "# keep this comment\n[wsl2]\nlocalhostForwarding=true\n";
        File.WriteAllText(WslConfigWriter.PathOverride!, original);
        var engine = Engine();

        var run = engine.Run("wsl.config.set", new Dictionary<string, string> { ["key"] = "memory", ["value"] = "6GB" }, new RunRequest());

        Assert.Equal(Outcomes.Committed, run.Outcome);
        Assert.Equal("# keep this comment\n[wsl2]\nlocalhostForwarding=true\nmemory=6GB\n", File.ReadAllText(WslConfigWriter.PathOverride!));

        var undo = engine.Undo(run.Id, new RunRequest());
        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.Equal(original, File.ReadAllText(WslConfigWriter.PathOverride!));
    }

    [Fact]
    public void UndoRemovesAFileTheChangeCreated()
    {
        var engine = Engine();

        var run = engine.Run("wsl.config.set", new Dictionary<string, string> { ["key"] = "networkingMode", ["value"] = "mirrored" }, new RunRequest());
        Assert.Equal(Outcomes.Committed, run.Outcome);
        Assert.True(File.Exists(WslConfigWriter.PathOverride!));

        Assert.Equal(Outcomes.Undone, engine.Undo(run.Id, new RunRequest()).Outcome);
        Assert.False(File.Exists(WslConfigWriter.PathOverride!));
    }

    [Fact]
    public void ResetRemovesTheSettingSoWslUsesItsDefault()
    {
        File.WriteAllText(WslConfigWriter.PathOverride!, "[wsl2]\nswap=0\nmemory=4GB\n");

        var run = Engine().Run("wsl.config.reset", new Dictionary<string, string> { ["key"] = "swap" }, new RunRequest());

        Assert.Equal(Outcomes.Committed, run.Outcome);
        Assert.Equal("[wsl2]\nmemory=4GB\n", File.ReadAllText(WslConfigWriter.PathOverride!));
    }

    [Fact]
    public void AValueWslWouldIgnoreIsRefusedBeforeAnythingChanges()
    {
        var plan = Engine().Plan("wsl.config.set", new Dictionary<string, string> { ["key"] = "memory", ["value"] = "lots" });

        Assert.False(plan.CanRun);
        Assert.Contains(plan.Problems, p => p.Contains("takes a size", StringComparison.Ordinal));
        Assert.False(File.Exists(WslConfigWriter.PathOverride!));
    }

    [Fact]
    public void TheDefaultInstallFolderIsWrittenWithEscapedBackslashes()
    {
        var run = Engine().Run("wsl.config.set", new Dictionary<string, string> { ["key"] = "distributionInstallPath", ["value"] = @"C:\WSL\Distros" }, new RunRequest());

        Assert.Equal(Outcomes.Committed, run.Outcome);
        Assert.Contains(@"[general]", File.ReadAllText(WslConfigWriter.PathOverride!), StringComparison.Ordinal);
        Assert.Contains(@"distributionInstallPath=C:\\WSL\\Distros", File.ReadAllText(WslConfigWriter.PathOverride!), StringComparison.Ordinal);
        Assert.Equal(Outcomes.Undone, Engine().Undo(run.Id, new RunRequest()).Outcome);
    }

    [Fact]
    public void AnInstallFolderMustBeAFullPath()
    {
        var plan = Engine().Plan("wsl.config.set", new Dictionary<string, string> { ["key"] = "distributionInstallPath", ["value"] = @"WSL\here" });

        Assert.False(plan.CanRun);
        Assert.Contains(plan.Problems, p => p.Contains("full folder path", StringComparison.Ordinal));
    }

    [Fact]
    public void FindsDockersDataDiskNextToItsMovedDistro()
    {
        var root = Path.Combine(scratch, "DockerMoved");
        Directory.CreateDirectory(Path.Combine(root, "main"));
        Directory.CreateDirectory(Path.Combine(root, "disk"));
        File.WriteAllText(Path.Combine(root, "disk", "docker_data.vhdx"), "x");

        var disks = WslCollector.DockerDataDisks([new("docker-desktop", 2, true, "installed", Path.Combine(root, "main"), 0.1, false)]);

        Assert.Equal(Path.Combine(root, "disk", "docker_data.vhdx"), disks[0]);
    }

    [Fact]
    public void KernelSettingsAreNeverWritten()
    {
        var plan = Engine().Plan("wsl.config.set", new Dictionary<string, string> { ["key"] = "kernel", ["value"] = @"C:\evil\kernel" });

        Assert.False(plan.CanRun);
    }

    [Fact]
    public void TheDefaultDistroIsReadInsideTheLockedDownSession()
    {
        var action = ActionCatalog.Load(Packs()).Find("wsl.default.set")!;
        using var session = new ScriptSession();

        var state = Assert.IsType<System.Collections.Hashtable>(session.Invoke(Path.Combine(action.ActionsDirectory, "wsl.ps1"), "GetDefault", new Dictionary<string, object?>(), action.Manifest.Commands).Last());

        WslCollector.Distros(out var expected, out _);
        Assert.Equal(expected ?? "", state["name"]);
    }

    [Fact]
    public void ADistroWithItsDiskIsNeverForgotten()
    {
        var withDisk = WslCollector.Distros(out _, out _).FirstOrDefault(d => d.WslVersion == 2 && !d.DiskMissing);
        if (withDisk is null)
            return; // no WSL 2 distro on this machine

        var action = ActionCatalog.Load(Packs()).Find("wsl.distro.forget")!;
        using var session = new ScriptSession();

        var error = Assert.Throws<ScriptFailedException>(() => session.Invoke(Path.Combine(action.ActionsDirectory, "wsl.ps1"), "CanForget", new Dictionary<string, object?> { ["name"] = withDisk.Name }, action.Manifest.Commands));
        Assert.Contains("would delete the distro", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FindingsNameOnlyDisksWorthMoving()
    {
        var report = new WslReport
        {
            Virtualization = new VirtualizationInfo { FirmwareEnabled = true, HypervisorRunning = true, Features = [new("VirtualMachinePlatform", "", "on")] },
            Wsl = new WslInfo
            {
                Kind = "store",
                Distros = [new("docker-desktop", 2, false, "installed", @"C:\d", 0.1, false) { OnSystemDrive = true }, new("Ubuntu", 2, true, "installed", @"C:\u", 30, false) { OnSystemDrive = true }],
                DefaultDistro = "Ubuntu",
                DockerDataDiskGb = 12,
            },
            SystemDriveFreeGb = 8,
        };

        var finding = Assert.Single(WslCollector.Findings(report));

        Assert.Contains("move Ubuntu (30 GB) to another drive with wsl.distro.move", finding, StringComparison.Ordinal);
        Assert.Contains("Docker's 12 GB data disk", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("docker-desktop (", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wsl.shutdown", "")]
    [InlineData("wsl.update", "")]
    [InlineData("wsl.default.set", "name=Ubuntu")]
    [InlineData("wsl.distro.forget", "name=Ubuntu")]
    [InlineData("wsl.distro.move", @"name=Ubuntu;location=D:\WSL\Ubuntu")]
    [InlineData("wsl.feature.set", "feature=VirtualMachinePlatform;state=on")]
    public void EveryActionPlansCleanly(string actionId, string raw)
    {
        var parameters = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);

        var plan = Engine().Plan(actionId, parameters);

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
    }
}
