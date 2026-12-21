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
    public void ASettledChangeKeepsNoStoppedText()
    {
        var (journal, catalog, id) = ChangeThenDieDuringTheWindow();
        journal.MarkInterrupted(); // the next run finds it before the backstop settles it
        var backstop = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions
        {
            DeadmanCheck = _ => new CheckResult(true, "gateway answers"),
        }));

        var settled = backstop.Settle(id)!;

        Assert.Equal(Outcomes.Committed, settled.Outcome);
        Assert.Null(settled.Error);
    }

    [Fact]
    public void LeavesAChangeAloneWhileItsProcessStillRuns()
    {
        var (journal, catalog, id) = ChangeThenDieDuringTheWindow();
        using var stillRunning = journal.AcquireLock();

        Assert.Null(new TransactionEngine(catalog, journal, TestEngineOptions.Safe()).Settle(id, lockWait: TimeSpan.Zero));
    }

    [Fact]
    public void RevertsWithoutRecheckingWhenProcessDiedAfterFailedDeadmanResult()
    {
        var (journal, catalog, id) = ChangeThenDieDuringTheWindow();
        var entry = journal.Load(id)!;
        entry.Record("deadman", "gateway_reachable", false, "no gateway");
        entry.Outcome = Outcomes.Applying;
        journal.Save(entry);

        Assert.True(TransactionEngine.DeadmanPending(entry));

        var rechecked = false;
        var backstop = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions
        {
            DeadmanCheck = _ =>
            {
                rechecked = true;
                return new CheckResult(true, "looks ok now");
            },
        }));

        var settled = backstop.Settle(id)!;

        Assert.False(rechecked);
        Assert.Equal(Outcomes.RolledBack, settled.Outcome);
        Assert.Null(Registry.GetValue($@"HKEY_CURRENT_USER\{keySubpath}", "Flag", null));

        var passed = journal.Load(id)!;
        passed.Outcome = Outcomes.Applying;
        passed.UndoneBy = null;
        var last = passed.Steps.FindLastIndex(s => s.Phase == "deadman");
        passed.Steps[last] = passed.Steps[last] with { Ok = true, Detail = "recovered" };
        Assert.False(TransactionEngine.DeadmanPending(passed));
    }

    [Fact]
    public async Task WaitsBrieflyForTheLockBeforeGivingUp()
    {
        var (journal, catalog, id) = ChangeThenDieDuringTheWindow();
        var held = journal.AcquireLock();
        var release = Task.Run(async () =>
        {
            await Task.Delay(150);
            held.Dispose();
        });
        var backstop = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions
        {
            DeadmanCheck = _ => new CheckResult(true, "gateway answers"),
        }));

        var settled = backstop.Settle(id);
        await release;

        Assert.NotNull(settled);
        Assert.Equal(Outcomes.Committed, settled.Outcome);
    }

    [Fact]
    public void PersistsFailedDeadmanResultBeforeRevert()
    {
        var journalDir = Path.Combine(scratch, "journal-persist");
        var markerPath = Path.Combine(scratch, "deadman-seen.txt");
        var psJournalDir = journalDir.Replace("'", "''", StringComparison.Ordinal);
        var psMarkerPath = markerPath.Replace("'", "''", StringComparison.Ordinal);
        var psKeyPath = $@"HKCU:\{keySubpath}".Replace("'", "''", StringComparison.Ordinal);
        using var scriptPack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", $$"""
                id: demo.flag.set
                version: 1.0.0
                title: Set a flag with a scripted rollback that inspects the journal
                tier: auto-undo
                elevation: none
                reboot: none
                touches: [registry, network]
                commands: [Set-ItemProperty, Remove-ItemProperty]
                capture:
                  - registry_value: { path: 'HKCU:\{{keySubpath}}', name: Flag }
                apply: flag.ps1#Apply
                verify:
                  - registry_value_equals: { path: 'HKCU:\{{keySubpath}}', name: Flag, value: '1' }
                rollback: flag.ps1#Rollback
                deadman:
                  window_s: 15
                  check: gateway_reachable
                """)
            .Write("actions/flag.ps1", $$"""
                function Apply {
                    if (-not (Test-Path '{{psKeyPath}}')) {
                        New-Item -Path '{{psKeyPath}}' -Force | Out-Null
                    }
                    Set-ItemProperty -Path '{{psKeyPath}}' -Name Flag -Value 1 -Type DWord
                }
                function Rollback {
                    param($Captured)
                    $files = @(Get-ChildItem -Path '{{psJournalDir}}' -Filter '*.json')
                    if ($files.Count -ne 1) { throw "Expected 1 journal file, found $($files.Count)" }
                    $entry = Get-Content -Path $files[0].FullName -Raw | ConvertFrom-Json
                    $checks = @($entry.steps | Where-Object { $_.phase -eq 'deadman' })
                    $lastOk = if ($checks.Count -gt 0) { [string]$checks[$checks.Count - 1].ok } else { 'none' }
                    Set-Content -Path '{{psMarkerPath}}' -Value "$($checks.Count):$lastOk" -NoNewline
                    Remove-ItemProperty -Path '{{psKeyPath}}' -Name Flag -ErrorAction SilentlyContinue
                }
                """)
            .Write("tests/flag.Tests.ps1", TempPack.TestScript);

        var journal = new Journal(journalDir);
        var catalog = ActionCatalog.Load(Path.GetDirectoryName(scriptPack.Dir)!);
        Assert.Empty(catalog.Problems);
        var engine = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions
        {
            DeadmanWindowOverride = TimeSpan.Zero,
            DeadmanCheck = _ => new CheckResult(false, "no gateway", Definite: true),
        }));

        var result = engine.Run("demo.flag.set", new Dictionary<string, string>(), new RunRequest(Approved: true));

        Assert.Equal(Outcomes.RolledBack, result.Outcome);
        Assert.True(File.Exists(markerPath));
        Assert.Equal("2:False", File.ReadAllText(markerPath));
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

    [Fact]
    public void SetsOneDayEndBoundaryAndDeletesWhenExpired()
    {
        var runAt = new DateTime(2026, 11, 25, 21, 30, 0);
        var xml = XDocument.Parse(DeadmanBackstop.TaskXml("e1", runAt, @"C:\jumpbag.exe", @"C:\j", @"C:\p"));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal(["2026-11-26T21:30:00", "2026-11-26T21:30:00"], xml.Descendants(ns + "EndBoundary").Select(e => e.Value));
        Assert.All(xml.Descendants(ns + "EndBoundary"), e => Assert.Contains(e.Parent!.Name.LocalName, new[] { "TimeTrigger", "BootTrigger" }));
        Assert.Equal("PT0S", xml.Descendants(ns + "Settings").Single().Element(ns + "DeleteExpiredTaskAfter")?.Value);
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
