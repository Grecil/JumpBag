using Agent.Engine;

namespace Agent.Core.Tests;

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
}
