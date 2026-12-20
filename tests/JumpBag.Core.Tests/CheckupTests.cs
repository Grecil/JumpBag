using System.Text.Json.Nodes;
using JumpBag.Core.Checkup;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>get_checkup: causes first, severity from the wording, actions named, short, and honest about what it didn't see.</summary>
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
            Report("printers", """{ "findings": ["The print spooler is disabled (Stopped, start Disabled), so nothing can print."] }"""),
            Report("repair", """{ "restartPending": true, "restartReasons": ["Windows Update"], "findings": ["A restart is pending: Windows Update."] }"""),
            Report("memory", """{ "usedPercent": 95.0 }"""),
        };

        var report = Checkup.Checkup.Build(results, [], ["rollback of x failed"], DateTimeOffset.Now, 1);
        var order = report.Findings.Select(f => (f.Cause, f.Severity, f.Area)).ToList();

        Assert.Equal((true, "problem", "changes"), order[0]); // the safety stop
        Assert.All(order.Take(3), o => Assert.True(o.Cause));
        Assert.Equal(("printers", "problem"), (order[3].Area, order[3].Severity));
        Assert.Equal("warning", order[4].Severity); // long paths
        Assert.Equal("info", order[5].Severity); // PATH repeats
        Assert.DoesNotContain(report.Findings, f => !f.Cause && f.Text.StartsWith("A restart is pending", StringComparison.Ordinal));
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

    [Theory]
    [InlineData("The Windows Audio service is disabled (Stopped, start Disabled), so there is no sound.", "problem")]
    [InlineData("Connections to the internet fail because a firewall rule blocks web traffic for all programs.", "problem")]
    [InlineData("2 unexpected shutdown(s) without a blue screen, last on 2026-11-01.", "problem")]
    [InlineData("Realtek(R) Audio uses a driver from 2021 (6.0.9228.1). Newer ones often fix crashes.", "info")]
    [InlineData("Windows recovered from 2 live kernel event(s) with code 0x1B8, without a blue screen.", "info")]
    [InlineData("50 of Windows' 64 event tracing sessions are running. At the limit, programs fail to start tracing.", "warning")]
    [InlineData("Recording from a microphone right now: chrome.exe.", "info")]
    public void SeverityComesFromTheWording(string text, string severity) =>
        Assert.Equal(severity, Checkup.Checkup.Severity(text));

    [Fact]
    public void NamesOnlyRealActions()
    {
        var actions = Checkup.Checkup.Actions("Run repair.dism-restorehealth, then repair.sfc. See repair.ps1 and www.example.com, or dev.path.add entry=\"x\".");

        Assert.Equal(["repair.dism-restorehealth", "repair.sfc", "dev.path.add"], actions); // not repair.ps1, a file
    }

    [Fact]
    public void ThePackListMatchesThePacks()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        var packs = Directory.GetDirectories(Path.Combine(dir!.FullName, "packs")).Select(Path.GetFileName).OfType<string>().Order().ToList();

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
