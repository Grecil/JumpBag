using System.Xml.Linq;
using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>The dead-man's switch survives jumpbag.exe dying during the window: the backstop settles the change.</summary>
public sealed class DeadmanBackstopTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-backstop-tests", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagBackstopTests\{Guid.NewGuid():N}";
    private readonly TempPack pack;

    public DeadmanBackstopTests()
    {
        pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", $$"""
                id: demo.flag.set
                version: 1.0.0
                title: Set a flag that pretends to touch the network
                tier: auto-undo
                elevation: required
                reboot: none
                touches: [registry, network]
                set_registry:
                  - path: 'HKCU:\{{keySubpath}}'
                    name: Flag
                    type: DWord
                    value: '1'
                deadman:
                  window_s: 15
                  check: gateway_reachable
                """);
    }

    [Fact]
    public void AFolderThatEndsWithABackslashReachesTheTaskWhole()
    {
        // Before a closing quote, one backslash escapes the quote: the rest of the line would become part of the path.
        var xml = XDocument.Parse(DeadmanBackstop.TaskXml("e1", DateTime.Now, @"C:\jumpbag.exe", @"D:\", @"C:\packs\\"));

        var arguments = xml.Descendants().Single(e => e.Name.LocalName == "Arguments").Value;

        Assert.Equal("journal settle e1 --journal \"D:\\\\\" --packs \"C:\\packs\\\\\\\\\"", arguments);
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        pack.Dispose();
        if (Directory.Exists(scratch))
            Directory.Delete(scratch, recursive: true);
    }

    private sealed class ProcessDied : Exception;

    private (Journal Journal, ActionCatalog Catalog, string Id) ChangeThenDieDuringTheWindow()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var catalog = ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!);
        var issues = JumpBag.Core.Packs.PackValidator.Validate(pack.Dir).Issues.Select(i => i.Message);
        Assert.True(catalog.Problems.Count == 0, string.Join("\n", issues));
        string? id = null;
        var engine = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions
        {
            IsElevated = () => true,
            DeadmanBackstop = (entry, _) =>
            {
                id = entry.Id;
                throw new ProcessDied(); // jumpbag.exe stops here, after recording the wait
            },
        }));

        Assert.Throws<ProcessDied>(() => engine.Run("demo.flag.set", new Dictionary<string, string>(), new RunRequest(Approved: true)));
        Assert.Equal(1, Registry.GetValue($@"HKEY_CURRENT_USER\{keySubpath}", "Flag", null));
        return (journal, catalog, id!);
    }

    [Fact]
    public void RevertsWhenTheCheckFailsAfterTheProcessDied()
    {
        var (journal, catalog, id) = ChangeThenDieDuringTheWindow();
        var backstop = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions
        {
            DeadmanCheck = _ => new CheckResult(false, "no gateway", Definite: true),
        }));

        var settled = backstop.Settle(id)!;

        Assert.Equal(Outcomes.RolledBack, settled.Outcome);
        Assert.Null(Registry.GetValue($@"HKEY_CURRENT_USER\{keySubpath}", "Flag", null));
        Assert.Equal(Outcomes.RolledBack, backstop.Settle(id)!.Outcome); // settling twice changes nothing
    }

    [Fact]
    public void KeepsTheChangeWhenTheCheckPasses()
    {
        var (journal, catalog, id) = ChangeThenDieDuringTheWindow();
        var backstop = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions
        {
            DeadmanCheck = _ => new CheckResult(true, "gateway answers"),
        }));

        Assert.Equal(Outcomes.Committed, backstop.Settle(id)!.Outcome);
        Assert.Equal(1, Registry.GetValue($@"HKEY_CURRENT_USER\{keySubpath}", "Flag", null));
    }

    [Fact]
    public void LeavesAChangeAloneWhileItsProcessStillRuns()
    {
        var (journal, catalog, id) = ChangeThenDieDuringTheWindow();
        using var stillRunning = journal.AcquireLock();

        Assert.Null(new TransactionEngine(catalog, journal, TestEngineOptions.Safe()).Settle(id));
    }

    [Fact]
    public void WritesAValidSystemTask()
    {
        var xml = XDocument.Parse(DeadmanBackstop.TaskXml("20261125-1&2", new DateTime(2026, 11, 25, 21, 30, 0), @"C:\Program Files\JumpBag\cli\jumpbag.exe", @"C:\ProgramData\JumpBag\journal", @"C:\Program Files\JumpBag\packs"));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("S-1-5-18", xml.Descendants(ns + "UserId").Single().Value);
        Assert.Equal("2026-11-25T21:30:00", xml.Descendants(ns + "StartBoundary").Single().Value);
        Assert.Single(xml.Descendants(ns + "BootTrigger"));
        Assert.StartsWith("journal settle 20261125-1&2 --journal", xml.Descendants(ns + "Arguments").Single().Value, StringComparison.Ordinal);
    }

    // Under the dotnet host (dotnet run), the task must give dotnet.exe the program before its own arguments.
    [Fact]
    public void UnderTheDotnetHostTheTaskNamesTheProgram()
    {
        var xml = XDocument.Parse(DeadmanBackstop.TaskXml("e1", new DateTime(2026, 11, 25, 21, 30, 0), @"C:\Program Files\dotnet\dotnet.exe", @"C:\j", @"C:\p", @"C:\Users\me\jumpbag\jumpbag.dll"));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.StartsWith(@"""C:\Users\me\jumpbag\jumpbag.dll"" journal settle e1", xml.Descendants(ns + "Arguments").Single().Value, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistersAndRemovesTheTask()
    {
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return; // registering a SYSTEM task needs administrator rights

        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        using (var armed = DeadmanBackstop.Arm(id, TimeSpan.FromMinutes(5), @"C:\Program Files\JumpBag\cli\jumpbag.exe", @"C:\ProgramData\JumpBag\journal", @"C:\Program Files\JumpBag\packs"))
        {
            Assert.NotNull(armed);
            Assert.True(TaskExists(id));
        }

        Assert.False(TaskExists(id));
    }

    private static bool TaskExists(string id)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), $"/Query /TN \"{DeadmanBackstop.TaskName(id)}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0;
    }
}
