using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>
/// Journal entries are checked against the action on undo: a declarative tweak puts back only the values it
/// writes, whatever the saved state says.
/// </summary>
public sealed class SecurityTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-security-tests", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagSecurityTests\{Guid.NewGuid():N}";

    public SecurityTests() => Directory.CreateDirectory(scratch);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath + "-other", throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void UndoRestoresOnlyTheValuesATweakWrites()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", $$"""
                id: demo.flag.set
                version: 1.0.0
                title: Set a flag
                tier: auto-undo
                elevation: none
                reboot: none
                touches: [registry]
                set_registry:
                  - path: 'HKCU:\{{keySubpath}}'
                    name: Flag
                    type: DWord
                    value: '1'
                """);
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var engine = new TransactionEngine(ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!), journal, TestEngineOptions.Safe());
        var run = engine.Run("demo.flag.set", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);

        // Someone edits the saved state to point at a value the action never writes.
        var entry = journal.Load(run.Id)!;
        entry.Captured[0].Args!["path"] = $@"HKCU:\{keySubpath}-other";
        journal.Save(entry);

        var undo = engine.Undo(run.Id, new RunRequest(Approved: true));

        Assert.NotEqual(Outcomes.Undone, undo.Outcome);
        Assert.Contains(undo.Steps, s => s.Detail.Contains("doesn't write", StringComparison.Ordinal));
        using var other = Registry.CurrentUser.OpenSubKey(keySubpath + "-other");
        Assert.Null(other);
    }
}
