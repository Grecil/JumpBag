using JumpBag.Core.Packs;
using JumpBag.Core.Peripherals;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>set_audio_default: validation, and read-only paths on this machine's real devices. No default is changed.</summary>
public sealed class AudioChangeTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-audio-tests", Guid.NewGuid().ToString("N"));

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

    private List<string> Errors(string change, string touches = "[audio]")
    {
        var dir = Path.Combine(scratch, "test");
        Directory.CreateDirectory(Path.Combine(dir, "actions"));
        File.WriteAllText(Path.Combine(dir, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tests]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(dir, "actions", "audio.set.yaml"),
            $"id: test.audio.set\nversion: 1.0.0\ntitle: Test\ntier: auto-undo\nelevation: none\nreboot: none\ntouches: {touches}\nparams:\n  device: {{ type: string, required: true }}\nset_audio_default:\n{change}");
        return PackValidator.Validate(dir).Issues.Where(i => i.Severity == Severity.Error && !i.Code.StartsWith("roundtrip.", StringComparison.Ordinal)).Select(i => i.Code).ToList(); // coverage is tested elsewhere
    }

    [Fact]
    public void ValidatesTheBlock()
    {
        Assert.Empty(Errors("  device: $device\n  direction: recording\n  role: calls\n"));
        Assert.Contains("action.set-audio-default", Errors("  device: $device\n  direction: sideways\n  role: calls\n"));
        Assert.Contains("action.set-audio-default", Errors("  device: $device\n  direction: recording\n  role: everyone\n"));
        Assert.Contains("action.touches", Errors("  device: $device\n  direction: recording\n  role: all\n", touches: "[shell]"));
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    [Fact]
    public void ReadsTheRealDefaultsAndRefusesUnknownDevicesWithoutChangingThem()
    {
        var audio = AudioCollector.Collect();
        var main = audio.Playback.FirstOrDefault(d => d.Default);
        if (main is null)
            return; // no audio device (a CI runner)

        var state = AudioWriter.State("playback");
        Assert.Equal(main.Name, state["defaultName"]!.GetValue<string>());

        var error = Assert.Throws<InvalidOperationException>(() => AudioWriter.SetDefault("No Such Speaker 123", "playback", "all"));
        Assert.Contains("No active playback device", error.Message, StringComparison.Ordinal);
        Assert.Equal(state.ToJsonString(), AudioWriter.State("playback").ToJsonString());
    }

    [Fact]
    public void TheRealDefaultPlansCleanly()
    {
        var main = AudioCollector.Collect().Playback.FirstOrDefault(d => d.Default);
        if (main is null)
            return;

        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());
        var plan = engine.Plan("audio.default.set", new Dictionary<string, string> { ["device"] = main.Name, ["direction"] = "playback", ["role"] = "all" });

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
        Assert.Contains(plan.Steps, s => s.Contains("default for apps and calls", StringComparison.Ordinal));
    }
}
