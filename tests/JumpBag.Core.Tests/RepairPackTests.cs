using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>The repair pack against the real engine. Only reads: SFC, DISM and the cache reset aren't run here.</summary>
public sealed class RepairPackTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-repair-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    private static object? Call(string actionId, string function)
    {
        var action = ActionCatalog.Load(Packs()).Find(actionId)!;
        using var session = new ScriptSession();
        return session.Invoke(Path.Combine(action.ActionsDirectory, "repair.ps1"), function, new Dictionary<string, object?>(), action.Manifest.Commands).LastOrDefault();
    }

    [Theory]
    [InlineData("repair.dism-restorehealth")]
    [InlineData("repair.sfc")]
    [InlineData("repair.wu-cache.reset")]
    public void EveryActionPlansCleanly(string actionId)
    {
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var plan = engine.Plan(actionId, new Dictionary<string, string>());

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
    }

    [Fact]
    public void TheCbsLogIsReadInsideTheLockedDownSession()
    {
        // True when SFC reported nothing unrepairable in the last three hours; it throws with advice otherwise.
        try
        {
            Assert.Equal(true, Call("repair.sfc", "TestSystemFilesRepaired"));
        }
        catch (ScriptFailedException ex) when (ex.Message.Contains("could not repair", StringComparison.Ordinal))
        {
        }
    }

    [Fact]
    public void TheUpdateCacheStateIsReadInsideTheLockedDownSession()
    {
        var state = Assert.IsType<System.Collections.Hashtable>(Call("repair.wu-cache.reset", "GetUpdateCacheState"));

        Assert.True(state.ContainsKey("cache"));
        Assert.True(state.ContainsKey("backup"));
    }
}
