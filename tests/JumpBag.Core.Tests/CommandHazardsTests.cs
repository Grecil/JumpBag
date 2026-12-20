using System.Text;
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
}
