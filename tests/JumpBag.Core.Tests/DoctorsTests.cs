using JumpBag.Core.Devices;
using JumpBag.Core.Insight;
using JumpBag.Core.Network;
using JumpBag.Core.Packs;
using JumpBag.Core.Safety;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>'jumpbag repair fix' and 'jumpbag drivers fix': what they check, in what order, and what they offer.</summary>
public sealed class DoctorsTests
{
    private static RepairReport Repair(bool restart = false, string? store = "healthy", int unrepairable = 0, List<UpdateFailure>? failures = null, Dictionary<string, string>? services = null) => new()
    {
        RestartPending = restart,
        RestartReasons = restart ? ["files are waiting to be replaced"] : [],
        ComponentStore = store,
        SystemFiles = new SystemFileScan(0, unrepairable, null, []),
        UpdateFailures = failures ?? [],
        UpdateServices = services ?? new() { ["wuauserv"] = "Running, start Manual" },
    };

    [Fact]
    public void AHealthyWindowsHasNothingToFix()
    {
        var report = Doctors.Repair(Repair());
        Assert.False(report.Broken);
        Assert.Empty(report.Fixes);
    }

    [Fact]
    public void ARestartComesBeforeAnyRepair()
    {
        var report = Doctors.Repair(Repair(restart: true, store: "repairable", unrepairable: 3));

        Assert.True(report.Broken);
        Assert.Empty(report.Fixes); // nothing to run: restart first
        Assert.Contains("Restart Windows first", report.Advice, StringComparison.Ordinal);
    }

    [Fact]
    public void DismComesBeforeSfc()
    {
        var report = Doctors.Repair(Repair(store: "repairable", unrepairable: 3));
        Assert.Equal("repair.dism-restorehealth", Assert.Single(report.Fixes).Action);
    }

    [Fact]
    public void SfcWhenTheStoreIsHealthy()
    {
        var report = Doctors.Repair(Repair(unrepairable: 3));
        Assert.Equal("repair.sfc", Assert.Single(report.Fixes).Action);
    }

    [Fact]
    public void ABrokenStoreBeyondRepairGetsAdviceNotAFix()
    {
        var report = Doctors.Repair(Repair(store: "not repairable"));
        Assert.Empty(report.Fixes);
        Assert.Contains("in-place upgrade", report.Advice, StringComparison.Ordinal);
    }

    [Fact]
    public void CacheErrorsGetTheCacheReset()
    {
        var report = Doctors.Repair(Repair(failures: [new UpdateFailure(DateTimeOffset.Now, "KB5000001", "0x80070002", null)]));
        Assert.Equal("repair.wu-cache.reset", Assert.Single(report.Fixes).Action);
    }

    [Fact]
    public void DisabledUpdateServicesAreTurnedBackOnToWindowsOwnStartType()
    {
        var report = Doctors.Repair(Repair(services: new() { ["wuauserv"] = "Stopped, start Disabled", ["UsoSvc"] = "Stopped, start Disabled" }));

        Assert.Equal(2, report.Fixes.Count);
        Assert.All(report.Fixes, f => Assert.Equal("services.start-type.set", f.Action));
        Assert.Contains(report.Fixes, f => f.Parameters["name"] == "wuauserv" && f.Parameters["start_type"] == "Manual");
        Assert.Contains(report.Fixes, f => f.Parameters["name"] == "UsoSvc" && f.Parameters["start_type"] == "AutomaticDelayed");
    }

    [Fact]
    public void OtherUpdateFailuresAreAWarningOnly()
    {
        var report = Doctors.Repair(Repair(failures: [new UpdateFailure(DateTimeOffset.Now, "KB5000001", "0x800F0922", null)]));
        Assert.False(report.Broken);
        Assert.Equal("warning", report.Checks.Single(c => c.Name == "Windows Update").Status);
    }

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

    [Fact]
    public void TheDoctorSaysTheAdviceWhenNothingCanBeRun()
    {
        var output = new StringWriter();
        var doctor = new Doctor("intro", "working",
            () => Doctors.Repair(Repair(restart: true)),
            fix => new ActionPlan(new CatalogAction("repair", "", "", new ActionManifest { Id = fix.Action, Tier = "confirm" }), new Dictionary<string, object>(), [], []),
            _ => throw new InvalidOperationException("nothing should run"),
            new StringReader("yes\n"),
            output);

        Assert.Equal(1, doctor.Run());
        Assert.Contains("Restart Windows first", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheDoctorPrintsHowTheFixWent()
    {
        var output = new StringWriter();
        var reports = new Queue<DoctorReport>([Doctors.Repair(Repair(unrepairable: 2)), Doctors.Repair(Repair())]);
        var doctor = new Doctor("intro", "working",
            () => reports.Count > 1 ? reports.Dequeue() : reports.Peek(),
            fix => new ActionPlan(new CatalogAction("repair", "", "", new ActionManifest { Id = fix.Action, Tier = "confirm" }), new Dictionary<string, object>(), ["Apply: sfc"], []),
            _ => new FixOutcome(true, "20261126-000000-abcdef  committed  repair.sfc"),
            new StringReader("yes\n"),
            output);

        Assert.Equal(0, doctor.Run());
        Assert.Contains("committed  repair.sfc", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Windows looks healthy", output.ToString(), StringComparison.Ordinal);
    }

    private static ActionPlan HazardPlan(SuggestedFix fix) =>
        new(new CatalogAction("repair", "", "", new ActionManifest { Id = fix.Action, Tier = "auto-undo" }), new Dictionary<string, object>(), ["Apply: sfc"], [])
        {
            Hazards = [new Hazard("driver", "Removing a driver from the driver store", "Windows can stop starting.", "Undo puts it back.")],
        };

    [Fact]
    public void AHazardIsShownAndAShortYesRunsNothing()
    {
        var output = new StringWriter();
        var doctor = new Doctor("intro", "working",
            () => Doctors.Repair(Repair(unrepairable: 2)),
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
        var output = new StringWriter();
        var reports = new Queue<DoctorReport>([Doctors.Repair(Repair(unrepairable: 2)), Doctors.Repair(Repair())]);
        var doctor = new Doctor("intro", "working",
            () => reports.Count > 1 ? reports.Dequeue() : reports.Peek(),
            HazardPlan,
            _ => new FixOutcome(true, "done"),
            new StringReader("yes\n"),
            output);

        Assert.Equal(0, doctor.Run());
    }
}
