using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Sleep, wake and throttling: parsing powercfg /requests, the findings, and this PC's report.</summary>
public sealed class PowerTests
{
    [Fact]
    public void ReadsWhatKeepsThePcAwake()
    {
        const string Output = """
            DISPLAY:
            [PROCESS] \Device\HarddiskVolume3\Program Files\Mozilla Firefox\firefox.exe
            video playing

            SYSTEM:
            [DRIVER] Realtek High Definition Audio (HDAUDIO\FUNC_01&VEN_10EC)
            An audio stream is currently in use.
            [SERVICE] \Device\HarddiskVolume3\Windows\System32\svchost.exe (wuauserv)

            AWAYMODE:
            None.

            EXECUTION:
            [PROCESS] \Device\HarddiskVolume3\app\claude.exe
            Electron
            """;

        var blockers = PowerCollector.ParseRequests(Output);

        Assert.Equal(4, blockers.Count);
        Assert.Equal(new SleepBlocker("DISPLAY", "process", "firefox.exe", "video playing"), blockers[0]);
        Assert.Equal(("SYSTEM", "driver", "An audio stream is currently in use."), (blockers[1].Kind, blockers[1].Type, blockers[1].Reason));
        Assert.Null(blockers[2].Reason); // a service with no reason line
        Assert.Equal("EXECUTION", blockers[3].Kind);
    }

    [Fact]
    public void ReadsWhatKeepsThePcAwakeInAnyLanguage()
    {
        // Windows translates the headings. Their order is the same everywhere.
        const string Output = """
            ANZEIGE:
            Keine.

            SYSTEM :
            [DRIVER] Realtek High Definition Audio (HDAUDIO\FUNC_01&VEN_10EC)
            Derzeit wird ein Audiostream verwendet.

            MODE ABSENCE :
            Keine.

            AUSFÜHRUNG:
            [PROCESS] \Device\HarddiskVolume3\app\claude.exe
            Electron
            """;

        var blockers = PowerCollector.ParseRequests(Output);

        Assert.Equal([("SYSTEM", "driver"), ("EXECUTION", "process")], blockers.Select(b => (b.Kind, b.Type)));
        Assert.Equal("Derzeit wird ein Audiostream verwendet.", blockers[0].Reason);
    }

    [Fact]
    public void TheWakeAlarmIsATimerAndNotAKeyPress()
    {
        var wake = new Wake(DateTime.UtcNow.AddHours(-9), DateTime.UtcNow.AddHours(-8), "sleep", "ACPI Wake Alarm", null);
        var finding = Assert.Single(PowerCollector.Findings(new PowerReport { RecentWakes = [wake, wake, wake] }));
        Assert.Contains("own timer", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("mouse", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainsWakesBlockersAndCaps()
    {
        var wake = new Wake(DateTime.UtcNow.AddHours(-9), DateTime.UtcNow.AddHours(-8), "sleep", "Intel(R) Ethernet Connection", null);
        var report = new PowerReport
        {
            SleepStates = new SleepStates(Sleep: true, ModernStandby: true, Hibernate: true, HibernateFile: true, FastStartup: false),
            Plan = new PowerPlan("Balanced", 100, 60, 5, 5, "on", "on"),
            Processor = new ProcessorSpeed(40, 2400, 40, 45, 2),
            RecentWakes = [wake, wake, wake, wake with { Source = null, TimerOwner = @"\Device\HarddiskVolume3\Windows\System32\svchost.exe (SystemEventsBroker)" }],
            TasksThatCanWake = [@"\Microsoft\Windows\UpdateOrchestrator\Reboot"],
            SleepBlockers = [new SleepBlocker("SYSTEM", "process", "game.exe", null), new SleepBlocker("EXECUTION", "process", "claude.exe", "Electron")],
        };

        var findings = string.Join("\n", PowerCollector.Findings(report));

        Assert.Contains("Intel(R) Ethernet Connection woke the PC 3 times", findings, StringComparison.Ordinal);
        Assert.Contains("wake timer set by", findings, StringComparison.Ordinal);
        Assert.Contains("wake timers are on on battery", findings, StringComparison.Ordinal);
        Assert.Contains("game.exe (system)", findings, StringComparison.Ordinal);
        Assert.DoesNotContain("claude.exe", findings, StringComparison.Ordinal); // execution requests don't block sleep
        Assert.Contains("Modern Standby", findings, StringComparison.Ordinal);
        Assert.Contains("caps the processor at 60% on battery", findings, StringComparison.Ordinal);
        Assert.Contains("holding the processor at 45%", findings, StringComparison.Ordinal);
    }

    [Fact]
    public void SaysWhenSleepIsMissing()
    {
        var report = new PowerReport { SleepStates = new SleepStates(Sleep: false, ModernStandby: false, Hibernate: true, HibernateFile: true, FastStartup: true) };

        Assert.Contains(PowerCollector.Findings(report), f => f.Contains("Sleep isn't available", StringComparison.Ordinal));
    }

    [Fact]
    public void ReportsThisPc()
    {
        var report = PowerCollector.Collect();

        Assert.NotNull(report.SleepStates);
        Assert.False(string.IsNullOrEmpty(report.Plan?.Name));
        Assert.NotNull(report.Processor?.BaseMHz);
    }
}
