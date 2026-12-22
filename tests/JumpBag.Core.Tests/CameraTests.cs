using JumpBag.Core.Peripherals;

namespace JumpBag.Core.Tests;

/// <summary>Why an app can't use the camera.</summary>
public sealed class CameraTests
{
    private static CameraReport Report(string access = "allowed", bool desktop = true, string state = "working", params string[] inUse) => new()
    {
        Cameras = [new CameraDevice("Integrated Camera", state, state == "problem" ? "device error 10" : null, Infrared: false), new CameraDevice("Integrated IR Camera", "working", null, Infrared: true)],
        Access = access,
        DesktopAppsAllowed = desktop,
        InUseBy = [.. inUse],
    };

    [Fact]
    public void SaysNothingWhenTheCameraIsFree() => Assert.Empty(CameraCollector.Findings(Report()));

    [Fact]
    public void ExplainsTheDesktopAppsSwitch()
    {
        var finding = Assert.Single(CameraCollector.Findings(Report(desktop: false)));
        Assert.Contains("Let desktop apps access your camera", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("off for this user", "Privacy & security, Camera")]
    [InlineData("turned off by a policy", "Allow Use of Camera")]
    public void ExplainsWhatTurnsTheCameraOff(string access, string expected)
    {
        Assert.Contains(expected, Assert.Single(CameraCollector.Findings(Report(access: access, desktop: false))), StringComparison.Ordinal); // the main switch explains it alone
    }

    [Fact]
    public void NamesTheAppHoldingTheCamera()
    {
        var finding = Assert.Single(CameraCollector.Findings(Report(inUse: "Zoom.exe")));
        Assert.Contains("Zoom.exe", finding, StringComparison.Ordinal);
        Assert.Contains("0xA00F4243", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void AnInfraredCameraAloneIsNoCameraForVideo()
    {
        var report = Report() with { Cameras = [new CameraDevice("Windows Hello IR Camera", "working", null, Infrared: true)] };
        Assert.Contains(CameraCollector.Findings(report), f => f.Contains("no camera", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("disabled", "Enable device")]
    [InlineData("problem", "device error 10")]
    public void ExplainsADeviceThatIsOffOrBroken(string state, string expected)
    {
        Assert.Contains(expected, Assert.Single(CameraCollector.Problems(Report(state: state))), StringComparison.Ordinal);
    }
}
