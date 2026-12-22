using JumpBag.Core.Safety;
using JumpBag.Engine;
using JumpBag.Engine.Session;

namespace JumpBag.Core.Tests;

/// <summary>What counts as a hazard: script operations, registry locations and core services. Nothing here is refused.</summary>
public class HazardsTests
{
    [Theory]
    [InlineData("bcdedit /set {current} safeboot minimal", "boot")]
    [InlineData("bcdedit.exe /set {current} testsigning on", "boot")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring $true", "security")]
    [InlineData("Set-ItemProperty -Path $policy -Name DisableAntiSpyware -Value 1", "security")]
    [InlineData("reg add HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Features /v TamperProtection /d 0", "security")]
    [InlineData("Set-ItemProperty -Path $system -Name EnableLUA -Value 0", "security")]
    [InlineData("netsh advfirewall set allprofiles state off", "security")]
    [InlineData("Set-NetFirewallProfile -Profile Domain,Public -Enabled False", "security")]
    [InlineData("Remove-Item C:\\Windows\\System32\\drivers\\old.sys", "system-files")]
    [InlineData("Start-BootTrial -Settings $s -Description 'hypervisor off'", "boot-trial")]
    [InlineData("Add-MpPreference -ExclusionPath C:\\Code", "security")]
    [InlineData("Add-MpPreference -ExclusionProcess cl.exe", "security")]
    [InlineData("Set-MpPreference -ExclusionPath C:\\Code", "security")] // replaces the whole list
    [InlineData("Set-RegistryKeySecurity -Path $Path -TakeOwnership", "protected-key")]
    public void ScriptOperationsAreHazards(string command, string kind) =>
        Assert.Contains(Hazards.Script(command), h => h.Kind == kind);

    [Theory]
    [InlineData("bcdedit /enum")]
    [InlineData("bcdedit /timeout 5")] // the boot menu's wait can't stop Windows starting
    [InlineData("Remove-MpPreference -ExclusionPath C:\\Code")] // scanning again
    [InlineData("Add-MpPreference -ThreatIDDefaultAction_Ids 1")]
    [InlineData("Get-MpPreference")]
    [InlineData("Set-MpPreference -DisableRealtimeMonitoring $false")]
    [InlineData("Set-RegistryKeySecurity -Path $Path -Sddl $Captured.sddl")] // putting the saved owner back
    [InlineData("Get-ItemProperty -Path $system -Name EnableLUA")]
    [InlineData("Get-NetFirewallProfile")]
    [InlineData("Remove-Item $env:TEMP\\agent-cache -Recurse")]
    [InlineData("Invoke-Expression $code")] // running code from strings is just code now
    [InlineData("Set-ExecutionPolicy Bypass -Scope LocalMachine")]
    public void OrdinaryOperationsAreNot(string command) => Assert.Empty(Hazards.Script(command));

    [Theory]
    [InlineData(@"HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\notepad.exe", "Debugger", "sign-in")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell", "sign-in")]
    [InlineData(@"HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", "security")]
    [InlineData(@"HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender", "DisableAntiSpyware", "security")]
    [InlineData(@"HKLM:\SYSTEM\ControlSet001\Control\Session Manager", "BootExecute", "boot")]
    [InlineData(@"HKCU:\Software\Classes\ms-settings\shell\open\command", null, "sign-in")]
    [InlineData(@"HKLM:\SOFTWARE\JumpBag\Testing", "Disposable", "test-marker")]
    [InlineData(@"HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", "security")]
    public void RegistryHazards(string path, string? name, string kind)
    {
        var hazard = Hazards.Registry(path, name);

        Assert.NotNull(hazard);
        Assert.Equal(kind, hazard.Kind);
        Assert.False(string.IsNullOrWhiteSpace(hazard.WayBack));
    }

    [Fact]
    public void AMachineValueSetOnWinlogonIsStillAHazard()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "JumpBag.slnx")))
            root = root.Parent;

        Assert.Contains(PlanWinlogonShell(ActionCatalog.Load(Path.Combine(root.FullName, "packs")), "registry.machine-value.set").Hazards, h => h.Kind == "sign-in");
    }

    // Without a registry_write_allowed guard, only the write itself names the key.
    [Fact]
    public void ASetRegistryWithParametersNamesTheHazardAtTheFilledInPath()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/value.set.yaml", """
                id: demo.value.set
                version: 1.0.0
                title: Set a value
                tier: confirm
                elevation: required
                reboot: none
                touches: [registry]
                params:
                  path: { type: string, required: true, max_length: 512 }
                  name: { type: string, required: true, max_length: 255 }
                  type: { type: string, required: true, max_length: 20 }
                  value: { type: string, required: true, max_length: 255 }
                set_registry:
                  - { path: $path, name: $name, type: $type, value: $value }
                """)
            .Write("tests/value.Tests.ps1", TempPack.TestScript)
            .Write("tests/roundtrip.yaml", """
                cases:
                  - action: demo.value.set
                    params: { path: 'HKLM:\SOFTWARE\JumpBagPlaceholder', name: Flag, type: DWord, value: '1' }
                """);

        var plan = PlanWinlogonShell(ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!), "demo.value.set");

        Assert.Contains(plan.Hazards, h => h.Kind == "sign-in");
        Assert.Contains(plan.Steps, s => s.StartsWith(@"Set: HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\Shell = $x (String)", StringComparison.Ordinal));
    }

    // Planned only, never run.
    private static ActionPlan PlanWinlogonShell(ActionCatalog catalog, string action)
    {
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(Path.GetTempPath(), "agent-tests", Guid.NewGuid().ToString("N")));
        var plan = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true })).Plan(action,
            new Dictionary<string, string> { ["path"] = @"HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", ["name"] = "Shell", ["type"] = "String", ["value"] = "$x" });
        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
        return plan;
    }

    [Theory]
    [InlineData(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "AutoRestartShell")] // not one of the hazardous values
    [InlineData(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "DisableCAD")]
    public void OrdinaryRegistryWritesAreNot(string path, string name) => Assert.Null(Hazards.Registry(path, name));

    [Theory]
    [InlineData("Dhcp", "Manual", "Automatic", true)] // turned down
    [InlineData("WinDefend", "Disabled", "Automatic", true)]
    [InlineData("wuauserv", null, "Manual", true)] // changed without a start type
    [InlineData("wuauserv", "Manual", "Disabled", false)] // turned back on
    [InlineData("Dhcp", "Automatic", "Automatic", false)]
    [InlineData("Fax", "Disabled", "Manual", false)] // not a core service
    public void CoreServicesTurnedDownAreHazards(string service, string? startType, string? current, bool hazard)
    {
        var found = Hazards.Service(service, startType, current);

        Assert.Equal(hazard, found is not null);
        if (found is not null)
            Assert.Equal("core-service", found.Kind);
    }

    // Disabling a service through its registry key does what services.start-type.set does. `disk` is a boot driver
    // (Start 0) on every Windows; Fax is an ordinary service.
    [Theory]
    [InlineData(@"HKLM:\SYSTEM\CurrentControlSet\Services\RpcSs", "Start", "core-service")]
    [InlineData(@"HKLM:\SYSTEM\ControlSet001\Services\Dhcp", "ImagePath", "core-service")]
    [InlineData(@"HKLM:\SYSTEM\CurrentControlSet\Services\disk", "Start", "driver")]
    [InlineData(@"HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e967-e325-11ce-bfc1-08002be10318}", "UpperFilters", "driver")]
    [InlineData(@"HKLM:\SYSTEM\CurrentControlSet\Services\Fax", "Start", null)]
    [InlineData(@"HKLM:\SYSTEM\CurrentControlSet\Services\disk", "Description", null)]
    public void ServiceAndDriverKeysAreHazards(string path, string name, string? kind) =>
        Assert.Equal(kind, Hazards.Registry(path, name)?.Kind);

    // With the value: RpcSs is Automatic (2) on every Windows, so 2 leaves it on and 3 or 4 turns it down. A boot
    // driver's Start is a hazard whatever the value.
    [Theory]
    [InlineData("RpcSs", "2", null)]
    [InlineData("RpcSs", "0x2", null)]
    [InlineData("RpcSs", "3", "core-service")]
    [InlineData("RpcSs", "4", "core-service")]
    [InlineData("RpcSs", "0", "core-service")] // boot start isn't for services
    [InlineData("mpssvc", "2", null)] // on the security-service list too, and Automatic on every Windows
    [InlineData("disk", "0", "driver")]
    public void TheStartValueDecidesForCoreServices(string service, string value, string? kind) =>
        Assert.Equal(kind, Hazards.Registry($@"HKLM:\SYSTEM\CurrentControlSet\Services\{service}", "Start", value)?.Kind);

    [Theory]
    [InlineData("disk", "Disabled", "driver")]
    [InlineData("disk", "Automatic", "driver")] // the current start type of a driver isn't known here, so any change is one
    [InlineData("Fax", "Disabled", null)]
    public void BootDriversTurnedDownAreHazards(string service, string startType, string? kind) =>
        Assert.Equal(kind, Hazards.Service(service, startType)?.Kind);

    [Theory]
    [InlineData("Format-Volume -DriveLetter D -FileSystem NTFS", "disk")]
    [InlineData("Clear-Disk -Number 2 -RemoveData", "disk")]
    [InlineData("Remove-Partition -DiskNumber 2 -PartitionNumber 1", "disk")]
    [InlineData("diskpart.exe /s wipe.txt", "disk")]
    [InlineData("format.com D: /fs:ntfs /q", "disk")]
    [InlineData("pnputil.exe /delete-driver oem42.inf /uninstall", "driver")]
    [InlineData("Remove-WindowsDriver -Online -Driver oem42.inf", "driver")]
    [InlineData(@"C:\Windows\System32\diskpart.exe /s wipe.txt", "disk")] // a full path
    [InlineData("pnputil -delete-driver oem42.inf", "driver")]
    [InlineData("pnputil.exe oem42.inf -d", "driver")] // the old switch, last
    public void DiskWipesAndDriverRemovalAreHazards(string command, string kind) =>
        Assert.Contains(Hazards.Script(command), h => h.Kind == kind);

    [Theory]
    [InlineData("vssadmin delete shadows /for=D: /oldest", "recovery")]
    [InlineData("wbadmin.exe delete backup -keepVersions:3", "recovery")]
    [InlineData("Disable-ComputerRestore -Drive D:", "recovery")]
    [InlineData("wsl.exe --unregister Ubuntu", "personal-data")]
    [InlineData("manage-bde -off D:", "security")]
    [InlineData("manage-bde.exe /off D:", "security")]
    [InlineData("Disable-BitLocker -MountPoint D:", "security")]
    public void LosingBackupsADistroOrEncryptionIsAHazard(string command, string kind) =>
        Assert.Contains(Hazards.Script(command), h => h.Kind == kind);

    [Theory]
    [InlineData("vssadmin list shadows")]
    [InlineData("wbadmin get versions")]
    [InlineData("wsl --list --verbose")]
    [InlineData("wsl --terminate Ubuntu")]
    [InlineData("manage-bde -status D:")]
    [InlineData("Enable-ComputerRestore -Drive D:")]
    public void ReadingOrKeepingThemIsNot(string command) => Assert.Empty(Hazards.Script(command));

    // Undo can't bring these back, so the way back must say what can.
    [Theory]
    [InlineData("wsl --unregister Ubuntu", "wsl --export")]
    [InlineData("manage-bde -off D:", "manage-bde -on")]
    public void TheirWayBackIsReal(string command, string wayBack) =>
        Assert.Contains(wayBack, Assert.Single(Hazards.Script(command)).WayBack, StringComparison.Ordinal);

    [Theory]
    [InlineData("Get-Volume -DriveLetter D")]
    [InlineData("pnputil.exe /enum-drivers")]
    public void ReadingDisksAndDriversIsNot(string command) => Assert.Empty(Hazards.Script(command));

    [Theory]
    [InlineData(@"D:\System Volume Information")]
    [InlineData(@"C:\$Recycle.Bin\S-1-5-21-1-2-3-1001")]
    public void WindowsDriveHousekeepingIsAHazard(string path) => Assert.Equal("system-files", Hazards.Path(path)?.Kind);

    // sfc and DISM put back files, not owners: for a permissions change the way back is undo.
    [Theory]
    [InlineData(@"C:\Windows\System32\drivers")]
    [InlineData(@"D:\System Volume Information")]
    public void ThePermissionsWayBackIsUndo(string path) =>
        Assert.StartsWith("undo puts every item's owner and permissions back", Hazards.Path(path)!.WayBack, StringComparison.Ordinal);

    [Fact]
    public void TheCoreServiceWayBackDoesntPromiseUndoWorksWhenWindowsDoesnt() =>
        Assert.Contains("Windows RE", Hazards.Service("RpcSs", "Disabled", "Automatic")!.WayBack, StringComparison.Ordinal);

    [Theory]
    [InlineData(@"HKCU:\Software\X\", @"HKCU\Software\X")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\\X", @"HKLM\SOFTWARE\X")]
    [InlineData(@"HKCR:\x", null)]
    public void NormalizesRegistryPaths(string path, string? expected) => Assert.Equal(expected, RegistryPaths.Normalize(path));
}

/// <summary>Hazards found in parsed scripts: what a line-by-line text match would miss, and what it would wrongly flag.</summary>
public sealed class ScriptHazardsTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "jumpbag-hazard-tests", Guid.NewGuid().ToString("N"));

    public ScriptHazardsTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private List<Hazard> Find(string script)
    {
        var path = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(path, script);
        return ScriptHazards.Find(path);
    }

    [Theory]
    [InlineData("function F {\n    Set-MpPreference `\n        -DisableRealtimeMonitoring `\n        $true\n}", "Microsoft Defender")] // split with backticks
    [InlineData("function F {\n    $p = @{ Path = 'HKLM:\\SOFTWARE\\x'; Name = 'EnableLUA'; Value = 0 }\n    Set-ItemProperty @p\n}", "User Account Control")] // splatted
    [InlineData("function F { ri C:\\Windows\\System32\\drivers\\x.sys }", "System32")] // alias
    [InlineData("function F { bcdedit.exe /set '{current}' safeboot minimal }", "boot configuration")]
    [InlineData(@"function F { mi C:\Windows\System32\drivers\x.sys C:\x.sys }", "System32")] // moving it away deletes it
    [InlineData(@"function F { Set-Content -Path C:\Windows\SysWOW64\x.dll -Value 0 }", "System32")] // overwriting
    [InlineData("function F { icm { Set-MpPreference -DisableRealtimeMonitoring $true } }", "Microsoft Defender")] // inside Invoke-Command
    [InlineData(@"function F { Set-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\x.exe' -Name Debugger -Value 'y' }", "Image File Execution Options")] // a literal hazard key
    public void FindsHazardsInParsedCommands(string script, string expected)
    {
        var found = Find(script);

        Assert.Contains(found, h => h.What.Contains(expected, StringComparison.Ordinal));
        Assert.All(found, h => Assert.StartsWith("probe.ps1:", h.What, StringComparison.Ordinal)); // with its file and line
    }

    [Theory]
    [InlineData("function F {\n    # bcdedit /set is a hazard\n    Write-Output 'Run bcdedit /set yourself'\n}")] // comment and string
    [InlineData("function F { bcdedit /enum }")]
    [InlineData("function F { Remove-Item -LiteralPath $env:TEMP\\agent-cache -Recurse }")]
    [InlineData("function F { $w = $null; $w.DownloadString('https://example.com/x.ps1') | iex }")] // packs are code: not a hazard
    public void LeavesOrdinaryScriptsAlone(string script) => Assert.Empty(Find(script));

    [Theory]
    [InlineData("Set-Service RpcSs -StartupType Disabled")]
    [InlineData("sc.exe delete WinDefend")]
    [InlineData("takeown /f C:\\Windows")]
    [InlineData("reg.exe delete 'HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon' /v Shell /f")]
    [InlineData("sp 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon' Shell x")]
    public void APackScriptFindsWhatExecFinds(string line)
    {
        var found = Find(line);

        Assert.NotEmpty(found);
        Assert.Equal(ExecRunner.FindHazards("pwsh", ["-Command", line]).Select(h => h.Kind).Order(), found.Select(h => h.Kind).Order());
    }

    [Fact]
    public void ASplatMeansTheTableInItsOwnFunction()
    {
        // G's $p is harmless; F's $p is the one F splats. Resolving names across the whole script mixed them up.
        var script = "function G {\n    $p = @{ Path = 'HKCU:\\Software\\Demo'; Name = 'Flag'; Value = 1 }\n    Set-ItemProperty @p\n}\n" +
            "function F {\n    $p = @{ Path = 'HKLM:\\SOFTWARE\\x'; Name = 'EnableLUA'; Value = 0 }\n}";
        Assert.Empty(Find(script));

        var inherited = "$p = @{ Path = 'HKLM:\\SOFTWARE\\x'; Name = 'EnableLUA'; Value = 0 }\nfunction F { Set-ItemProperty @p }";
        Assert.Contains(Find(inherited), h => h.What.Contains("User Account Control", StringComparison.Ordinal)); // a script-level table is visible inside
    }
}
