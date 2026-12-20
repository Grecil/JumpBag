using JumpBag.Core.Peripherals;

namespace JumpBag.Core.Tests;

public class PeripheralTests
{
    private static DisplayInfo Display(int hz = 60, int[]? rates = null, int width = 2560, bool? hdrSupported = false, bool? hdrOn = false) =>
        new("DELL S2721DGF", @"\\.\DISPLAY2", "DisplayPort", width, width * 9 / 16, hz, 100, 2560, 1440, (rates ?? [60, 144, 165]).ToList(), hdrSupported, hdrOn, 8);

    [Fact]
    public void FlagsAFastMonitorRunningSlow()
    {
        var findings = DisplayCollector.Findings([Display()]);
        Assert.Contains(findings, f => f.Contains("runs at 60 Hz but supports 165 Hz", StringComparison.Ordinal));
    }

    [Fact]
    public void FlagsBelowNativeResolutionAndHdrOff()
    {
        var findings = DisplayCollector.Findings([Display(hz: 165, width: 1920, hdrSupported: true)]);

        Assert.Contains(findings, f => f.Contains("below its native 2560x1440", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("supports HDR, and it's off", StringComparison.Ordinal));
    }

    [Fact]
    public void ALargerModeIsNotCalledNativeWhenTheDisplayDoesntSay()
    {
        var finding = Assert.Single(DisplayCollector.Findings([Display(hz: 165, width: 1920, hdrOn: null) with { NativeIsAGuess = true }]));

        Assert.Contains("the largest it offers is 2560x1440", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("below its native", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void SaysNothingAboutAWellSetUpDisplay() =>
        Assert.Empty(DisplayCollector.Findings([Display(hz: 165, hdrSupported: true, hdrOn: true)]));

    [Fact]
    public void NamesAConnectedDisplayWindowsIsntUsing()
    {
        var finding = Assert.Single(DisplayCollector.Findings([Display(hz: 165, hdrSupported: true, hdrOn: true)], [new InactiveDisplay("DELL U2720Q", "DisplayPort")]));

        Assert.Contains("DELL U2720Q (DisplayPort) is connected but Windows isn't using it", finding, StringComparison.Ordinal);
        Assert.Contains("Windows+P", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void AGamesTemporaryModeIsntJudgedAsTheDisplaysSetting()
    {
        var gaming = Display(hz: 120, width: 1280) with { SavedMode = "2560x1440 at 165 Hz", TemporaryMode = true };

        var finding = Assert.Single(DisplayCollector.Findings([gaming]));

        Assert.StartsWith("A full-screen app or game is using 1280x720", finding, StringComparison.Ordinal);
        Assert.DoesNotContain("blurry", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void ComparesTheLiveModeWithTheSavedOne()
    {
        Assert.True(DisplayCollector.IsTemporary(new(1280, 800, 120), new(1920, 1080, 120), out _));
        Assert.True(DisplayCollector.IsTemporary(new(1920, 1080, 60), new(1920, 1080, 144), out _));
        Assert.False(DisplayCollector.IsTemporary(new(1920, 1080, 144), new(1920, 1080, 144), out _));
        Assert.False(DisplayCollector.IsTemporary(new(1920, 1080, 144), null, out _));
    }

    [Theory]
    [InlineData(unchecked((int)0x80000000), "built-in")]
    [InlineData(10, "DisplayPort")]
    [InlineData(5, "DVI or HDMI")]
    public void NamesConnections(int technology, string name) => Assert.Equal(name, DisplayCollector.Connection(technology));

    [Fact]
    public void NoticesCallsUsingAnotherMicrophone()
    {
        List<AudioDevice> playback = [new("Speakers", "playback", "active", true, true)];
        List<AudioDevice> recording = [new("Microphone (DroidCam Audio)", "recording", "active", true, false), new("Microphone Array", "recording", "active", false, true)];

        var finding = Assert.Single(AudioCollector.Findings(playback, recording));

        Assert.StartsWith("Recording: most apps use Microphone (DroidCam Audio), but calls", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainsHavingNoUsableDevice()
    {
        List<AudioDevice> playback = [new("Speakers", "playback", "disabled", false, false)];

        var findings = AudioCollector.Findings(playback, [new("Mic", "recording", "active", true, true)]);

        Assert.Contains(findings, f => f.StartsWith("No playback device is available; disabled: Speakers", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsThisMachinesDevicesWithoutFailing()
    {
        var audio = AudioCollector.Collect();
        var displays = DisplayCollector.Collect();

        Assert.All(audio.Playback.Concat(audio.Recording), d => Assert.False(string.IsNullOrWhiteSpace(d.Name)));
        Assert.All(displays.Displays, d => Assert.True(d.Width > 0 && d.RefreshHz > 0));
    }
}
