using System.Text;
using JumpBag.Core.Safety;
using JumpBag.Engine;
using JumpBag.Engine.Session;

namespace JumpBag.Core.Tests;

/// <summary>PowerShell option parsing for exec hazard checks, covering Windows PowerShell and PowerShell 7.</summary>
public sealed class CommandHazardsTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "jumpbag-command-hazards-tests", Guid.NewGuid().ToString("N"));

    public CommandHazardsTests() => Directory.CreateDirectory(scratch);

    public void Dispose() => Directory.Delete(scratch, recursive: true);

    [Theory]
    [InlineData("powershell.exe", new[] { "-exec", "bypass", "bcdedit", "/set", "{current}", "safeboot", "minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-exe", "bypass", "bcdedit /set {current} testsigning on" }, "boot")]
    [InlineData("powershell.exe", new[] { "-executionpolicy", "bypass", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "--exec", "bypass", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "/exec", "bypass", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "/ep", "bypass", "/co", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-ex", "bypass", "-com", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-wo", "C:\\temp", "-wi", "Hidden", "-c", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-in", "Text", "-ou", "Text", "-ve", "5.1", "-c", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-i", "Text", "-o", "Text", "-c", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-config", "Microsoft.PowerShell", "-psconsolefile", "x.psc1", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-nop", "-noni", "-nol", "-noe", "-st", "-exec", "Bypass", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("powershell.exe", new[] { "-imp", "-m", "-exec", "Bypass", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("pwsh.exe", new[] { "-i", "-c", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("pwsh.exe", new[] { "-l", "-sshs", "-noprofilel", "-cwa", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("pwsh.exe", new[] { "-settings", "custom.json", "-configurationfile", "a.pssc", "-custompipename", "p", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("pwsh.exe", new[] { "-se", "custom.json", "-cu", "p", "-commandwithargs", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("pwsh.exe", new[] { "-wd", "C:\\temp", "--command", "bcdedit /set {current} safeboot minimal" }, "boot")]
    [InlineData("pwsh.exe", new[] { "-nop", "--", "bcdedit /set {current} safeboot minimal" }, "boot")]
    public void FindsHazardsPastPowerShellOptions(string program, string[] arguments, string kind) =>
        Assert.Contains(ExecRunner.FindHazards(program, arguments), h => h.Kind == kind);

    [Theory]
    [InlineData("powershell.exe", new[] { "-exec", "bypass", "Get-Date" })]
    [InlineData("powershell.exe", new[] { "-ep", "bypass", "-c", "bcdedit /enum" })]
    [InlineData("powershell.exe", new[] { "/exec", "bypass", "/co", "Get-Service WinDefend" })]
    [InlineData("powershell.exe", new[] { "--exec", "bypass", "--nop", "Get-Process" })]
    [InlineData("powershell.exe", new[] { "-NoProfile", "-exec" })]
    [InlineData("powershell.exe", new[] { "-NoProfile", "-EncodedCommand" })]
    [InlineData("powershell.exe", new[] { "-Help", "bcdedit /set {current} safeboot minimal" })]
    [InlineData("powershell.exe", new[] { "-?", "bcdedit /set {current} safeboot minimal" })]
    [InlineData("powershell.exe", new[] { "/?", "bcdedit /set {current} safeboot minimal" })]
    [InlineData("pwsh.exe", new[] { "-i", "-c", "Get-Date" })]
    [InlineData("pwsh.exe", new[] { "-settings", "custom.json", "Get-Date" })]
    public void HarmlessPowerShellOptionsAndCommandsHaveNoHazard(string program, string[] arguments) =>
        Assert.Empty(ExecRunner.FindHazards(program, arguments));

    [Theory]
    [InlineData("-fi")]
    [InlineData("-fil")]
    [InlineData("/f")]
    [InlineData("--file")]
    public void FindsHazardsInFileOptionPrefixes(string fileOption)
    {
        File.WriteAllText(Path.Combine(scratch, "tweak.ps1"), "bcdedit /set {current} testsigning on");

        Assert.Contains(ExecRunner.FindHazards("powershell.exe", ["-exec", "bypass", fileOption, @".\tweak.ps1"], scratch), h => h.Kind == "boot");
    }

    [Theory]
    [InlineData("-e")]
    [InlineData("-ec")]
    [InlineData("-en")]
    [InlineData("-enc")]
    [InlineData("/ec")]
    [InlineData("--encodedcommand")]
    public void DecodesEncodedCommandOptionPrefixes(string option)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("bcdedit /set {current} testsigning on"));

        Assert.Contains(ExecRunner.FindHazards("powershell.exe", ["-exec", "bypass", option, encoded]), h => h.Kind == "boot");
    }

    [Fact]
    public void SkipsEncodedArgumentsBeforeEncodedCommand()
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("bcdedit /set {current} safeboot minimal"));

        Assert.Contains(ExecRunner.FindHazards("powershell.exe", ["-ea", "AAAA", "-en", encoded]), h => h.Kind == "boot");
    }

    [Fact]
    public void UnknownOptionStopsOptionParsingLikePowerShell()
    {
        Assert.Equal("-UnknownOpt bcdedit /enum", ExecRunner.PowerShellScript(["-NoProfile", "-UnknownOpt", "bcdedit", "/enum"]));
    }

    [Theory]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:$true", "security")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:1", "security")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:true", "security")]
    [InlineData("Set-MpPreference -DisableRea:$true", "security")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:'true'", "security")]
    [InlineData("Add-MpPreference -ExclusionPath:C:\\Code", "security")]
    [InlineData("Add-MpPreference -ExclusionPa:C:\\Code", "security")]
    [InlineData("Add-MpPreference -ExclusionPr:cl.exe", "security")]
    [InlineData("Add-MpPreference -ExclusionE:.tmp", "security")]
    [InlineData("Add-MpPreference -ExclusionI:1.2.3.4", "security")]
    [InlineData("Set-MpPreference -ExclusionPa C:\\Code", "security")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:False", "security")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:$false", "security")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:0", "security")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:'False'", "security")]
    [InlineData("Set-RegistryKeySecurity -Path HKLM:\\SOFTWARE\\X -t", "protected-key")]
    [InlineData("Set-RegistryKeySecurity -Path HKLM:\\SOFTWARE\\X -TakeO", "protected-key")]
    [InlineData("Set-ItemProperty -Path:HKLM:\\SOFTWARE\\X -N:EnableLUA -V:0", "security")]
    [InlineData("Set-ItemProperty -Path:HKLM:\\SOFTWARE\\X -N:TamperProtection -V:0", "security")]
    [InlineData("Set-ItemProperty -Path:HKLM:\\SOFTWARE\\X -N:DisableRealtimeMonitoring -V:1", "security")]
    public void ColonBoundAndShortenedParametersAreHazards(string command, string kind) =>
        Assert.Contains(Hazards.Script(command), h => h.Kind == kind);

    [Theory]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:$false")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:0")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:false")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:True")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:$true")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:1")]
    [InlineData("Set-RegistryKeySecurity -Path HKLM:\\SOFTWARE\\X -TakeOwnership:$false")]
    [InlineData("Set-RegistryKeySecurity -Path C:\\my-tool -Sddl 'O:BA'")]
    public void HarmlessColonBoundAndShortenedParametersAreNot(string command) =>
        Assert.Empty(Hazards.Script(command));

    [Theory]
    [InlineData("Set-Service -N:RpcSs -Start:Disabled", "core-service")]
    [InlineData("Set-Service -Na RpcSs -Startup Disabled", "core-service")]
    [InlineData("Set-Service -Name RpcSs -StartupType:Disabled", "core-service")]
    [InlineData("Set-Service -StartupType Disabled -PassThru RpcSs", "core-service")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:$true", "security")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:False", "security")]
    [InlineData("Add-MpPreference -ExclusionPa:C:\\Code", "security")]
    public void FindsColonBoundAndShortenedParametersThroughExec(string script, string kind) =>
        Assert.Contains(ExecRunner.FindHazards("powershell.exe", ["-Command", script]), h => h.Kind == kind);

    [Theory]
    [InlineData("Set-Service -Name RpcSs -Status Stopped")]
    [InlineData("Set-Service -Name RpcSs -Sta Disabled")]
    [InlineData("Set-Service -Name:Fax -Start:Disabled")]
    [InlineData("Set-Service -N:RpcSs -Start:Automatic")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring:$false")]
    [InlineData("Set-NetFirewallProfile -Profile Domain -Enabled:True")]
    public void LeavesHarmlessExecParametersAlone(string script) =>
        Assert.Empty(ExecRunner.FindHazards("powershell.exe", ["-Command", script]));

    [Fact]
    public void FindsColonBoundAndShortenedParametersInScriptFiles()
    {
        var path = Path.Combine(scratch, "probe.ps1");
        File.WriteAllText(path, """
            function Test-It {
                Set-MpPreference -DisableRealtimeMonitoring:$true
                Set-NetFirewallProfile -Enabled:False
                Add-MpPreference -ExclusionPa:C:\Code
                Set-MpPreference -DisableBehaviorMonitoring:$false
            }
            """);

        var found = ScriptHazards.Find(path);
        Assert.Equal(3, found.Count);
    }
}
