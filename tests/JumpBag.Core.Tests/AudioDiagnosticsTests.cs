using JumpBag.Core.Peripherals;

namespace JumpBag.Core.Tests;

/// <summary>The audio findings beyond the device list: Bluetooth hands-free, format, microphone access and use, mono and ducking.</summary>
public sealed class AudioDiagnosticsTests
{
    private static AudioDevice Out(string name, bool isDefault, string connection, int rate = 48000) =>
        new(name, "playback", "active", isDefault, isDefault) { Connection = connection, SampleRate = rate };

    [Fact]
    public void ExplainsAHeadsetStuckInHandsFreeMode()
    {
        var report = new AudioReport
        {
            Playback = [Out("Headset (WH-1000XM4 Hands-Free AG Audio)", true, "Bluetooth hands-free", 16000), Out("Headphones (WH-1000XM4 Stereo)", false, "Bluetooth stereo")],
            Recording = [new("Headset Microphone", "recording", "active", true, true)],
            MicrophoneAccess = "allowed",
        };

        var finding = Assert.Single(AudioCollector.Findings(report));

        Assert.Contains("hands-free mode", finding, StringComparison.Ordinal);
        Assert.Contains("choose Headphones (WH-1000XM4 Stereo)", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainsFormatMicrophoneMonoAndDucking()
    {
        var report = new AudioReport
        {
            Playback = [Out("Speakers", true, "built-in", 22050)],
            Recording = [new("Microphone Array", "recording", "active", true, true)],
            MicrophoneAccess = "off for this user",
            MicrophoneInUseBy = ["Zoom.exe"],
            MonoAudio = true,
            CallDucking = "mute",
        };

        var findings = string.Join("\n", AudioCollector.Findings(report));

        Assert.Contains("plays at 22050 Hz", findings, StringComparison.Ordinal);
        Assert.Contains("Microphone access is off for this user", findings, StringComparison.Ordinal);
        Assert.Contains("Zoom.exe", findings, StringComparison.Ordinal);
        Assert.Contains("Mono audio is on", findings, StringComparison.Ordinal);
        Assert.Contains("mutes all other sounds during calls", findings, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsFormatsAndConnectionsOnThisPc()
    {
        var active = AudioCollector.Collect().Playback.Where(d => d.State == "active").ToList();
        if (active.Count == 0)
            return; // no audio device in this environment

        Assert.Contains(active, d => d.SampleRate > 0 && d.Format is not null && d.Connection is not null);
    }
    // A disabled audio service means no sound at all, so it comes first and names the fix.
    [Theory]
    [InlineData("Audiosrv", "Windows Audio service")]
    [InlineData("AudioEndpointBuilder", "Windows Audio Endpoint Builder service")]
    public void ADisabledAudioServiceComesFirst(string service, string named)
    {
        var report = new AudioReport { Services = new() { [service] = "Stopped, start Disabled" } };

        var first = AudioCollector.Findings(report)[0];

        Assert.Contains(named, first, StringComparison.Ordinal);
        Assert.Contains($"services.start-type.set name={service} start_type=Automatic", first, StringComparison.Ordinal);
    }

    [Fact]
    public void RunningAudioServicesAreNotAFinding() =>
        Assert.DoesNotContain(AudioCollector.Findings(new AudioReport { Services = new() { ["Audiosrv"] = "Running, start Auto" } }), f => f.Contains("service", StringComparison.Ordinal));
}
