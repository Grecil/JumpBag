using System.Text.Json.Nodes;
using JumpBag.Core.Checkup;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>get_checkup: causes first, then by severity, actions named, short, and honest about what it didn't see.</summary>
[Collection("JUMPBAG_JOURNAL")] // one test sets that variable
public sealed class CheckupTests
{
    private static Checkup.Checkup.Source Source(string area, string tool = "get_x") =>
        new(area, tool, TimeSpan.FromSeconds(5), () => new object());

    private static (Checkup.Checkup.Source, JsonNode) Report(string area, string json) => (Source(area), JsonNode.Parse(json)!);

    [Fact]
    public void CausesComeFirstThenProblemsThenWarningsThenInfo()
    {
        var results = new List<(Checkup.Checkup.Source, JsonNode)>
        {
            Report("developer", """{ "findings": ["The machine PATH repeats 5 folder(s) already listed earlier: dev.path.dedupe-machine.", "Long paths are off: dev.long-paths.enable."] }"""),
            Report("watcher", $$"""{ "findings": [ { "severity": "info", "title": "Update installed", "explanation": "y", "time": "{{DateTime.Now:O}}" }, { "severity": "critical", "title": "Blue screen", "explanation": "x", "time": "{{DateTime.Now:O}}" } ] }"""),
            Report("repair", """{ "restartPending": true, "restartReasons": ["Windows Update"], "findings": ["A restart is pending: Windows Update."] }"""),
            Report("memory", """{ "usedPercent": 95.0 }"""),
        };

        var report = Checkup.Checkup.Build(results, [], ["rollback of x failed"], DateTimeOffset.Now, 1);
        var order = report.Findings.Select(f => (f.Cause, f.Severity, f.Area)).ToList();

        Assert.Equal((true, "problem", "changes"), order[0]); // the safety stop
        Assert.All(order.Take(3), o => Assert.True(o.Cause));
        Assert.Equal((false, "problem", "watcher"), order[3]);
        Assert.Equal((false, "warning", "developer"), order[4]);
        Assert.Equal((false, "warning", "developer"), order[5]);
        Assert.Equal((false, "info", "watcher"), order[6]);
        Assert.DoesNotContain(report.Findings, f => !f.Cause && f.Text.StartsWith("A restart is pending", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[]", 0)]
    [InlineData("""[{ "code": "0x80070002" }]""", 1)]
    public void AFailedUpdateThatInstalledSinceIsHistory(string failures, int expected)
    {
        var results = new List<(Checkup.Checkup.Source, JsonNode)>
        {
            Report("watcher", $$"""{ "findings": [ { "rule": "repair.update-failures", "severity": "warning", "title": "Windows updates failed to install", "explanation": "x", "time": "{{DateTime.Now:O}}" } ] }"""),
            Report("repair", $$"""{ "updateFailures": {{failures}} }"""),
        };

        Assert.Equal(expected, Checkup.Checkup.Build(results, [], [], DateTimeOffset.Now, 1).Findings.Count(f => f.Area == "watcher"));
    }

    [Fact]
    public void UnknownDiskHealthIsNotAFailingDisk()
    {
        var results = new List<(Checkup.Checkup.Source, JsonNode)>
        {
            Report("health", """{ "disks": [ { "name": "USB stick", "health": "unknown" }, { "name": "SSD", "health": "warning" } ] }"""),
        };

        var report = Checkup.Checkup.Build(results, [], [], DateTimeOffset.Now, 1);

        Assert.Contains(report.Findings, f => f.Cause && f.Text.Contains("Disk SSD reports its health as warning", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Findings, f => f.Text.Contains("USB stick", StringComparison.Ordinal));
    }

    [Fact]
    public void AHomePcIsNotAProblem()
    {
        var report = Checkup.Checkup.Build([Report("sharing", """{ "findings": ["This is Windows Core (Home), which can connect to other PCs but can't be connected to by Remote Desktop."] }""")], [], [], DateTimeOffset.Now, 1);

        Assert.Equal("warning", Assert.Single(report.Findings).Severity);
    }

    [Fact]
    public void AProblemAToolSeesIsAProblem()
    {
        var report = Checkup.Checkup.Build([Report("repair", """{ "problems": ["The Windows Update service is disabled."], "findings": [] }""")], [], [], DateTimeOffset.Now, 1);

        Assert.Equal("problem", Assert.Single(report.Findings).Severity);
    }

    [Fact]
    public void CheckupReadsAReportWithServiceObjects()
    {
        var audio = JsonNode.Parse(InsightJson.Serialize(new Peripherals.AudioReport { Services = new() { ["Audiosrv"] = new ServiceStatus("Stopped", "Disabled") }, Problems = ["The Windows Audio service is disabled."] }))!;
        Assert.Equal("""{"Audiosrv":{"state":"Stopped","startMode":"Disabled"}}""", audio["services"]!.ToJsonString());

        var report = Checkup.Checkup.Build([(Source("sound"), audio)], [], [], DateTimeOffset.Now, 1);

        Assert.Equal("problem", Assert.Single(report.Findings).Severity);
    }

    [Fact]
    public void OneBlueScreenIsOneFinding()
    {
        var shutdown = DateTime.UtcNow.AddDays(-1);
        JsonObject Finding(string rule, string severity, DateTime time) => new() { ["rule"] = rule, ["severity"] = severity, ["title"] = rule, ["explanation"] = $"{time:O}", ["time"] = time };
        var watcher = new JsonObject
        {
            ["findings"] = new JsonArray(
                Finding("repair.unexpected-shutdown", "warning", shutdown),
                Finding("repair.blue-screen", "critical", shutdown.AddMinutes(2)),
                Finding("repair.unexpected-shutdown", "warning", shutdown.AddMinutes(6)), // the PC lost power again, soon after
                Finding("repair.unexpected-shutdown", "warning", shutdown.AddHours(-3))), // another one, without a blue screen
        };

        var report = Checkup.Checkup.Build([Report("watcher", watcher.ToJsonString())], [], [], DateTimeOffset.Now, 1);

        Assert.Equal(3, report.Findings.Count);
        Assert.StartsWith("repair.blue-screen", report.Findings[0].Text, StringComparison.Ordinal);
        Assert.Contains($"{shutdown.AddMinutes(6):O}", report.Findings[1].Text, StringComparison.Ordinal);
        Assert.Contains($"{shutdown.AddHours(-3):O}", report.Findings[2].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsTheSafetyStopOfTheJournalInUse()
    {
        var journal = Directory.CreateTempSubdirectory("jumpbag-checkup-").FullName;
        var previous = Environment.GetEnvironmentVariable("JUMPBAG_JOURNAL");
        try
        {
            File.WriteAllText(Path.Combine(journal, "SAFETY-STOP"), "x");
            Environment.SetEnvironmentVariable("JUMPBAG_JOURNAL", journal);

            Assert.Equal(["x"], Checkup.Checkup.ReadSafetyStops());
        }
        finally
        {
            Environment.SetEnvironmentVariable("JUMPBAG_JOURNAL", previous);
            Directory.Delete(journal, recursive: true);
        }
    }

    [Fact]
    public void NamesOnlyRealActions()
    {
        var actions = Checkup.Checkup.Actions("Run repair.dism-restorehealth, then repair.sfc. See repair.ps1 and www.example.com, or dev.path.add entry=\"x\".");

        Assert.Equal(["repair.dism-restorehealth", "repair.sfc", "dev.path.add"], actions); // not repair.ps1, a file
    }

    [Fact]
    public void ThePackListMatchesThePacks()
    {
        var packs = Directory.GetDirectories(Path.Combine(Repo.Root, "packs")).Select(Path.GetFileName).OfType<string>().Order().ToList();

        Assert.Equal(packs, Checkup.Checkup.Packs.Order().ToList());
    }

    // About 4,000 tokens at most: findings are capped in number and length, and the rest are counted.
    [Fact]
    public void StaysUnderTheSizeBudget()
    {
        var many = string.Join(",", Enumerable.Range(1, 80).Select(i => $"\"Finding {i} can't do something important: {new string('x', 400)}\""));
        var results = new List<(Checkup.Checkup.Source, JsonNode)> { Report("devices", $$"""{ "findings": [{{many}}], "notes": [] }""") };

        var report = Checkup.Checkup.Build(results, [], [], DateTimeOffset.Now, 1);
        var json = InsightJson.Serialize(report);

        Assert.True(json.Length < 16_000, $"{json.Length} characters");
        Assert.True(report.Omitted > 0);
    }

    [Fact]
    public void AdminNotesAndTimeoutsAreNotChecked()
    {
        var slow = new Checkup.Checkup.Source("slow", "get_slow", TimeSpan.FromMilliseconds(200), () => { Thread.Sleep(3000); return new object(); });
        var admin = new Checkup.Checkup.Source("boot", "get_boot_performance", TimeSpan.FromSeconds(5), () => new { findings = Array.Empty<string>(), notes = new[] { "Boot timing needs administrator rights." } });

        var report = Checkup.Checkup.Run([slow, admin], TimeSpan.FromSeconds(2));

        Assert.Contains(report.NotChecked, n => n.StartsWith("Slow: didn't finish", StringComparison.Ordinal));
        Assert.Contains(report.NotChecked, n => n.Contains("needs administrator rights", StringComparison.Ordinal));
        Assert.Contains(report.NotChecked, n => n.Contains("benchmark_network", StringComparison.Ordinal)); // what it leaves out on purpose
    }

    [Theory]
    [InlineData("The System event log could not be read.", true)]
    [InlineData("Disk reliability counters (temperature, wear, errors): not available on this PC.", true)]
    [InlineData("Scheduled tasks couldn't all be read; some that wake the PC may be missing.", true)]
    [InlineData("Couldn't list local accounts (powershell.exe didn't start).", true)]
    [InlineData("powercfg.exe didn't finish within 20 seconds and was stopped.", true)]
    [InlineData("Windows didn't report which sleep states this PC supports.", true)]
    [InlineData("Disk reliability counters (temperature, wear, errors): not reported by this drive or its driver.", true)]
    [InlineData("Scheduled tasks under \\Microsoft\\Windows\\ are Windows' own and are not listed.", false)]
    public void ACheckThatCouldntLookIsNotShownAsHealthy(string note, bool shown)
    {
        var report = Checkup.Checkup.Build([Report("power", new JsonObject { ["findings"] = new JsonArray(), ["notes"] = new JsonArray(note) }.ToJsonString())], [], [], DateTimeOffset.Now, 1);

        Assert.Equal(shown, report.NotChecked.Any(n => n.StartsWith("Power: ", StringComparison.Ordinal)));
    }

    // Many checks at once, each blocking its thread (as WMI calls do) until all have started. With a thread of their
    // own that takes no time. The shared pool adds about two threads a second, so there they'd run out of time.
    [Fact]
    public void ChecksDontWaitForThreads()
    {
        using var started = new CountdownEvent(60);
        var sources = Enumerable.Range(0, 60)
            .Select(i => new Checkup.Checkup.Source($"blocking{i}", "get_x", TimeSpan.FromSeconds(12), () =>
            {
                started.Signal();
                started.Wait(TimeSpan.FromSeconds(30));
                return new { findings = Array.Empty<string>() };
            }))
            .ToList();

        var report = Checkup.Checkup.Run(sources, TimeSpan.FromSeconds(12));

        Assert.DoesNotContain(report.NotChecked, n => n.StartsWith("Blocking", StringComparison.Ordinal));
    }

    [Fact]
    public void ACheckStillRunningFromAnEarlierCheckupIsntStartedAgain()
    {
        var started = 0;
        var source = new Checkup.Checkup.Source("stuck", "get_stuck", TimeSpan.FromMilliseconds(100), () => { Interlocked.Increment(ref started); Thread.Sleep(2000); return new object(); });

        Checkup.Checkup.Run([source], TimeSpan.FromSeconds(1));
        var second = Checkup.Checkup.Run([source], TimeSpan.FromSeconds(1));

        Assert.Equal(1, started);
        Assert.Contains(second.NotChecked, n => n.StartsWith("Stuck: an earlier check is still running", StringComparison.Ordinal));
    }
}
