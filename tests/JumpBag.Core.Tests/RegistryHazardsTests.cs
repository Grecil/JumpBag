using JumpBag.Core.Safety;

namespace JumpBag.Core.Tests;

/// <summary>Registry hazards for the filter drivers of devices.</summary>
public sealed class RegistryHazardsTests
{
    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Enum\USB\VID_1234&PID_5678\123", "UpperFilters", "driver")]
    [InlineData(@"HKLM\SYSTEM\ControlSet001\Enum\PCI\VEN_1234&DEV_5678\4&abc&0&00", "LowerFilters", "driver")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Enum\USB\VID_1234&PID_5678\123", "FriendlyName", null)]
    public void DeviceKeyFilterValuesAreDriverHazards(string path, string name, string? kind) =>
        Assert.Equal(kind, Hazards.Registry(path, name)?.Kind);

    // kbdclass filters the keyboard class on every Windows, with Start 3. Only a core service can be turned back on.
    [Theory]
    [InlineData("2")]
    [InlineData("3")]
    public void AFilterDriversStartIsAHazardEvenWhenTurnedOnOrLeft(string value) =>
        Assert.Equal("driver", Hazards.Registry(@"HKLM\SYSTEM\CurrentControlSet\Services\kbdclass", "Start", value)?.Kind);
}
