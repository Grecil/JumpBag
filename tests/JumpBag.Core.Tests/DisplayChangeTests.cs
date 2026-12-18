using JumpBag.Core.Packs;
using JumpBag.Core.Peripherals;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>set_display: validation, the prompt's retry rule, and read-only paths on this machine's real display. No display is changed.</summary>
public sealed class DisplayChangeTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-display-tests", Guid.NewGuid().ToString("N"));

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

    private string Pack(string actionYaml)
    {
        var dir = Path.Combine(scratch, "test");
        Directory.CreateDirectory(Path.Combine(dir, "actions"));
        File.WriteAllText(Path.Combine(dir, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tests]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(dir, "actions", "display.set.yaml"), actionYaml);
        return dir;
    }

    private const string Valid = """
        id: test.display.set
        version: 1.0.0
        title: Test
        tier: auto-undo
        elevation: none
        reboot: none
        touches: [display]
        params:
          display: { type: string, required: true }
        set_display:
          display: $display
          hdr: on
        deadman:
          window_s: 15
          check: display_confirmed
        """;

    private List<string> Errors(string yaml) =>
        PackValidator.Validate(Pack(yaml)).Issues.Where(i => i.Severity == Severity.Error && !i.Code.StartsWith("roundtrip.", StringComparison.Ordinal)).Select(i => i.Code).ToList(); // coverage is tested elsewhere

    [Fact]
    public void AValidDisplayChangePasses() => Assert.Empty(Errors(Valid));

    [Fact]
    public void DisplayChangesMustBeConfirmedByAPerson()
    {
        Assert.Contains("action.deadman-check", Errors(Valid.ReplaceLineEndings("\n").Replace("check: display_confirmed", "check: display_active", StringComparison.Ordinal)));
        Assert.Contains("action.deadman", Errors(Valid.ReplaceLineEndings("\n").Replace("deadman:\n  window_s: 15\n  check: display_confirmed", "", StringComparison.Ordinal)));
    }

    [Fact]
    public void ADisplayChangeChangesExactlyOneSetting()
    {
        Assert.Contains("action.set-display", Errors(Valid.Replace("  hdr: on", "  hdr: on\n  refresh_hz: 144", StringComparison.Ordinal)));
        Assert.Contains("action.set-display", Errors(Valid.Replace("  hdr: on", "", StringComparison.Ordinal)));
        Assert.Contains("action.set-display", Errors(Valid.Replace("hdr: on", "hdr: maybe", StringComparison.Ordinal)));
    }

    [Fact]
    public void ANoAtThePromptIsFinal()
    {
        // A "No" must revert at once, not ask again on each retry.
        var calls = 0;
        var options = new EngineOptions
        {
            DeadmanWindowOverride = TimeSpan.Zero,
            DeadmanRetryDelay = TimeSpan.Zero,
            DeadmanAttempts = 3,
            DeadmanCheck = _ =>
            {
                calls++;
                return new CheckResult(false, "the person chose No", Definite: true);
            },
        };
        var dir = Path.Combine(scratch, "flag");
        Directory.CreateDirectory(Path.Combine(dir, "actions"));
        File.WriteAllText(Path.Combine(dir, "pack.yaml"), "name: flag\nversion: 0.1.0\ntitle: Flag\nmaintainers: [tests]\nmin_windows_build: 19045\n");
        var key = $@"HKCU:\Software\JumpBagPlaceholder\Tests\{Guid.NewGuid():N}";
        File.WriteAllText(Path.Combine(dir, "actions", "set.yaml"), $"""
            id: flag.set
            version: 1.0.0
            title: Flag
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry, display]
            set_registry:
              - path: '{key}'
                name: 'Flag'
                type: DWord
                value: '1'
            deadman:
              window_s: 15
              check: display_confirmed
            """);
        var engine = new TransactionEngine(ActionCatalog.Load(scratch), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(options));

        try
        {
            var run = engine.Run("flag.set", new Dictionary<string, string>(), new RunRequest());

            Assert.Equal(Outcomes.RolledBack, run.Outcome);
            Assert.Equal(1, calls);
            // It says what the person did, not that a check "still failed" after a wait.
            Assert.Equal("Dead-man's switch: the change wasn't kept (the person chose No), so it was reverted.", run.Error);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key[6..], throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void ReadsAndChecksTheRealDisplayWithoutChangingIt()
    {
        var display = DisplayCollector.Collect().Displays.FirstOrDefault();
        if (display is null)
            return; // no desktop (a service account in CI)

        var state = DisplayWriter.State(display.Source);
        Assert.True(state["exists"]!.GetValue<bool>());
        Assert.Equal(display.RefreshHz, state["refreshHz"]!.GetValue<int>());
        Assert.False(DisplayWriter.State("No Such Display")["exists"]!.GetValue<bool>());

        // A rate the display doesn't offer is refused before anything changes (or, while a game holds a
        // temporary mode, every change is).
        var error = Assert.Throws<InvalidOperationException>(() => DisplayWriter.SetRefreshRate(display.Source, 7));
        Assert.True(error.Message.Contains("doesn't offer 7 Hz", StringComparison.Ordinal) || (display.TemporaryMode && error.Message.Contains("full-screen app", StringComparison.Ordinal)), error.Message);
        Assert.Equal(display.RefreshHz, DisplayCollector.Collect().Displays.First(d => d.Source == display.Source).RefreshHz);
    }

    [Fact]
    public void TheRealDisplayPlansCleanly()
    {
        var display = DisplayCollector.Collect().Displays.FirstOrDefault();
        if (display is null)
            return;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        var engine = new TransactionEngine(ActionCatalog.Load(Path.Combine(dir!.FullName, "packs")), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());

        var plan = engine.Plan("display.refresh-rate.set", new Dictionary<string, string> { ["display"] = display.Name, ["hz"] = display.RefreshHz.ToString(System.Globalization.CultureInfo.InvariantCulture) });

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
        Assert.Contains(plan.Steps, s => s.Contains("asked to keep the change", StringComparison.Ordinal));
    }
}
