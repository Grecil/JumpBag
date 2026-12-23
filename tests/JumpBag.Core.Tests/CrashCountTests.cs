using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>One blue screen is one blue screen, and a driver isn't called Windows' own when nobody knows whose it is.</summary>
public sealed class CrashCountTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 0, 1, 26, TimeSpan.Zero);

    private static CrashEvent Power(int minutes, string? code) =>
        new(Now.AddMinutes(minutes), code is null ? "unexpected shutdown" : "blue screen", code, null, null, "from Kernel-Power");

    private static CrashEvent Report(int minutes, string code) => new(Now.AddMinutes(minutes), "blue screen", code, null, null, "dump: x.dmp") { FromReport = true };

    [Fact]
    public void TheTwoEventsOfOneBlueScreenCountOnce()
    {
        // Windows writes both at the next start, sometimes many minutes apart. The second start had a blue screen of its own.
        var events = CrashCollector.OnePerRestart([(1, Power(0, "0x9F")), (1, Report(45, "0x9F")), (2, Power(50, "0x9F")), (2, Report(51, "0x9F"))]);

        Assert.Equal(["dump: x.dmp", "dump: x.dmp"], events.Select(e => e.Detail));
        Assert.StartsWith("2 blue screen(s) with 0x9F", CrashCollector.Findings(events, [], null)[0], StringComparison.Ordinal);
    }

    [Fact]
    public void EachEventAloneStillCounts()
    {
        Assert.Equal("0x9F", Assert.Single(CrashCollector.OnePerRestart([(1, Power(0, "0x9F"))])).BugCheck); // no dump could be written
        Assert.Equal("0x116", Assert.Single(CrashCollector.OnePerRestart([(3, Report(0, "0x116"))])).BugCheck);
        Assert.Equal(2, CrashCollector.OnePerRestart([(1, Power(0, null)), (2, Power(1, null))]).Count); // two power cuts
    }

    [Fact]
    public void ABlueScreenThatKernelPowerDidntSeeIsNotAlsoAPowerCut()
    {
        var only = Assert.Single(CrashCollector.OnePerRestart([(1, Power(0, null)), (1, Report(1, "0x124"))]));

        Assert.Equal(("blue screen", "0x124"), (only.Kind, only.BugCheck));
    }

    private static readonly List<TriageDump.Driver> Loaded =
    [
        new("dxgkrnl.sys", 0xFFFFF80610000000, 0x100000),
        new("nvlddmkm.sys", 0xFFFFF80620000000, 0x100000),
        new("mystery.sys", 0xFFFFF80630000000, 0x100000),
    ];

    private static string? Maker(string name) => name switch { "dxgkrnl.sys" => "Microsoft Corporation", "nvlddmkm.sys" => "NVIDIA Corporation", _ => null };

    private static (string? Cause, string? Why) Cause(ulong parameter, params string[] stack) =>
        TriageDump.ProbableCause([parameter], Loaded, [.. stack.Select(n => new StackDriver(n, Maker(n)))], Maker);

    [Fact]
    public void ADriverOfAnUnknownMakerIsNamed()
    {
        var (cause, why) = Cause(0, "dxgkrnl.sys", "mystery.sys");

        Assert.Null(cause);
        Assert.Contains("mystery.sys", why, StringComparison.Ordinal);
        Assert.Contains("couldn't find who made", why, StringComparison.Ordinal);
        Assert.DoesNotContain("only Windows' own", why, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyWindowsDriversIsSaidWhenAllAreKnown() =>
        Assert.StartsWith("only Windows' own drivers are on the stack (dxgkrnl.sys)", Cause(0, "dxgkrnl.sys").Why, StringComparison.Ordinal);

    [Fact]
    public void ACrashInsideWindowsPointsAtTheDriverFromOutside()
    {
        var (cause, why) = Cause(0xFFFFF80610000077, "dxgkrnl.sys", "nvlddmkm.sys");
        Assert.Equal("nvlddmkm.sys", cause);
        Assert.Contains("the crash was in dxgkrnl.sys, part of Windows", why, StringComparison.Ordinal);

        var (none, area) = Cause(0xFFFFF80610000077, "dxgkrnl.sys");
        Assert.Null(none); // "update, roll back or remove" is no advice for a part of Windows
        Assert.Contains("the graphics stack", area, StringComparison.Ordinal);

        Assert.Equal("mystery.sys", Cause(0xFFFFF80630000077, "dxgkrnl.sys", "nvlddmkm.sys").Cause); // the direct evidence, whoever made it
    }

    [Fact]
    public void FindsADriversMakerWhereverItsServiceOrTheDriverStoreHasIt()
    {
        var root = Directory.CreateTempSubdirectory("jumpbag-drivers-").FullName;
        try
        {
            var store = Directory.CreateDirectory(Path.Combine(root, "FileRepository", "vendor.inf_amd64_1")).FullName;
            File.WriteAllText(Path.Combine(store, "a.sys"), "");
            var app = Path.Combine(root, "App", "b.sys");
            Directory.CreateDirectory(Path.GetDirectoryName(app)!);
            File.WriteAllText(app, "");
            Dictionary<string, string> services = new(StringComparer.OrdinalIgnoreCase) { ["b.sys"] = app, ["c.sys"] = Path.Combine(root, "gone", "c.sys") };

            string? Find(string name) => TriageDump.FileOf(name, [Path.Combine(root, "drivers")], services, Path.Combine(root, "FileRepository"));

            Assert.Equal(Path.Combine(store, "a.sys"), Find("a.sys"));
            Assert.Equal(app, Find("B.SYS"));
            Assert.Null(Find("c.sys"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SaysWhenTheLogStartsLaterThanAsked()
    {
        var now = new DateTime(2026, 12, 20);
        Assert.Contains("starts on 2026-12-01", CrashCollector.LogStartNote(new DateTime(2026, 12, 1), 90, now), StringComparison.Ordinal);
        Assert.Null(CrashCollector.LogStartNote(new DateTime(2026, 1, 1), 90, now));
        Assert.Null(CrashCollector.LogStartNote(null, 90, now));
    }

    [Fact]
    public void FindsTheMakersOfThisPcsDrivers()
    {
        Assert.Contains("Microsoft", TriageDump.CompanyOf("ntfs.sys"), StringComparison.Ordinal);

        // Any driver that this PC keeps only in the driver store.
        var inStore = TriageDump.ServiceFiles().Where(s => s.Value.Contains(@"\FileRepository\", StringComparison.OrdinalIgnoreCase) && File.Exists(s.Value)).Select(s => s.Key).Take(3).ToList();
        Assert.All(inStore, name => Assert.NotNull(TriageDump.CompanyOf(name)));
    }
}
