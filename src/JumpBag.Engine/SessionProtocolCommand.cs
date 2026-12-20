using System.Management.Automation;
using JumpBag.Core.Insight;

namespace JumpBag.Engine;

/// <summary>Get-SessionProtocolType: how the person is connected. 0 at the PC itself, 2 over Remote Desktop, -1 when Windows doesn't say.</summary>
[Cmdlet(VerbsCommon.Get, "SessionProtocolType")]
[OutputType(typeof(int))]
public sealed class GetSessionProtocolTypeCommand : PSCmdlet
{
    protected override void ProcessRecord() => WriteObject(Elevation.SessionProtocolType());
}
