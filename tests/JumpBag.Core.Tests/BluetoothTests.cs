using JumpBag.Core.Peripherals;

namespace JumpBag.Core.Tests;

/// <summary>Why Bluetooth is missing or a device won't connect.</summary>
public sealed class BluetoothTests
{
    private static BluetoothReport Report(string radio = "on", string adapter = "working", bool airplane = false, string service = "Running, start Manual", params BluetoothDevice[] devices) => new()
    {
        Adapters = [new BluetoothAdapter("Intel(R) Wireless Bluetooth(R)", adapter, adapter == "problem" ? "device error 43" : null)],
        Radio = radio,
        AirplaneMode = airplane,
        SupportService = service,
        Devices = [.. devices],
    };

    [Fact]
    public void SaysNothingWhenAllIsWell() =>
        Assert.Empty(BluetoothCollector.Findings(Report(devices: new BluetoothDevice("WH-1000XM4", "classic", true, 80, null))));

    [Fact]
    public void NoAdapterIsExplainedAlone()
    {
        var finding = Assert.Single(BluetoothCollector.Findings(new BluetoothReport { Radio = null }));
        Assert.Contains("no Bluetooth adapter", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("off", false, "Bluetooth is turned off")]
    [InlineData("on", true, "Airplane mode is on")]
    [InlineData("disabled", false, "key or switch")]
    public void ExplainsWhyTheRadioIsOff(string radio, bool airplane, string expected)
    {
        Assert.Contains(expected, Assert.Single(BluetoothCollector.Findings(Report(radio: radio, airplane: airplane))), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("disabled", "Enable device")]
    [InlineData("problem", "device error 43")]
    public void ExplainsAnAdapterThatIsOffOrBroken(string state, string expected)
    {
        Assert.Contains(BluetoothCollector.Findings(Report(adapter: state)), f => f.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsADisabledSupportService()
    {
        var finding = Assert.Single(BluetoothCollector.Findings(Report(service: "Stopped, start Disabled")));
        Assert.Contains("services.start-type.set", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void FlagsLowBatteryAndDevicesNeedingRePairing()
    {
        var findings = BluetoothCollector.Findings(Report(devices:
        [
            new BluetoothDevice("MX Master 3", "low energy", true, 12, null),
            new BluetoothDevice("Old speaker", "classic", false, null, "device error 10"),
            new BluetoothDevice("Spare mouse", "low energy", false, 5, null), // not connected: its last battery reading is stale
        ]));

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => f.Contains("MX Master 3's battery is at 12%", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("pairing it again", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Alex's AirPods Pro", "<name>'s AirPods Pro")]
    [InlineData("Priya’s Galaxy Buds", "<name>’s Galaxy Buds")]
    [InlineData("WH-1000XM4", "WH-1000XM4")]
    [InlineData("Surface Keyboard", "Surface Keyboard")]
    public void MasksTheOwnersName(string name, string expected) => Assert.Equal(expected, BluetoothCollector.MaskOwner(name));
}
