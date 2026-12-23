using JumpBag.Core.Watcher;

namespace JumpBag.Core.Tests;

/// <summary>Watcher rules, the store and the rules engine, with made-up events so results are certain.</summary>
public sealed class WatcherTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "agent-watcher-tests", Guid.NewGuid().ToString("N"));
    private long recordId;

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    private static string Packs() => Path.Combine(Repo.Root, "packs");

    private static readonly DateTime Start = new(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);

    private WatchEvent Event(string log, string provider, int id, DateTime time, string? message = null, Dictionary<string, string>? data = null) => new()
    {
        Log = log,
        Provider = provider,
        Id = id,
        Time = time,
        RecordId = ++recordId,
        Message = message,
        Data = data ?? [],
    };

    private WatchEvent Boot(DateTime time, double seconds, double main) => Event(WatchRule.BootLog, "Microsoft-Windows-Diagnostics-Performance", 100, time, data: new()
    {
        ["BootTime"] = (seconds * 1000).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["MainPathBootTime"] = (main * 1000).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["BootPostBootTime"] = ((seconds - main) * 1000).ToString(System.Globalization.CultureInfo.InvariantCulture),
    });

    private static WatchRule Crashes() => new()
    {
        Id = "services.crashes",
        Title = "Crashes",
        Explain = "{count} in {window}, latest {last}.",
        When = new RuleEvents { Log = "System", Provider = "Service Control Manager", Ids = [7031], Count = 3, WithinHours = 24, UnlessMessage = ["harmless"] },
    };

    private static WatchRule BootRule() => new() { Id = "startup.boot-regression", Title = "Slow boot", Kind = "boot_regression", Explain = "x", Boot = new RuleBoot() };

    private static WatchRule DriverChange() => new()
    {
        Id = "drivers.driver-installed",
        Title = "Driver",
        Kind = "change",
        When = new RuleEvents { Log = "System", Provider = "Microsoft-Windows-UserPnp", Ids = [20001] },
    };

    [Fact]
    public void EveryRuleInThePacksLoads()
    {
        var problems = new List<string>();

        var rules = WatchRule.LoadAll(Packs(), problems);

        Assert.Empty(problems);
        Assert.Contains(rules, r => r.Id == "startup.boot-regression" && r.Kind == "boot_regression");
        Assert.True(rules.Count >= 10);
    }

    [Fact]
    public void ExplainsWhatIsWrongWithARule()
    {
        var rule = new WatchRule { Id = "other.thing", Title = "", Kind = "poll", Severity = "loud", When = new RuleEvents { Log = "Security", Ids = [] } };

        var problems = string.Join("\n", rule.Problems("repair"));

        Assert.Contains("must start with the pack name", problems, StringComparison.Ordinal);
        Assert.Contains("title is required", problems, StringComparison.Ordinal);
        Assert.Contains("kind is events", problems, StringComparison.Ordinal);
        Assert.Contains("severity is", problems, StringComparison.Ordinal);
        Assert.Contains("when.ids", problems, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildsTheEventLogQuery() =>
        Assert.Equal("*[System[Provider[@Name='Service Control Manager'] and (EventID=7031) and TimeCreated[timediff(@SystemTime) <= 2592000000]]]", Crashes().XPath(30));

    [Fact]
    public void RaisesOneFindingWhenEnoughEventsFallInTheWindow()
    {
        var engine = new RulesEngine([Crashes()], new WatchStore(folder));

        Assert.Empty(engine.Process(Event("System", "Service Control Manager", 7031, Start)));
        Assert.Empty(engine.Process(Event("System", "Service Control Manager", 7031, Start.AddHours(1), "a harmless stop")));
        Assert.Empty(engine.Process(Event("System", "Service Control Manager", 7031, Start.AddHours(2))));
        var finding = Assert.Single(engine.Process(Event("System", "Service Control Manager", 7031, Start.AddHours(3))));
        Assert.Empty(engine.Process(Event("System", "Service Control Manager", 7031, Start.AddHours(4)))); // same window: no repeat

        Assert.StartsWith("3 in 24 hours, latest ", finding.Explanation, StringComparison.Ordinal);
        Assert.Equal("services.crashes", finding.Rule);
    }

    /// <summary>A blue screen that wrote no dump has no report of its own, so the restart's event is the only place for its code.</summary>
    [Fact]
    public void AnUncleanRestartNamesTheBlueScreenBehindIt()
    {
        var rule = WatchRule.LoadAll(Packs(), []).Single(r => r.Id == "repair.unexpected-shutdown");
        var engine = new RulesEngine([rule], new WatchStore(folder));

        var crash = Assert.Single(engine.Process(Event("System", "Microsoft-Windows-Kernel-Power", 41, Start, data: new() { ["BugcheckCode"] = "159" })));
        Assert.Contains("blue screen 0x9F DRIVER_POWER_STATE_FAILURE", crash.Explanation, StringComparison.Ordinal);

        var power = Assert.Single(engine.Process(Event("System", "Microsoft-Windows-Kernel-Power", 41, Start.AddDays(3), data: new() { ["BugcheckCode"] = "0" })));
        Assert.Contains("(no blue screen)", power.Explanation, StringComparison.Ordinal);
    }

    /// <summary>Starting a Hyper-V VM writes disk 51 for its virtual disk. The PC's own drive is fine then.</summary>
    [Fact]
    public void AVirtualDiskIsNotAFailingDrive()
    {
        var rule = WatchRule.LoadAll(Packs(), []).Single(r => r.Id == "repair.disk-errors");
        List<Finding> Seen(int id, int disk, params int[]? physical) => new RulesEngine([rule], new WatchStore(Path.Combine(folder, Guid.NewGuid().ToString("N"))), () => physical?.ToHashSet())
            .Process(Event("System", "disk", id, Start, $@"An error was detected on device \Device\Harddisk{disk}\DR2 during a paging operation."));

        Assert.Empty(Seen(51, 1, 0));
        Assert.Single(Seen(51, 0, 0));
        Assert.Single(Seen(153, 1, 0)); // a drive that dropped out retries first
        Assert.Single(Seen(51, 1, null)); // the disks can't be read: better a warning too many
    }

    [Fact]
    public void ForgetsOldEventsWhileItRuns()
    {
        var clock = Start;
        var store = new WatchStore(folder, () => clock);
        string[] Saved() => File.ReadAllLines(Path.Combine(folder, "events.jsonl"));
        store.Add(Event("System", "Old", 1, Start) with { RecordId = 1 });

        clock = Start.AddDays(20);
        store.Add(Event("System", "Middle", 1, clock) with { RecordId = 2 });
        Assert.Equal(2, store.Events.Count);

        clock = Start.AddDays(WatchStore.KeepDays + 1);
        store.Add(Event("System", "New", 1, clock) with { RecordId = 3 });

        Assert.Equal(["Middle", "New"], store.Events.Select(e => e.Provider));
        Assert.Equal(2, Saved().Length); // the file too, each event once
        Assert.Equal(3, store.Bookmark("System"));
    }

    [Fact]
    public void IgnoresEventsFromOtherProvidersAndRepeats()
    {
        var store = new WatchStore(folder);
        var engine = new RulesEngine([Crashes()], store);
        var e = Event("System", "Some-Other-Provider", 7031, Start);

        engine.Process(e);
        engine.Process(Event("System", "Service Control Manager", 7031, Start) with { RecordId = 99 });
        engine.Process(Event("System", "Service Control Manager", 7031, Start) with { RecordId = 99 });

        Assert.Single(store.Events);
        Assert.Equal(99, store.Bookmark("System"));
    }

    [Fact]
    public void ExplainsASlowBootWithWhatSlowedItAndWhatChanged()
    {
        var engine = new RulesEngine([BootRule(), DriverChange()], new WatchStore(folder));
        for (var i = 0; i < 10; i++)
            Assert.Empty(engine.Process(Boot(Start.AddDays(i), 60 + i, 20)));

        engine.Process(Event("System", "Microsoft-Windows-UserPnp", 20001, Start.AddDays(9.5), "Driver Management concluded the process to install driver netwtw10.inf."));
        var slowBoot = Start.AddDays(10);
        var finding = Assert.Single(engine.Process(Boot(slowBoot, 300, 260)));
        Assert.Contains("took 300 seconds; usually it takes 65", finding.Explanation, StringComparison.Ordinal);
        Assert.Contains("Most of the extra time was before sign-in", finding.Explanation, StringComparison.Ordinal);
        Assert.Contains("install driver netwtw10.inf", finding.Explanation, StringComparison.Ordinal);

        // The details Windows logs with the boot re-explain the same finding.
        var updated = Assert.Single(engine.Process(Event(WatchRule.BootLog, "Microsoft-Windows-Diagnostics-Performance", 102, slowBoot.AddSeconds(1), data: new() { ["FriendlyName"] = "Intel Wi-Fi", ["DegradationTime"] = "41000" })));
        Assert.Equal(finding.Key, updated.Key);
        Assert.Contains("Intel Wi-Fi (driver, +41 s)", updated.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void LeavesNormalBootsAndShortHistoryAlone()
    {
        var engine = new RulesEngine([BootRule()], new WatchStore(folder));

        Assert.Empty(engine.Process(Boot(Start, 60, 20)));
        Assert.Empty(engine.Process(Boot(Start.AddDays(1), 500, 400))); // only one boot before: nothing is usual yet
        for (var i = 2; i < 12; i++)
            engine.Process(Boot(Start.AddDays(i), 60, 20));
        Assert.Empty(engine.Process(Boot(Start.AddDays(12), 85, 30))); // slower, but under 1.5 times
    }

    [Fact]
    public void KeepsEventsFindingsAndBookmarksAcrossRestarts()
    {
        var engine = new RulesEngine([Crashes()], new WatchStore(folder));
        for (var i = 0; i < 3; i++)
            engine.Process(Event("System", "Service Control Manager", 7031, DateTime.UtcNow.AddHours(-3 + i)));

        var reopened = new WatchStore(folder);

        Assert.Equal(3, reopened.Events.Count);
        Assert.Single(reopened.Findings);
        Assert.Equal(3, reopened.Bookmark("System"));
        Assert.Single(WatchStore.ReadFindings(folder));
    }

    private static WatchEvent SystemEvent(long recordId, DateTime time) => new()
    {
        Time = time,
        Log = "System",
        Provider = "Service Control Manager",
        Id = 7031,
        RecordId = recordId,
    };

    [Fact]
    public void ResettingALogForgetsItsEventsAndBookmark()
    {
        var store = new WatchStore(folder);
        var time = DateTime.UtcNow.AddHours(-2);
        store.Add(SystemEvent(100, time));

        store.ResetLog("System");

        Assert.Equal(0, store.Bookmark("System"));
        Assert.DoesNotContain(store.Events, e => e.Log == "System");
        Assert.True(store.Add(SystemEvent(5, time.AddHours(1))));
    }

    [Fact]
    public void ARepeatedRecordIdWithANewTimeMeansTheLogWasCleared()
    {
        var store = new WatchStore(folder);
        var time = DateTime.UtcNow.AddDays(-2);
        store.Add(SystemEvent(5, time));

        Assert.True(store.Add(SystemEvent(5, time.AddDays(1))));
        Assert.Equal(time.AddDays(1), Assert.Single(store.Events).Time);
    }

    [Fact]
    public void ALiveClearKeepsTheEventsStoredSinceTheClear()
    {
        var store = new WatchStore(folder);
        var time = DateTime.UtcNow.AddDays(-5);
        store.Add(SystemEvent(10, time));
        store.Add(SystemEvent(1, time.AddDays(1)));
        store.Add(SystemEvent(2, time.AddDays(1)));

        Assert.True(store.Add(SystemEvent(10, time.AddDays(2))));
        Assert.Equal(
            [(1L, time.AddDays(1)), (2L, time.AddDays(1)), (10L, time.AddDays(2))],
            store.Events.Where(e => e.Log == "System").Select(e => (e.RecordId, e.Time)).OrderBy(x => x.RecordId));
        Assert.Equal(10, store.Bookmark("System"));
    }

    [Fact]
    public void ALiveClearKeepsLaterPostClearEventsDeliveredBeforeTheCollision()
    {
        var store = new WatchStore(folder);
        var time = DateTime.UtcNow.AddDays(-5);
        store.Add(SystemEvent(10, time));
        store.Add(SystemEvent(11, time.AddDays(1).AddMinutes(1)));

        Assert.True(store.Add(SystemEvent(10, time.AddDays(1))));
        Assert.Equal(
            [(10L, time.AddDays(1)), (11L, time.AddDays(1).AddMinutes(1))],
            store.Events.Where(e => e.Log == "System").Select(e => (e.RecordId, e.Time)).OrderBy(x => x.RecordId));
        Assert.DoesNotContain(store.Events, e => e.RecordId == 10 && e.Time == time);
    }

    [Fact]
    public void TheSameEventTwiceIsStillOneEvent()
    {
        var store = new WatchStore(folder);
        var time = DateTime.UtcNow.AddDays(-2);
        store.Add(SystemEvent(5, time));

        Assert.False(store.Add(SystemEvent(5, time)));
    }

    [Fact]
    public void ScansThisPcsHistoryWithoutProblems()
    {
        var report = WatcherScan.Scan(Packs(), days: 7);

        Assert.Equal("history scan", report.Source);
        Assert.True(report.Rules >= 10);
        Assert.DoesNotContain(report.Notes, n => n.Contains("Rule problem", StringComparison.Ordinal));
    }
}
