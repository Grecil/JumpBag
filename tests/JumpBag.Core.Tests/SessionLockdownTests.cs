using System.Management.Automation.Runspaces;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>
/// The script session never loads PowerShell modules from folders a normal user can change: module
/// auto-loading is off, so every command a pack declares must be built in, provided by the engine, a
/// trusted Windows module imported from System32, or a program.
/// </summary>
public sealed class SessionLockdownTests
{
    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    [Fact]
    public void EveryDeclaredCommandResolvesWithoutAutoloading()
    {
        var builtIn = ScriptSession.CreateState().Commands.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unresolved = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in ActionCatalog.Load(Packs()).Actions)
        {
            foreach (var command in action.Manifest.Commands)
            {
                if (command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || builtIn.Contains(command) || ScriptHost.TrustedModuleFor(command) is not null)
                    continue;
                unresolved.Add($"{command} ({action.Id})");
            }
        }

        Assert.True(unresolved.Count == 0, "Needs auto-loading: " + string.Join(", ", unresolved));
    }

    [Fact]
    public void TrustedWindowsModulesWorkWithAutoloadingOff()
    {
        // CimCmdlets and Appx used to arrive by auto-loading; now they're imported from System32 by path.
        var folder = Path.Combine(Path.GetTempPath(), "agent-lockdown-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var script = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(script, """
            function Probe {
                $os = Get-CimInstance -ClassName Win32_OperatingSystem
                $calc = @(Get-AppxPackage -Name 'Microsoft.WindowsCalculator')
                return @{ os = "$($os.Caption)"; appx = $calc.Count }
            }
            """);
        try
        {
            using var session = new ScriptSession();
            var result = (System.Collections.IDictionary)Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?>(), ["Get-CimInstance", "Get-AppxPackage"]))!;

            Assert.StartsWith("Microsoft Windows", (string)result["os"]!, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ACommandFromAUserModuleFolderIsNotLoaded()
    {
        // A module planted in a folder on PSModulePath, as a normal user could in Documents.
        var folder = Path.Combine(Path.GetTempPath(), "agent-lockdown-tests", Guid.NewGuid().ToString("N"));
        var module = Path.Combine(folder, "modules", "JumpBagPlanted");
        Directory.CreateDirectory(module);
        File.WriteAllText(Path.Combine(module, "JumpBagPlanted.psm1"), "function Get-JumpBagPlanted { 'planted code ran' }");
        var script = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(script, "function Probe { Get-JumpBagPlanted }");
        var previous = Environment.GetEnvironmentVariable("PSModulePath");
        Environment.SetEnvironmentVariable("PSModulePath", Path.Combine(folder, "modules") + ";" + previous);
        try
        {
            using var session = new ScriptSession();
            var ex = Assert.ThrowsAny<Exception>(() => session.Invoke(script, "Probe", new Dictionary<string, object?>(), ["Get-JumpBagPlanted"]));

            Assert.DoesNotContain("planted code ran", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", previous);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ModuleAutoloadingIsOff()
    {
        var state = ScriptSession.CreateState();

        var preference = Assert.Single(state.Variables, v => v.Name == "PSModuleAutoLoadingPreference");
        Assert.Equal(System.Management.Automation.PSModuleAutoLoadingPreference.None, preference.Value);
    }
}
