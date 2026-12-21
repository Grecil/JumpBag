using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>An action that ended as rollback failed can be undone again while leaving the safety stop for the person to clear.</summary>
public sealed class RollbackRetryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-rollback-retry", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagTest-{Guid.NewGuid():N}";
    private string KeyPath => $@"HKCU:\{keySubpath}";
    private string BlockerPath => Path.Combine(root, "block-rollback");

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private (TransactionEngine Engine, Journal Journal) Setup()
    {
        var pack = Path.Combine(root, "packs", "test");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flag.set.yaml"), $"""
            id: test.flag.set
            version: 1.0.0
            title: Test rollback retry
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-Item, Out-Null]
            capture:
              - registry_value: {"{"} path: '{KeyPath}', name: Flag {"}"}
            apply: flag.ps1#Apply
            verify:
              - registry_value_equals: {"{"} path: '{KeyPath}', name: Flag, value: expected {"}"}
            rollback: flag.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "flag.ps1"), $$"""
            function Apply {
                New-Item -Path '{{KeyPath}}' -Force | Out-Null
                Set-ItemProperty -Path '{{KeyPath}}' -Name Flag -Value 'changed'
            }
            function Rollback {
                param($Captured)
                # The engine puts the value back before this runs. A blocked rollback leaves the PC changed.
                if (Test-Path -LiteralPath '{{BlockerPath}}') {
                    New-Item -Path '{{KeyPath}}' -Force | Out-Null
                    Set-ItemProperty -Path '{{KeyPath}}' -Name Flag -Value 'changed'
                    throw 'blocked right now'
                }
                if (Test-Path -Path '{{KeyPath}}') { Remove-Item -Path '{{KeyPath}}' -Recurse -Force }
            }
            """);
        File.WriteAllText(Path.Combine(pack, "tests", "flag.Tests.ps1"), "Describe 'x' { }");

        var catalog = ActionCatalog.Load(Path.Combine(root, "packs"));
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(root, "journal"));
        return (new TransactionEngine(catalog, journal, TestEngineOptions.Safe()), journal);
    }

    [Fact]
    public void RetryUndoOnRollbackFailedRestoresStateAndKeepsSafetyStopWithClearAdvice()
    {
        var (engine, journal) = Setup();
        File.WriteAllText(BlockerPath, "block");
        var failed = engine.Run("test.flag.set", new Dictionary<string, string>(), new RunRequest());
        Assert.Equal(Outcomes.RollbackFailed, failed.Outcome);
        Assert.NotNull(journal.SafetyStop);

        File.Delete(BlockerPath);
        var retry = engine.Undo(failed.Id, new RunRequest());

        Assert.Equal(Outcomes.Undone, retry.Outcome);
        Assert.Null(Registry.CurrentUser.OpenSubKey(keySubpath));
        Assert.Equal(retry.Id, journal.Load(failed.Id)!.UndoneBy);
        Assert.NotNull(journal.SafetyStop);
        Assert.Contains(retry.Steps, s =>
            s.Detail.Contains("jumpbag safety-stop clear", StringComparison.Ordinal));
    }

    [Fact]
    public void RetryingAFailedUndoAdvisesOriginalEntryId()
    {
        var (engine, journal) = Setup();
        var original = new JournalEntry
        {
            Id = "orig-1",
            ActionId = "test.flag.set",
            ActionVersion = "1.0.0",
            Started = DateTimeOffset.UtcNow.AddMinutes(-2),
            Outcome = Outcomes.Committed,
        };
        var failedUndo = new JournalEntry
        {
            Id = "undo-1",
            UndoOf = "orig-1",
            ActionId = "test.flag.set",
            ActionVersion = "1.0.0",
            Started = DateTimeOffset.UtcNow.AddMinutes(-1),
            Outcome = Outcomes.RollbackFailed,
        };
        journal.Save(original);
        journal.Save(failedUndo);

        var ex = Assert.Throws<EngineException>(() => engine.Undo("undo-1", new RunRequest()));

        Assert.Contains("jumpbag undo orig-1", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Run the action again", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RetryingAnUndoThatWasCutShortStopsItBlockingOtherChanges()
    {
        var (engine, journal) = Setup();
        journal.Save(new JournalEntry { Id = "orig-2", ActionId = "test.flag.set", ActionVersion = "1.0.0", Started = DateTimeOffset.UtcNow.AddMinutes(-2), Outcome = Outcomes.Committed });
        journal.Save(new JournalEntry { Id = "undo-2", UndoOf = "orig-2", ActionId = "test.flag.set", ActionVersion = "1.0.0", Started = DateTimeOffset.UtcNow.AddMinutes(-1) });
        Assert.Equal("undo-2", Assert.Single(engine.CheckInterrupted()).Id);

        var retry = engine.Undo("orig-2", new RunRequest());

        Assert.Equal(Outcomes.Undone, retry.Outcome);
        Assert.Empty(engine.CheckInterrupted());
    }
}
