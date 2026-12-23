using JumpBag.Core.Insight;
using JumpBag.Core.Peripherals;

namespace JumpBag.Core.Tests;

/// <summary>Why Bluetooth is missing or a device won't connect.</summary>
public sealed class BluetoothTests
{
    private static BluetoothReport Report(string radio = "on", string adapter = "working", bool airplane = false, ServiceStatus? service = null, params BluetoothDevice[] devices) => new()
    {
        Adapters = [new BluetoothAdapter("Intel(R) Wireless Bluetooth(R)", adapter, adapter == "problem" ? "device error 43" : null)],
        Radio = radio,
        AirplaneMode = airplane,
        SupportService = service ?? new ServiceStatus("Running", "Manual"),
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
        Assert.Contains(BluetoothCollector.Problems(Report(adapter: state)), f => f.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsADisabledSupportService()
    {
        var report = Report(service: new ServiceStatus("Stopped", "Disabled"));

        Assert.Contains("services.start-type.set", Assert.Single(BluetoothCollector.Problems(report)), StringComparison.Ordinal);
        Assert.Empty(BluetoothCollector.Findings(report)); // not also "isn't running"
    }

    [Fact]
    public void ASupportServiceThatIsntRunningIsAFindingNotAProblem()
    {
        var report = Report(service: new ServiceStatus("Stopped", "Manual"), devices: new BluetoothDevice("Mouse", "classic", false, null, null));

        Assert.Empty(BluetoothCollector.Problems(report));
        Assert.StartsWith("The Bluetooth Support Service isn't running", Assert.Single(BluetoothCollector.Findings(report)), StringComparison.Ordinal);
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
    [InlineData(@"BTHLE\DEV_A1B2C3D4E5F6\7&2D7A8E2B&0&A1B2C3D4E5F6", "A1-B2-C3-D4-E5-F6")]
    [InlineData(@"BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_LOCALMFG&0002\7&1A2B3C4D&0&00112233AABB_C00000000", "00-11-22-33-AA-BB")]
    [InlineData(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002046D_PID&B023\8&AB12&0&D1E2F3A4B5C6_C00000000", "D1-E2-F3-A4-B5-C6")]
    [InlineData(@"USB\VID_8087&PID_0026\5&1A2B3C4D&0&10", null)]
    public void ReadsTheDeviceAddressFromItsId(string id, string? expected) => Assert.Equal(expected, BluetoothCollector.DeviceAddress(id));
}
