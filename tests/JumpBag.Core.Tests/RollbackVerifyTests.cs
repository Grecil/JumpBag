using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>When a rollback script throws, the engine still checks the saved states before setting a safety stop.</summary>
public sealed class RollbackVerifyTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-rollback-verify", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagTest-{Guid.NewGuid():N}";
    private string KeyPath => $@"HKCU:\{keySubpath}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private (TransactionEngine Engine, Journal Journal) Setup(string captureBlock, string applyBody, string rollbackBody)
    {
        var pack = Path.Combine(root, "packs", "test");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flag.set.yaml"), $"""
            id: test.flag.set
            version: 1.0.0
            title: Test rollback check
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-Item, Out-Null]
            {captureBlock}
            apply: flag.ps1#Apply
            verify:
              - registry_value_equals: {"{"} path: '{KeyPath}', name: Flag, value: expected {"}"}
            rollback: flag.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "flag.ps1"), $$"""
            function Apply {
                {{applyBody}}
            }
            function Rollback {
                param($Captured)
                {{rollbackBody}}
            }
            """);
        File.WriteAllText(Path.Combine(pack, "tests", "flag.Tests.ps1"), "Describe 'x' { }");

        var catalog = ActionCatalog.Load(Path.Combine(root, "packs"));
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(root, "journal"));
        return (new TransactionEngine(catalog, journal, TestEngineOptions.Safe()), journal);
    }

    [Fact]
    public void RollsBackWithoutSafetyStopWhenNothingChangedAndRollbackThrows()
    {
        var (engine, journal) = Setup(
            $"capture:\n  - registry_value: {{ path: '{KeyPath}', name: Flag }}",
            "throw 'apply failed before changing anything'",
            "throw 'nothing to undo'");

        var run = engine.Run("test.flag.set", new Dictionary<string, string>(), new RunRequest());

        Assert.Equal(Outcomes.RolledBack, run.Outcome);
        Assert.Null(journal.SafetyStop);
        Assert.Contains(run.Steps, s => s is { Phase: "rollback", Ok: false } && s.Detail.Contains("nothing to undo", StringComparison.Ordinal));
        Assert.Contains(run.Steps, s => s is { Phase: "rollback-check", Ok: true });
    }

    [Fact]
    public void RollsBackWithoutSafetyStopWhenRollbackRestoresThenThrows()
    {
        var (engine, journal) = Setup(
            $"capture:\n  - registry_value: {{ path: '{KeyPath}', name: Flag }}",
            $"New-Item -Path '{KeyPath}' -Force | Out-Null; Set-ItemProperty -Path '{KeyPath}' -Name Flag -Value 'changed'",
            $"if (Test-Path -Path '{KeyPath}') {{ Remove-Item -Path '{KeyPath}' -Recurse -Force }}; throw 'cleanup error'");

        var run = engine.Run("test.flag.set", new Dictionary<string, string>(), new RunRequest());

        Assert.Equal(Outcomes.RolledBack, run.Outcome);
        Assert.Null(journal.SafetyStop);
        Assert.Contains(run.Steps, s => s is { Phase: "rollback", Ok: false } && s.Detail.Contains("cleanup error", StringComparison.Ordinal));
        Assert.Contains(run.Steps, s => s is { Phase: "rollback-check", Ok: true });
    }

    [Fact]
    public void KeepsFailureAndSafetyStopWhenNothingWasCapturedAndRollbackThrows()
    {
        var (engine, journal) = Setup(
            $"capture:\n  - registry_value: {{ path: '{KeyPath}', name: Flag }}",
            "throw 'apply failed'",
            "throw 'rollback threw'");
        journal.Save(new JournalEntry
        {
            Id = "no-capture-1",
            ActionId = "test.flag.set",
            ActionVersion = "1.0.0",
            Started = DateTimeOffset.UtcNow,
            Outcome = Outcomes.Committed,
            Captured = [],
        });

        var undo = engine.Undo("no-capture-1", new RunRequest());

        Assert.Equal(Outcomes.RollbackFailed, undo.Outcome);
        Assert.NotNull(journal.SafetyStop);
    }
}
