using System.Management.Automation;
using JumpBag.Core.Devices;

namespace JumpBag.Engine;

/// <summary>
/// Get-DriverInventory: the devices, installed drivers and matching driver store packages as pnputil's
/// /enum-devices /drivers XML, on every Windows version (pnputil writes it only on Windows 11 24H2 and
/// later; before that it's rebuilt from WMI and the INF files). -Device limits a rebuild to one device.
/// </summary>
[Cmdlet(VerbsCommon.Get, "DriverInventory")]
[OutputType(typeof(string))]
public sealed class DriverInventoryCommand : PSCmdlet
{
    [Parameter]
    public string? Device { get; set; }

    protected override void ProcessRecord()
    {
        var notes = new List<string>();
        var xml = DriverInventory.Xml(notes, Device is { Length: > 0 } name ? (_, device) => device == name : null)
            ?? throw new InvalidOperationException("Devices and drivers couldn't be listed. " + string.Join(" ", notes));
        WriteObject(xml);
    }
}
