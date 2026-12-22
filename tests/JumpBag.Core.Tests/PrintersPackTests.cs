using JumpBag.Core.Insight;
using JumpBag.Core.Peripherals;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>The printers pack's read-only steps and the printer findings. Nothing is printed, cleared or changed.</summary>
public sealed class PrintersPackTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-printers-tests", Guid.NewGuid().ToString("N"));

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

    [Theory]
    [InlineData("printers.queue.clear", "")]
    [InlineData("printers.default.set", "Microsoft Print to PDF")]
    public void EveryActionPlansCleanly(string actionId, string printer)
    {
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));
        var raw = printer.Length == 0 ? new Dictionary<string, string>() : new Dictionary<string, string> { ["printer"] = printer };

        Assert.True(engine.Plan(actionId, raw).CanRun);
    }

    [Fact]
    public void TheDefaultPrinterIsReadInsideTheLockedDownSession()
    {
        var action = ActionCatalog.Load(Packs()).Find("printers.default.set")!;
        using var session = new ScriptSession();

        var state = Assert.IsType<System.Collections.Hashtable>(session.Invoke(Path.Combine(action.ActionsDirectory, "printers.ps1"), "GetDefaultPrinter", new Dictionary<string, object?>(), action.Manifest.Commands).Last());

        Assert.True(state.ContainsKey("printer"));
        Assert.True(state.ContainsKey("windowsManages"));
        var expected = PrinterCollector.Collect().Printers.FirstOrDefault(p => p.Default)?.Name ?? "";
        Assert.Equal(expected, state["printer"]);
    }

    [Fact]
    public void AnUnknownPrinterIsExplained()
    {
        var action = ActionCatalog.Load(Packs()).Find("printers.default.set")!;
        using var session = new ScriptSession();

        var error = Assert.Throws<ScriptFailedException>(() => session.Invoke(Path.Combine(action.ActionsDirectory, "printers.ps1"), "CanSetDefault", new Dictionary<string, object?> { ["printer"] = "No Such Printer 123" }, action.Manifest.Commands));
        Assert.Contains("No printer is named", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FindsStuckJobsOfflinePrintersAndAStoppedSpooler()
    {
        List<PrinterInfo> printers = [new("HP LaserJet", true, true, true, "offline", "HP Universal", 3, 1)];

        var findings = PrinterCollector.Findings(new ServiceStatus("Stopped", "Disabled"), printers);

        var problem = Assert.Single(PrinterCollector.Problems(new ServiceStatus("Stopped", "Disabled")));
        Assert.StartsWith("The print spooler is disabled (Stopped, start Disabled), so", problem, StringComparison.Ordinal);
        Assert.Contains("services.start-type.set name=Spooler start_type=Automatic", problem, StringComparison.Ordinal);
        Assert.DoesNotContain(findings, f => f.Contains("spooler", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("1 stuck job(s)", StringComparison.Ordinal) && f.Contains("printers.queue.clear", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("work offline", StringComparison.Ordinal));
    }

    // Stopped but not disabled: a restart or a crashing driver, not something to reconfigure.
    [Fact]
    public void AStoppedSpoolerIsntReconfigured()
    {
        var finding = Assert.Single(PrinterCollector.Findings(new ServiceStatus("Stopped", "Auto"), []), f => f.Contains("spooler", StringComparison.Ordinal));

        Assert.StartsWith("The print spooler isn't running (Stopped, start Auto), so", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("services.start-type.set", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Error Printing", true)]
    [InlineData("Deleting", true)]
    [InlineData("Spooling", false)]
    public void RecognizesStuckJobs(string status, bool stuck) => Assert.Equal(stuck, PrinterCollector.IsStuck(status));
}
