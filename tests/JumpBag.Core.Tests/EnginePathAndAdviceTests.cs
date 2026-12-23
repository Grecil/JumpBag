using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>Group undo matches single undo outcomes, and interrupted undos give advice that actually works.</summary>
[Collection("JUMPBAG_JOURNAL")] // one test sets that variable
public sealed class EnginePathAndAdviceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-engine-advice", Guid.NewGuid().ToString("N"));

    public EnginePathAndAdviceTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private static JournalEntry Entry(string id, int minute, string outcome, string? undoOf = null) => new()
    {
        Id = id,
        ActionId = "demo.flag.set",
        Started = T0.AddMinutes(minute),
        Outcome = outcome,
        UndoOf = undoOf,
    };

    [Fact]
    public void GroupUndoIncludesSameUndoableOutcomesAsSingleUndo()
    {
        var entries = new[]
        {
            Entry("a", 1, Outcomes.Committed),
            Entry("b", 2, Outcomes.InterruptedResolved),
            Entry("c", 3, Outcomes.Interrupted),
            Entry("d", 4, Outcomes.RollbackFailed),
            Entry("e", 5, Outcomes.RolledBack),
            Entry("f", 6, Outcomes.Refused),
        };

        var plan = GroupUndo.Plan("a", entries);

        Assert.Equal(["d", "c", "b", "a"], plan.ToUndo.Select(i => i.Entry.Id));
    }

    [Fact]
    public void InterruptedUndoDoesNotAdviseUndoingTheUndo()
    {
        var journal = new Journal(Path.Combine(root, "journal"));
        journal.Save(Entry("orig-1", 1, Outcomes.Committed));
        journal.Save(Entry("undo-1", 2, Outcomes.Applying, undoOf: "orig-1"));

        var interrupted = Assert.Single(journal.MarkInterrupted());

        Assert.Equal("undo-1", interrupted.Id);
        Assert.DoesNotContain("jumpbag undo undo-1", interrupted.Error, StringComparison.Ordinal);
        Assert.Contains("jumpbag undo orig-1", interrupted.Error, StringComparison.Ordinal);
        Assert.Contains("jumpbag journal resolve undo-1", interrupted.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInterruptedIrreversibleChangeIsNotSentToUndo()
    {
        var entry = Entry("sfc-1", 1, Outcomes.Interrupted);
        entry.Irreversible = true;

        var advice = Journal.HowToSettle(entry);

        Assert.DoesNotContain("jumpbag undo", advice, StringComparison.Ordinal); // undo refuses an irreversible change
        Assert.Contains("jumpbag journal resolve sfc-1", advice, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInterruptedRollbackSaysHowToFinishItOrGoBack()
    {
        var entry = Entry("roll-1", 1, Outcomes.Interrupted);
        entry.ActionId = JumpBag.Engine.Checkpoints.TimeMachine.RollbackActionId;
        entry.Parameters = new Dictionary<string, string> { ["checkpoint"] = "cp-1", ["before"] = "cp-2" };

        var advice = Journal.HowToSettle(entry);

        Assert.DoesNotContain("jumpbag undo", advice, StringComparison.Ordinal); // refused for a rollback
        Assert.Contains("jumpbag rollback cp-1", advice, StringComparison.Ordinal);
        Assert.Contains("jumpbag rollback cp-2", advice, StringComparison.Ordinal);
    }

    [Fact]
    public void JournalDefaultDirectoryMakesRelativeEnvVarAbsolute()
    {
        var previous = Environment.GetEnvironmentVariable("JUMPBAG_JOURNAL");
        try
        {
            Environment.SetEnvironmentVariable("JUMPBAG_JOURNAL", @"relative\journal-dir");
            Assert.True(Path.IsPathFullyQualified(Journal.DefaultDirectory));
        }
        finally
        {
            Environment.SetEnvironmentVariable("JUMPBAG_JOURNAL", previous);
        }
    }

    [Fact]
    public void CliAcceptsRelativeJournalAndPacksPaths()
    {
        var relJournal = Path.Combine(root, "rel-journal");
        var relPacks = Path.Combine(root, "rel-packs");
        Directory.CreateDirectory(relPacks);
        var journal = new Journal(relJournal);
        journal.Save(Entry("rel-1", 1, Outcomes.Committed));

        var result = ProcessRunner.Run(
            "dotnet",
            [JournalDurabilityTests.FindCliDll(), "journal", "--journal", "rel-journal", "--packs", "rel-packs"],
            TimeSpan.FromSeconds(30),
            workingDirectory: root)!;

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("rel-1", result.Output, StringComparison.Ordinal);
    }

    /// <summary>The first thing anyone tries. It must never run the command.</summary>
    [Fact]
    public void HelpForACommandShowsItsPart()
    {
        var result = ProcessRunner.Run("dotnet", [JournalDurabilityTests.FindCliDll(), "undo", "--since", "x", "--help"], TimeSpan.FromSeconds(30), workingDirectory: root)!;
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("jumpbag undo --since <entry>", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("jumpbag checkup", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void SuggestedCommandsKeepTheFoldersTheCommandWasGiven()
    {
        string Run(params string[] args)
        {
            var result = ProcessRunner.Run("dotnet", [JournalDurabilityTests.FindCliDll(), .. args], TimeSpan.FromSeconds(30), workingDirectory: root)!;
            return result.Output + result.Error;
        }

        Directory.CreateDirectory(Path.Combine(root, "packs"));
        var journal = Path.Combine(root, "my journal");
        new Journal(journal).Save(Entry("rel-1", 1, Outcomes.Committed));

        var given = $" --journal \"{journal}\" --packs \"{Path.Combine(root, "packs")}\"";
        Assert.Contains($"'jumpbag journal{given}' lists them", Run("undo", "--since", "missing", "--journal", @"my journal\", "--packs", "packs"), StringComparison.Ordinal);

        // A recipe's own text is shown as it runs. The commands to run next get the folders, the checkpoints' too.
        var recipe = Directory.CreateDirectory(Path.Combine(root, "recipe")).FullName;
        File.WriteAllText(Path.Combine(recipe, "recipe.yaml"), "title: Test\nsteps:\n  - ps: \"cmd /c 'jumpbag run a.b'\"\n");
        var shown = Run("recipe", "show", recipe, "--journal", journal, "--packs", "packs", "--checkpoints", @"C:\");
        Assert.Contains("| cmd /c 'jumpbag run a.b'", shown, StringComparison.Ordinal);
        Assert.Contains($"'jumpbag recipe apply{given} --checkpoints \"C:\\\\\" ", shown, StringComparison.Ordinal);
    }
}

/// <summary>Tests that set JUMPBAG_JOURNAL run alone: other tests start programs that inherit it.</summary>
[CollectionDefinition("JUMPBAG_JOURNAL", DisableParallelization = true)]
public sealed class JournalVariableCollection;
