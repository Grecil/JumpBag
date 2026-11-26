using System.Text.Json.Nodes;
using JumpBag.Core.Packs;
using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>Undo never wipes a later change to the same thing, and the vocabulary only promises what the engine does.</summary>
public sealed class UndoSafetyTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-undo-tests", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagUndoTests\{Guid.NewGuid():N}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        if (Directory.Exists(scratch))
            Directory.Delete(scratch, recursive: true);
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    private TransactionEngine Engine() => new(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());

    private JournalEntry Set(TransactionEngine engine, string name, string value)
    {
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = $@"HKCU:\{keySubpath}", ["name"] = name, ["type"] = "String", ["value"] = value },
            new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);
        Thread.Sleep(20); // distinct start times
        return run;
    }

    private string? Read(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keySubpath);
        return key?.GetValue(name) as string;
    }

    [Fact]
    public void RefusesToUndoAChangeThatALaterChangeBuiltOn()
    {
        var engine = Engine();
        var first = Set(engine, "Flag", "one");
        var second = Set(engine, "Flag", "two");

        var ex = Assert.Throws<EngineException>(() => engine.Undo(first.Id, new RunRequest(Approved: true)));

        Assert.Contains(second.Id, ex.Message, StringComparison.Ordinal);
        Assert.Equal("two", Read("Flag")); // nothing was touched
    }

    [Fact]
    public void UndoesInOrderNewestFirst()
    {
        var engine = Engine();
        var first = Set(engine, "Flag", "one");
        var second = Set(engine, "Flag", "two");

        Assert.Equal(Outcomes.Undone, engine.Undo(second.Id, new RunRequest(Approved: true)).Outcome);
        Assert.Equal("one", Read("Flag"));
        Assert.Equal(Outcomes.Undone, engine.Undo(first.Id, new RunRequest(Approved: true)).Outcome);
        Assert.Null(Read("Flag"));
    }

    [Fact]
    public void ChangesToDifferentThingsUndoInAnyOrder()
    {
        var engine = Engine();
        var first = Set(engine, "One", "1");
        Set(engine, "Two", "2");

        Assert.Equal(Outcomes.Undone, engine.Undo(first.Id, new RunRequest(Approved: true)).Outcome);
        Assert.Null(Read("One"));
        Assert.Equal("2", Read("Two"));
    }

    [Fact]
    public void ScriptCapturesMatchByFunctionAndTheParametersItReceives()
    {
        var engine = Engine();
        JournalEntry Entry(string action, string pack, string reference, Dictionary<string, string> parameters) => new()
        {
            ActionId = action,
            Pack = pack,
            Parameters = parameters,
            Captured = [new CapturedState("script", JsonValue.Create(reference), new JsonObject())],
        };

        var takeA = engine.Targets(Entry("permissions.ownership.take", "permissions", "permissions.ps1#GetSecurity", new() { ["path"] = @"D:\Old" })).Single();
        var takeB = engine.Targets(Entry("permissions.ownership.take", "permissions", "permissions.ps1#GetSecurity", new() { ["path"] = @"D:\Other" })).Single();
        var add = engine.Targets(Entry("keyboard.layout.add", "keyboard", "keyboard.ps1#GetLayouts", new() { ["language"] = "en-US", ["layout"] = "0409:00020409" })).Single();
        var remove = engine.Targets(Entry("keyboard.layout.remove", "keyboard", "keyboard.ps1#GetLayouts", new() { ["layout"] = "0409:00000409" })).Single();

        Assert.NotEqual(takeA, takeB); // different folders
        Assert.Equal(add, remove); // both save and restore the whole language list
    }

    [Fact]
    public void TheVocabularyOnlyNamesStepsTheEngineImplements()
    {
        Assert.Empty(Vocabulary.CaptureProviders.Except(StepRunner.Captures));
        Assert.Empty(Vocabulary.Checks.Except(StepRunner.Checks));
        Assert.Empty(Vocabulary.Preconditions.Except(StepRunner.Preconditions));
    }
}
