using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>The journal lists changes in the order they happened, even when the time zone changed between them.</summary>
public sealed class JournalOrderTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "agent-journal-order-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void ListsByWhenChangesStartedNotByTheirLocalTimeIds()
    {
        var journal = new Journal(folder);
        // Set at 09:09 India time; undone a second later after the zone had become UTC, so its id reads 03:39.
        journal.Save(new JournalEntry { Id = "20261125-090927-aaaaaa", ActionId = "time.zone.set", Started = new DateTimeOffset(2026, 11, 25, 9, 9, 27, TimeSpan.FromMinutes(330)) });
        journal.Save(new JournalEntry { Id = "20261125-033929-bbbbbb", ActionId = "time.zone.set", Started = new DateTimeOffset(2026, 11, 25, 3, 39, 29, TimeSpan.Zero) });

        var entries = journal.List(max: 1);

        Assert.Equal("20261125-033929-bbbbbb", Assert.Single(entries).Id);
    }

    private static JournalEntry Entry(string id, int minutesAgo, string outcome = Outcomes.Committed) => new()
    {
        Id = id,
        ActionId = "demo.flag.set",
        Outcome = outcome,
        Started = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
    };

    [Fact]
    public void StaysExactWhenAnOldEntryWasRewrittenLater()
    {
        var journal = new Journal(folder);
        for (var i = 10; i >= 1; i--)
        {
            journal.Save(Entry($"e{i:00}", minutesAgo: i * 10));
            File.SetLastWriteTimeUtc(Path.Combine(folder, $"e{i:00}.json"), DateTime.UtcNow.AddMinutes(-i * 10));
        }

        // The oldest entry is saved again now (as an undo does to the change it undid).
        journal.Save(journal.Load("e10")!);

        Assert.Equal(["e01", "e02", "e03"], journal.List(max: 3).Select(e => e.Id));
        Assert.Equal(["e02", "e01"], journal.Since(DateTimeOffset.UtcNow.AddMinutes(-25)).Select(e => e.Id));
    }

    [Fact]
    public void SkipsTheBootTrialStateThatSharesTheFolder()
    {
        // A boot trial keeps BOOT-TRIAL.json beside the entries. Read as an entry it had no start time, so
        // listing the journal threw once the list was full (seen in a VM after "hypervisor off" was kept),
        // and it looked like a change still being applied.
        var journal = new Journal(folder);
        journal.Save(Entry("e02", minutesAgo: 20));
        journal.Save(Entry("e01", minutesAgo: 10));
        File.SetLastWriteTimeUtc(Path.Combine(folder, "e02.json"), DateTime.UtcNow.AddMinutes(-20));
        File.SetLastWriteTimeUtc(Path.Combine(folder, "e01.json"), DateTime.UtcNow.AddMinutes(-10));
        File.WriteAllText(BootTrial.StatePath(folder), """{"original":"{1}","trial":"{2}","description":"hypervisor off","kept":true}""");

        Assert.Equal(["e01", "e02"], journal.List(max: 2).Select(e => e.Id));
        Assert.Equal(["e01", "e02"], journal.List(int.MaxValue).Select(e => e.Id));
        Assert.Equal(["e02", "e01"], journal.Since(DateTimeOffset.UtcNow.AddHours(-1)).Select(e => e.Id));
        Assert.Empty(journal.MarkInterrupted());
    }

    [Fact]
    public void ListsEveryEntryNewestFirstWithoutALimit()
    {
        var journal = new Journal(folder);
        foreach (var i in Enumerable.Range(1, 300).OrderBy(_ => Random.Shared.Next()))
            journal.Save(Entry($"e{i:000}", minutesAgo: i));

        var expected = Enumerable.Range(1, 300).Select(i => $"e{i:000}").ToList();
        Assert.Equal(expected, journal.List(int.MaxValue).Select(e => e.Id));
        Assert.Equal(expected.Take(5), journal.List(5).Select(e => e.Id));
    }

    [Fact]
    public void FindsInterruptedChangesThroughMarkers()
    {
        var journal = new Journal(folder);
        journal.Save(Entry("done", 20));
        journal.Save(Entry("crashed", 10, Outcomes.Applying));

        var interrupted = journal.MarkInterrupted();

        Assert.Equal("crashed", Assert.Single(interrupted).Id);
        Assert.Equal(Outcomes.Interrupted, journal.Load("crashed")!.Outcome);
        var resolved = journal.Load("crashed")!;
        resolved.Outcome = Outcomes.InterruptedResolved;
        journal.Save(resolved);
        Assert.Empty(journal.MarkInterrupted());
    }

    [Fact]
    public void AJournalFromBeforeMarkersIsScannedOnce()
    {
        var journal = new Journal(folder);
        journal.Save(Entry("crashed", 10, Outcomes.Applying));
        Directory.Delete(Path.Combine(folder, "open"), recursive: true); // as an older version left it

        Assert.Equal("crashed", Assert.Single(journal.MarkInterrupted()).Id);
        Assert.True(File.Exists(Path.Combine(folder, "open", "crashed")));
    }
}
