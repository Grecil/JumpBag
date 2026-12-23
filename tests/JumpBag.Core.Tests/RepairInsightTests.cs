using System.Buffers.Binary;
using JumpBag.Core.Devices;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

public class DevicesTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="utf-8"?>
        <PnpUtil Version="10.0.26300" Command="/enum-devices /drivers /format xml /connected">
          <Device InstanceId="PCI\VEN_8086&amp;DEV_06F0\3&amp;11583659&amp;0&amp;A3">
            <DeviceDescription>Intel(R) Wi-Fi 6 AX201 160MHz</DeviceDescription>
            <ClassName>Net</ClassName>
            <Status>Started</Status>
            <DriverName>oem114.inf</DriverName>
            <MatchingDrivers>
              <DriverName DriverName="oem114.inf"><ProviderName>Intel</ProviderName><DriverVersion>08/14/2022 22.160.0.4</DriverVersion><Rank>00FF0001</Rank><Status>BestRanked/Installed</Status></DriverName>
              <DriverName DriverName="netwtw10.inf"><ProviderName>Microsoft</ProviderName><DriverVersion>05/12/2019 22.0.1.5</DriverVersion><Rank>00FF2001</Rank><Status>Outranked</Status></DriverName>
              <DriverName DriverName="oem17.inf"><ProviderName>Intel</ProviderName><DriverVersion>08/19/2021 22.80.0.9</DriverVersion><Rank>00FF0001</Rank><Status>Outranked</Status></DriverName>
            </MatchingDrivers>
          </Device>
          <Device InstanceId="HDAUDIO\FUNC_01\5&amp;1">
            <DeviceDescription>NVIDIA Virtual Audio Device</DeviceDescription>
            <ClassName>MEDIA</ClassName>
            <Status>Started</Status>
            <DriverName>oem46.inf</DriverName>
            <MatchingDrivers>
              <DriverName DriverName="oem142.inf"><ProviderName>NVIDIA</ProviderName><DriverVersion>05/13/2025 4.65.0.12</DriverVersion><Rank>00FF0000</Rank><Status>BestRanked</Status></DriverName>
              <DriverName DriverName="oem46.inf"><ProviderName>NVIDIA</ProviderName><DriverVersion>02/28/2024 4.65.0.3</DriverVersion><Rank>00FF0000</Rank><Status>Outranked/Installed</Status></DriverName>
              <DriverName DriverName="oem99.inf"><ProviderName>Dolby</ProviderName><DriverVersion>02/28/2024 1.0.0.0</DriverVersion><Rank>00FF0000</Rank><Status>BestRanked/Installed/Extension</Status></DriverName>
            </MatchingDrivers>
          </Device>
        </PnpUtil>
        """;

    [Fact]
    public void FindsOlderVersionsAndWhatWindowsWouldFallBackTo()
    {
        var wifi = DevicesCollector.Parse(Xml)[0];

        Assert.Equal("oem114.inf", wifi.Installed!.Inf);
        Assert.Equal(new DateOnly(2022, 8, 14), wifi.Installed.Date);
        Assert.Equal(["22.80.0.9"], wifi.Older.Select(p => p.Version)); // Microsoft's generic 22.0.1.5 isn't a previous version
        Assert.Equal("oem17.inf", wifi.FallbackIfRemoved!.Inf); // same rank as installed beats Microsoft's lower rank
        Assert.Null(wifi.NewerInStore);
    }

    [Fact]
    public void NoticesANewerDriverThatIsntInUseAndIgnoresExtensions()
    {
        var audio = DevicesCollector.Parse(Xml)[1];

        Assert.Equal("4.65.0.12", audio.NewerInStore!.Version);
        Assert.DoesNotContain(audio.Older, p => p.Provider == "Dolby");
        var findings = DevicesCollector.Findings([], [audio], null, new DateOnly(2026, 11, 23));
        Assert.Contains(findings, f => f.Contains("newer driver (4.65.0.12", StringComparison.Ordinal));
    }

    [Fact]
    public void ANewerDriverThatWindowsRanksLowerIsNotOneItWouldSwitchTo()
    {
        // A generic match (higher rank number) loses to the installed exact one, however new it is.
        var audio = DevicesCollector.Parse(Xml.Replace("4.65.0.12</DriverVersion><Rank>00FF0000", "4.65.0.12</DriverVersion><Rank>00FF2001", StringComparison.Ordinal))[1];

        Assert.Null(audio.NewerInStore);
    }

    [Fact]
    public void SaysHowToSwitchToANewerDriverBecauseARestartMayNot()
    {
        var finding = Assert.Single(DevicesCollector.Findings([], [DevicesCollector.Parse(Xml)[1]], null, new DateOnly(2026, 11, 23)), f => f.Contains("newer driver", StringComparison.Ordinal));

        Assert.Contains("Device Manager", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("usually switches", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void FlagsOldDriversWhateverTheClassNamesCase()
    {
        var wifi = DevicesCollector.Parse(Xml)[0] with { AgeYears = 4 };
        var audio = DevicesCollector.Parse(Xml)[1] with { AgeYears = 4, NewerInStore = null };

        var findings = DevicesCollector.Findings([], [wifi, audio], null, new DateOnly(2026, 11, 23));

        Assert.Equal(2, findings.Count(f => f.Contains("uses a driver from", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("08/14/2022 22.160.0.4", 2022, "22.160.0.4")]
    [InlineData("07/18/1968 10.1.31.2", null, "10.1.31.2")] // Intel's deliberate placeholder date
    [InlineData("not a version", null, "not a version")]
    public void SplitsPnpUtilVersions(string text, int? year, string version)
    {
        var (date, v) = DevicesCollector.SplitVersion(text);
        Assert.Equal(year, date?.Year);
        Assert.Equal(version, v);
    }

    [Fact]
    public void ExplainsProblemCodes()
    {
        Assert.Contains("no driver installed", DevicesCollector.ProblemMeaning(28), StringComparison.Ordinal);
        Assert.Contains("code 999", DevicesCollector.ProblemMeaning(999), StringComparison.Ordinal);
    }
}

public class CrashTests
{
    private static byte[] DumpHeader(uint code, long fileTime)
    {
        var header = new byte[0x1000];
        "PAGEDU64"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x38), code);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x40), 0x3);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(0x48), 0xFFFF9D0D0918F6D0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xF98), 4);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0xFA8), fileTime);
        return header;
    }

    [Fact]
    public void ReadsTheBugCheckFromADumpHeader()
    {
        var when = new DateTimeOffset(2026, 8, 3, 15, 16, 9, TimeSpan.Zero);
        var header = CrashCollector.Header(DumpHeader(0x9F, when.ToFileTime()))!;

        Assert.Equal(0x9F, header.Code);
        Assert.Equal(["0x3", "0xFFFF9D0D0918F6D0", "0x0", "0x0"], header.Parameters);
        Assert.Equal("small (minidump)", header.Type);
        Assert.Equal(when, header.Time);
        Assert.Equal("DRIVER_POWER_STATE_FAILURE", CrashCollector.Name(0x9F));
        Assert.Null(CrashCollector.Header(new byte[0x1000])); // no signature
    }

    [Fact]
    public void ReadsTheDriverFromALiveReportName()
    {
        Assert.Equal("UcmUcsiCx.sys", CrashCollector.LiveReportDriver(@"C:\Windows\LiveKernelReports\UcmUcsiCx.sys-20260803-2046.dmp"));
        Assert.Equal("WATCHDOG", CrashCollector.LiveReportDriver(@"C:\Windows\LiveKernelReports\WATCHDOG\WD-20260101-0101.dmp"));
    }

    [Fact]
    public void TellsBlueScreensFromPowerLossAndHeldButtons()
    {
        var now = DateTimeOffset.Now;
        var bsod = CrashCollector.FromKernelPower(now, new Dictionary<string, string> { ["BugcheckCode"] = "159" });
        var asleep = CrashCollector.FromKernelPower(now, new Dictionary<string, string> { ["BugcheckCode"] = "0", ["SleepInProgress"] = "4" });
        var held = CrashCollector.FromKernelPower(now, new Dictionary<string, string> { ["BugcheckCode"] = "0", ["LongPowerButtonPressDetected"] = "true" });

        Assert.Equal(("blue screen", "0x9F"), (bsod.Kind, bsod.BugCheck));
        Assert.StartsWith("it was asleep", asleep.Detail, StringComparison.Ordinal);
        Assert.Contains("power button", held.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsWerBugCheckEvents()
    {
        var e = CrashCollector.FromBugCheckEvent(DateTimeOffset.Now, new Dictionary<string, string>
        {
            ["param1"] = "0x00000116 (0xffffe00000000000, 0xfffff80000000000, 0x0000000000000000, 0x000000000000000d)",
            ["param2"] = @"C:\WINDOWS\Minidump\112326-1234-01.dmp",
        });

        Assert.Equal("0x116", e.BugCheck);
        Assert.Equal("VIDEO_TDR_FAILURE", e.BugCheckName);
        Assert.Contains("graphics driver", e.Meaning, StringComparison.Ordinal);
    }

    [Fact]
    public void SummarizesShutdownsReportsAndBigDumps()
    {
        var now = DateTimeOffset.Now;
        List<CrashEvent> events = [new(now, "unexpected shutdown", null, null, null, "it was asleep or hibernating when power was lost or it stopped responding"), new(now, "unexpected shutdown", null, null, null, "it lost power or stopped responding (no blue screen)")];
        List<DumpFile> dumps = [new(@"C:\Windows\LiveKernelReports\UcmUcsiCx.sys-1.dmp", "live kernel report", 1732, now, "0x1D4", "UCMUCSI_LIVEDUMP", CrashCollector.Meaning(0x1D4), [], "kernel memory", "UcmUcsiCx.sys", null)];

        var findings = CrashCollector.Findings(events, dumps, debugger: null);

        Assert.Contains(findings, f => f.StartsWith("2 unexpected shutdown", StringComparison.Ordinal) && f.Contains("1 happened while it was asleep", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.StartsWith("UcmUcsiCx.sys wrote 1 live kernel report", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("1.7 GB", StringComparison.Ordinal));
    }
}

public class RepairStatusTests
{
    [Fact]
    public void ReadsSystemFileCheckResultsFromTheCbsLog()
    {
        string[] log =
        [
            "2026-11-20 10:00:00, Info                  CSI    00000005 [SR] Verify complete",
            "2026-11-20 10:05:00, Info                  CSI    00000007 [SR] Repairing corrupted file [l:12]'\\??\\C:\\Windows\\x.dll' from store",
            "2026-11-21 09:00:00, Info                  CSI    00000009 [SR] Cannot repair member file [l:20]'shell32.dll' of Microsoft-Windows-Shell32",
            "2026-11-21 09:00:01, Info                  CBS    Not an SR line: Cannot repair member file",
        ];

        var scan = RepairCollector.ParseCbs(log);

        Assert.Equal((1, 1), (scan.RepairedFiles, scan.UnrepairableFiles));
        Assert.Equal(new DateTime(2026, 11, 21, 9, 0, 0), scan.LastProblem!.Value.DateTime);
        Assert.StartsWith("[l:20]'shell32.dll'", Assert.Single(scan.UnrepairableExamples), StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatWasRepairedLaterIsNoLongerAProblem()
    {
        var scan = RepairCollector.ParseCbs(
        [
            .. Run("2026-11-20 10", ["[SR] Cannot repair member file [l:20]'shell32.dll' of Microsoft-Windows-Shell32, version 10.0.26300.1, arch amd64, versionScope neutral", "[SR] Cannot repair member file [l:20]'user32.dll' of Microsoft-Windows-User32, version 10.0.26300.1, arch amd64, versionScope neutral"]),
            .. Run("2026-11-20 11", ["[SR] Cannot repair member file [l:20]'user32.dll' of Microsoft-Windows-User32, version 10.0.26300.1, arch amd64, versionScope neutral", "[SR] Repairing corrupted file [l:23 ml:24]\"\\??\\C:\\WINDOWS\\System32\"\\[l:22]\"shell32.dll\" from store"]),
        ]);

        Assert.Equal((1, 1), (scan.RepairedFiles, scan.UnrepairableFiles));
        Assert.Contains("user32.dll", Assert.Single(scan.UnrepairableExamples), StringComparison.Ordinal);
    }

    [Fact]
    public void ACleanLaterScanEndsOldFailures()
    {
        const string failure = "[SR] Cannot repair member file [l:20]'shell32.dll' of Microsoft-Windows-Shell32, version 10.0.26300.1, arch amd64, versionScope neutral";

        // DISM repaired the store and the file, so the next scan finds nothing and says nothing about it.
        var clean = RepairCollector.ParseCbs([.. Run("2026-11-20 10", [failure, failure]), .. Run("2026-11-20 11", [])]);
        Assert.Equal((0, 0), (clean.RepairedFiles, clean.UnrepairableFiles));
        Assert.Empty(RepairCollector.Findings(clean, [], [], null));

        // The other way round it's a problem, and one file in two lines of a scan is one file.
        var broken = RepairCollector.ParseCbs([.. Run("2026-11-20 10", []), .. Run("2026-11-20 11", [failure, failure])]);
        Assert.Equal(1, broken.UnrepairableFiles);

        // A scan that was stopped early proves nothing about the files it didn't reach.
        var stopped = RepairCollector.ParseCbs([.. Run("2026-11-20 10", [failure]), .. Run("2026-11-20 11", []).Take(3)]);
        Assert.Equal(1, stopped.UnrepairableFiles);
    }

    /// <summary>One scan as SFC logs it: components in hundreds, then the rest.</summary>
    private static IEnumerable<string> Run(string hour, string[] during)
    {
        string At(int minute, string text) => $"{hour}:{minute:00}:00, Info                  CSI    0000000{minute} {text}";
        yield return At(0, "[SR] Verifying 100 components");
        yield return At(0, "[SR] Beginning Verify and Repair transaction");
        yield return At(1, "[SR] Verify complete");
        yield return At(1, "[SR] Verifying 100 components");
        foreach (var line in during)
            yield return At(2, line);
        yield return At(2, "[SR] Verify complete");
        yield return At(3, "[SR] Verifying 37 components");
        yield return At(3, "[SR] Verify complete");
    }

    [Fact]
    public void DoesntGiveAnErrorCodeTheWrongMeaning()
    {
        Assert.Contains("memory", RepairCollector.UpdateErrorMeaning("0x80070008"), StringComparison.Ordinal);
        Assert.Contains("unexpected", RepairCollector.UpdateErrorMeaning("0x80240FFF"), StringComparison.Ordinal);
        Assert.Contains("doesn't apply", RepairCollector.UpdateErrorMeaning("0x80240017"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0x80070002", "reset the Windows Update cache")]
    [InlineData("0X800F081F", "DISM RestoreHealth")]
    [InlineData("0x80072EE2", "couldn't reach")]
    public void ExplainsUpdateErrors(string code, string text) =>
        Assert.Contains(text, RepairCollector.UpdateErrorMeaning(code), StringComparison.Ordinal);

    /// <summary>Printer drivers and installers leave these for months. Only a servicing or update restart comes before other work.</summary>
    [Fact]
    public void FilesLeftForTheNextRestartDoNotHoldUpAnythingElse()
    {
        var finding = Assert.Single(RepairCollector.Findings(null, [], [], null, RepairCollector.FilesIn([@"*1\??\C:\Windows\old.dll", @"\??\C:\Windows\kept.dll", @"\??\C:\Windows\gone.dll", ""])));
        Assert.StartsWith(@"2 file(s) are waiting to be replaced or deleted at the next restart, such as C:\Windows\old.dll.", finding, StringComparison.Ordinal);
        Assert.StartsWith("A restart is pending", Assert.Single(RepairCollector.Findings(null, ["Windows Update"], [], null, ["x"])), StringComparison.Ordinal);
    }

    [Fact]
    public void FindsWhatNeedsRepair()
    {
        var problems = RepairCollector.Problems("repairable", new Dictionary<string, ServiceStatus> { ["wuauserv"] = new ServiceStatus("Stopped", "Disabled") });
        var findings = RepairCollector.Findings(new SystemFileScan(0, 2, DateTimeOffset.Now, []), ["Windows Update installed updates that need a restart"],
            [new UpdateFailure(DateTimeOffset.Now, "2026-11 Cumulative Update", "0x80073712", RepairCollector.UpdateErrorMeaning("0x80073712"))], 7.5);

        Assert.Contains(problems, f => f.Contains("repairable", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("couldn't repair", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.StartsWith("A restart is pending", StringComparison.Ordinal));
        Assert.Contains(problems, f => f.Contains("wuauserv service is disabled", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("0x80073712", StringComparison.Ordinal) && f.Contains("component store", StringComparison.Ordinal)
            && f.Contains("haven't installed since", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("7.5 GB", StringComparison.Ordinal));
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FilterUpdateFailuresSkipsUpdatesThatSucceededLater()
    {
        var kept = RepairCollector.FilterUpdateFailures(
        [
            (20, T0, "{A}", "Update A", "0x80070002"),
            (19, T0.AddHours(1), "{A}", "Update A", ""),
            (20, T0, "{B}", "Update B", "0x80073712"),
            (20, T0, null, "KB1", "0x80070070"),
            (19, T0.AddHours(2), "", "KB1", ""),
            (19, T0, "{C}", "Update C", ""),
            (20, T0.AddHours(1), "{C}", "Update C", "0x80070002"),
        ]);

        Assert.Equal(["Update C", "Update B"], kept.Select(f => f.Update));
        Assert.Equal(RepairCollector.UpdateErrorMeaning("0x80073712"), kept[1].Meaning);
        Assert.Equal("0x80073712", kept[1].Code);
    }

    [Fact]
    public void FilterUpdateFailuresSkipsStoreApps()
    {
        var kept = RepairCollector.FilterUpdateFailures(
        [
            (20, T0, "{S}", "9NBLGGH4NNS1-Microsoft.DesktopAppInstaller", "0x80073D02"),
            (20, T0, "{D}", "Some driver", "0x80070643"),
        ]);

        Assert.Equal("Some driver", Assert.Single(kept).Update);
    }

    [Fact]
    public void FilterUpdateFailuresTreatsTheNextMonthsCumulativeUpdateAsAFix()
    {
        var kept = RepairCollector.FilterUpdateFailures(
        [
            (20, T0, "{OCT}", "2026-10 Cumulative Update for Windows 11 Version 25H2 for x64-based Systems (KB5044284)", "0x800F0922"),
            (19, T0.AddDays(30), "{NOV}", "2026-11 Cumulative Update for Windows 11 Version 25H2 for x64-based Systems (KB5046617)", ""),
        ]);

        Assert.Empty(kept);
    }

    [Fact]
    public void FilterUpdateFailuresTreatsANewerDriverAsAFix()
    {
        var kept = RepairCollector.FilterUpdateFailures(
        [
            (20, T0, "{OLD}", "Intel - Display - 31.0.101.5186", "0x80070643"),
            (19, T0.AddDays(3), "{NEW}", "Intel - Display - 31.0.101.5590", ""),
        ]);

        Assert.Empty(kept);
    }

    [Fact]
    public void FilterUpdateFailuresKeepsAFailureAfterAnEarlierSuccess()
    {
        var kept = RepairCollector.FilterUpdateFailures(
        [
            (19, T0, "{NEW}", "Intel - Display - 31.0.101.5590", ""),
            (20, T0.AddDays(3), "{OLD}", "Intel - Display - 31.0.101.5186", "0x80070643"),
        ]);

        Assert.Equal("0x80070643", Assert.Single(kept).Code);
    }

    [Fact]
    public void FilterUpdateFailuresKeepsAFailureWhenTheSuccessHasTheSameTime()
    {
        // Two events with the same time can't be ordered, so the failure stays.
        var kept = RepairCollector.FilterUpdateFailures(
        [
            (20, T0, "{A}", "Update A", "0x80070002"),
            (19, T0, "{A}", "Update A", ""),
        ]);

        Assert.Equal("0x80070002", Assert.Single(kept).Code);
    }

    [Fact]
    public void FilterUpdateFailuresKeepsAnUntitledFailureAfterAnotherUntitledSuccess()
    {
        var kept = RepairCollector.FilterUpdateFailures(
        [
            (20, T0, null, null, "0x80070643"),
            (19, T0.AddHours(1), "{OTHER}", null, ""),
            (19, T0.AddHours(2), null, null, ""),
        ]);

        var failure = Assert.Single(kept);
        Assert.Equal("an update", failure.Update);
        Assert.Equal("0x80070643", failure.Code);
    }
}
