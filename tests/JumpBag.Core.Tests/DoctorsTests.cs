using JumpBag.Core.Devices;
using JumpBag.Core.Network;
using JumpBag.Core.Packs;
using JumpBag.Core.Safety;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>'jumpbag drivers fix': what it checks and offers, and the fixers' conversation.</summary>
public sealed class DoctorsTests
{
    private static DriverPackage Package(string inf, string version) => new(inf, "Contoso", version, new DateOnly(2026, 1, 1), "", "");

    private static DeviceDrivers Device(string name, string cls, int code, bool fallback) =>
        new(name, cls, "Error", code, $"code {code}", Package("oem42.inf", "2.0"), 0, [], fallback ? Package("oem7.inf", "1.0") : null, null);

    [Theory]
    [InlineData("Display", "drivers.rollback-display")]
    [InlineData("Net", "drivers.rollback-network")]
    [InlineData("Media", "drivers.rollback")]
    public void RollsBackToThePreviousDriverWithTheRightAction(string cls, string action)
    {
        var report = Doctors.Drivers(new DevicesReport { DevicesChecked = 100, ProblemDevices = [Device("Contoso Device", cls, 43, fallback: true)] });

        var fix = Assert.Single(report.Fixes);
        Assert.Equal(action, fix.Action);
        Assert.Equal("Contoso Device", fix.Parameters["device"]);
        Assert.Contains("from 2.0 from Contoso", fix.Why, StringComparison.Ordinal);
        Assert.Contains("to 1.0 from Contoso", fix.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNotOfferARollbackThatWouldInstallANewerDriver()
    {
        // The device uses an older driver than one already on the PC: removing it would move forward, not back.
        var device = Device("Contoso Device", "Media", 43, fallback: true) with { FallbackIfRemoved = Package("oem7.inf", "3.0") };

        var report = Doctors.Drivers(new DevicesReport { DevicesChecked = 100, ProblemDevices = [device] });

        Assert.Empty(report.Fixes);
        Assert.Contains("newer driver (3.0 from Contoso", report.Advice, StringComparison.Ordinal);
        Assert.DoesNotContain("restart first", report.Advice, StringComparison.Ordinal); // Windows wouldn't switch to it
    }

    [Fact]
    public void SaysToRestartFirstOnlyWhenWindowsWouldSwitch()
    {
        var newer = Package("oem7.inf", "3.0");
        var device = Device("Contoso Device", "Media", 43, fallback: true) with { FallbackIfRemoved = newer, NewerInStore = newer };

        var report = Doctors.Drivers(new DevicesReport { DevicesChecked = 100, ProblemDevices = [device] });

        Assert.Contains("restart first", report.Advice, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSameVersionTwiceIsNotANewerOne()
    {
        var device = Device("Contoso Device", "Media", 43, fallback: true) with { FallbackIfRemoved = Package("oem7.inf", "2.0") };

        var report = Doctors.Drivers(new DevicesReport { DevicesChecked = 100, ProblemDevices = [device] });

        Assert.Empty(report.Fixes);
        Assert.DoesNotContain("newer driver", report.Advice, StringComparison.Ordinal);
        Assert.Contains("no earlier driver", report.Advice, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(22, false, "Enable device")]
    [InlineData(28, false, "no driver")]
    [InlineData(43, false, "no earlier driver")]
    public void DevicesWithoutARollbackGetAdvice(int code, bool fallback, string expected)
    {
        var report = Doctors.Drivers(new DevicesReport { DevicesChecked = 100, ProblemDevices = [Device("Contoso Device", "Media", code, fallback)] });

        Assert.Empty(report.Fixes);
        Assert.Contains(expected, report.Advice, StringComparison.Ordinal);
    }

    private static DoctorReport Broken() =>
        Doctors.Drivers(new DevicesReport { DevicesChecked = 100, ProblemDevices = [Device("Contoso Device", "Media", 43, fallback: true)] });

    private static DoctorReport Healthy() => Doctors.Drivers(new DevicesReport { DevicesChecked = 100 });

    [Fact]
    public void TheDoctorSaysTheAdviceWhenNothingCanBeRun()
    {
        var output = new StringWriter();
        var doctor = new Doctor("intro", "working",
            () => Doctors.Drivers(new DevicesReport { DevicesChecked = 100, ProblemDevices = [Device("Contoso Device", "Media", 28, fallback: false)] }),
            fix => new ActionPlan(new CatalogAction("drivers", "", "", new ActionManifest { Id = fix.Action, Tier = "confirm" }), new Dictionary<string, object>(), [], []),
            _ => throw new InvalidOperationException("nothing should run"),
            new StringReader("yes\n"),
            output);

        Assert.Equal(1, doctor.Run());
        Assert.Contains("has no driver", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheDoctorPrintsHowTheFixWent()
    {
        var output = new StringWriter();
        var reports = new Queue<DoctorReport>([Broken(), Healthy()]);
        var doctor = new Doctor("intro", "working",
            () => reports.Count > 1 ? reports.Dequeue() : reports.Peek(),
            fix => new ActionPlan(new CatalogAction("drivers", "", "", new ActionManifest { Id = fix.Action, Tier = "confirm" }), new Dictionary<string, object>(), ["Apply: roll back"], []),
            _ => new FixOutcome(true, "20261126-000000-abcdef  committed  drivers.rollback"),
            new StringReader("yes\n"),
            output);

        Assert.Equal(0, doctor.Run());
        Assert.Contains("committed  drivers.rollback", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("All 100 devices are working", output.ToString(), StringComparison.Ordinal);
    }

    private static ActionPlan HazardPlan(SuggestedFix fix) =>
        new(new CatalogAction("drivers", "", "", new ActionManifest { Id = fix.Action, Tier = "auto-undo" }), new Dictionary<string, object>(), ["Apply: roll back"], [])
        {
            Hazards = [new Hazard("driver", "Removing a driver from the driver store", "Windows can stop starting.", "Undo puts it back.")],
        };

    [Fact]
    public void AHazardIsShownAndAShortYesRunsNothing()
    {
        var output = new StringWriter();
        var doctor = new Doctor("intro", "working",
            () => Broken(),
            HazardPlan,
            _ => throw new InvalidOperationException("nothing should run"),
            new StringReader("y\n"),
            output);

        Assert.Equal(1, doctor.Run());
        Assert.Contains("HAZARD: Removing a driver from the driver store", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AHazardRunsAfterATypedYes()
    {
        var ran = 0;
        var output = new StringWriter();
        var reports = new Queue<DoctorReport>([Broken(), Healthy()]);
        var doctor = new Doctor("intro", "working",
            () => reports.Count > 1 ? reports.Dequeue() : reports.Peek(),
            HazardPlan,
            _ =>
            {
                ran++;
                return new FixOutcome(true, "done");
            },
            new StringReader("yes\n"),
            output);

        Assert.Equal(0, doctor.Run());
        Assert.Equal(1, ran);
        Assert.Contains("HAZARD: Removing a driver from the driver store", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("y\n", 0)]
    [InlineData("", 0)] // input closed: no one to ask
    [InlineData("yes\n", 1)]
    public void PutBackShowsWhatElseChangedAndNeedsATypedYes(string answer, int expected)
    {
        var output = new StringWriter();
        var putBacks = 0;
        var doctor = new Doctor("intro", "working",
            () => Broken(),
            fix => HazardPlan(fix) with { Hazards = [] },
            _ => new FixOutcome(true, "done") { EntryId = "e1" },
            new StringReader("y\nn\ny\n" + answer), // run the fix, not a second time, put it back, then the answer
            output)
        {
            Differences = _ => "Something else changed what e1 (drivers.rollback) touched after it ran: x.",
            PutBack = _ =>
            {
                putBacks++;
                return new FixOutcome(true, "put back");
            },
        };

        Assert.Equal(1, doctor.Run());
        Assert.Equal(expected, putBacks);
        Assert.Contains("Something else changed what e1", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(expected == 0, output.ToString().Contains("Nothing was changed. To put them back anyway: jumpbag undo --since e1 --only e1 --yes", StringComparison.Ordinal));
    }

    [Fact]
    public void ACheckForOtherChangesThatFailsIsShownAndNeedsATypedYes()
    {
        var output = new StringWriter();
        var doctor = new Doctor("intro", "working",
            () => Broken(),
            fix => HazardPlan(fix) with { Hazards = [] },
            _ => new FixOutcome(true, "done") { EntryId = "e1" },
            new StringReader("y\nn\ny\ny\n"),
            output)
        {
            Differences = _ => throw new EngineException("Another change is in progress."),
            PutBack = _ => throw new InvalidOperationException("nothing should be put back"),
        };

        Assert.Equal(1, doctor.Run());
        Assert.Contains("couldn't check whether something else changed", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Another change is in progress.", output.ToString(), StringComparison.Ordinal);
    }
}
