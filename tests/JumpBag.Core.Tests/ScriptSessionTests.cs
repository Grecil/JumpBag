using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>
/// The script session is full PowerShell: Windows' own modules are imported for the commands an action lists, and
/// anything else on PSModulePath (the user's own modules included) loads by command name.
/// </summary>
public sealed class ScriptSessionTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "jumpbag-session-tests", Guid.NewGuid().ToString("N"));

    public ScriptSessionTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void WindowsModulesWork()
    {
        var script = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(script, """
            function Probe {
                $os = Get-CimInstance -ClassName Win32_OperatingSystem
                $calc = @(Get-AppxPackage -Name 'Microsoft.WindowsCalculator')
                return @{ os = "$($os.Caption)"; appx = $calc.Count }
            }
            """);

        using var session = new ScriptSession();
        var result = (System.Collections.IDictionary)Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?>(), ["Get-CimInstance", "Get-AppxPackage"]))!;

        Assert.StartsWith("Microsoft Windows", (string)result["os"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void TheUsersOwnModulesLoadByCommandName()
    {
        var module = Path.Combine(folder, "modules", "JumpBagOwn");
        Directory.CreateDirectory(module);
        File.WriteAllText(Path.Combine(module, "JumpBagOwn.psm1"), "function Get-JumpBagOwn { 'own module ran' }");
        var script = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(script, "function Probe { Get-JumpBagOwn }");
        var previous = Environment.GetEnvironmentVariable("PSModulePath");
        Environment.SetEnvironmentVariable("PSModulePath", Path.Combine(folder, "modules") + ";" + previous);
        try
        {
            using var session = new ScriptSession();
            Assert.Equal("own module ran", Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?>(), [])));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", previous);
        }
    }

    /// <summary>
    /// Windows blocks script files unless someone allowed them, and that would block Windows' own modules here too
    /// (firewall, network, printers, Store apps).
    /// </summary>
    [Fact]
    public void ModulesLoadWhateverTheScriptPolicyOfThePcIs()
    {
        var script = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(script, "function Probe { \"$(Get-ExecutionPolicy -Scope Process)\" }");

        using var session = new ScriptSession();

        Assert.Equal("Bypass", Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?>(), [])));
    }

    /// <summary>The PowerShell engine reports usage to Microsoft, hosted too, unless told not to before it starts.</summary>
    [Fact]
    public void PowerShellsOwnTelemetryIsOff()
    {
        var script = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(script, "function Probe { $env:POWERSHELL_TELEMETRY_OPTOUT }");

        using var session = new ScriptSession();

        Assert.Equal("1", Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?>(), [])));
        Assert.False(Microsoft.PowerShell.Telemetry.ApplicationInsightsTelemetry.CanSendTelemetry);
    }

    [Fact]
    public void ScriptsCanCallDotNet()
    {
        var script = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(script, "function Probe { [System.Environment]::ProcessorCount }");

        using var session = new ScriptSession();

        Assert.Equal(Environment.ProcessorCount, Convert.ToInt32(Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?>(), [])), System.Globalization.CultureInfo.InvariantCulture));
    }
}
