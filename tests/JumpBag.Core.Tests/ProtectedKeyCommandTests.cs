using System.Text;
using JumpBag.Core.Safety;
using JumpBag.Engine;
using JumpBag.Engine.Session;

namespace JumpBag.Core.Tests;

/// <summary>reg subcommands and deleting or overwriting parents of protected registry keys.</summary>
public sealed class ProtectedKeyCommandTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "jumpbag-protected-key-tests", Guid.NewGuid().ToString("N"));

    public ProtectedKeyCommandTests() => Directory.CreateDirectory(scratch);

    public void Dispose() => Directory.Delete(scratch, recursive: true);

    [Theory]
    [InlineData(new[] { "copy", @"HKCU\Software\Safe", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "/f" }, "sign-in")]
    [InlineData(new[] { "copy", @"HKCU\Software\Safe", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/s", "/f" }, "sign-in")]
    [InlineData(new[] { "restore", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "backup.hiv" }, "sign-in")]
    [InlineData(new[] { "load", @"HKLM\SAM", "sam.hiv" }, "sign-in")]
    [InlineData(new[] { "load", @"HKLM\SOFTWARE", "sw.hiv" }, "sign-in")]
    [InlineData(new[] { "unload", @"HKLM\SAM" }, "sign-in")]
    [InlineData(new[] { "unload", @"HKLM\SYSTEM" }, "boot")]
    [InlineData(new[] { "delete", @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies", "/f" }, "security")]
    [InlineData(new[] { "delete", @"HKLM\SYSTEM\CurrentControlSet\Services", "/f" }, "security")]
    [InlineData(new[] { "delete", @"HKLM\SYSTEM\ControlSet002\Services\SharedAccess", "/f" }, "security")]
    [InlineData(new[] { "delete", @"HKLM\SYSTEM\CurrentControlSet\Control\Class", "/f" }, "driver")]
    [InlineData(new[] { "delete", @"HKCU\Software\Classes\ms-settings", "/f" }, "sign-in")]
    [InlineData(new[] { "delete", @"HKCU\Software\Classes", "/f" }, "sign-in")]
    public void FindsHazardsInRegSubcommands(string[] arguments, string expectedKind) =>
        Assert.Contains(ExecRunner.FindHazards("reg.exe", arguments), h => h.Kind == expectedKind);

    public static TheoryData<string[]> HarmlessRegCommands => new()
    {
        new[] { "copy", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", @"HKCU\Software\Backup", "/s" },
        new[] { "copy", @"HKCU\Software\Safe", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/f" }, // no /s: subkeys untouched
        new[] { "load", @"HKLM\TempHive", "temp.hiv" },
        new[] { "unload", @"HKLM\TempHive" },
        new[] { "delete", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/v", "RegisteredOwner", "/f" },
        new[] { "delete", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/va", "/f" },
        new[] { "delete", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/ve", "/f" },
        new[] { "delete", @"HKLM\SYSTEM\CurrentControlSet\Services\Fax", "/f" },
        new[] { "add", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "/v", "MyFlag", "/d", "1", "/f" },
    };

    [Theory]
    [MemberData(nameof(HarmlessRegCommands))]
    public void HarmlessRegSubcommandsHaveNoHazard(string[] arguments) =>
        Assert.Empty(ExecRunner.FindHazards("reg.exe", arguments));

    [Fact]
    public void RegFileDeletingAParentOfAProtectedKeyIsAHazard()
    {
        var path = Path.Combine(scratch, "parent.reg");
        File.WriteAllText(path, "Windows Registry Editor Version 5.00\r\n\r\n[-HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion]\r\n", Encoding.Unicode);

        Assert.NotEmpty(ExecRunner.FindHazards("reg.exe", ["import", path], scratch));
    }

    [Fact]
    public void RegFileSettingAValueUnderAParentKeyIsNot()
    {
        var path = Path.Combine(scratch, "safe.reg");
        File.WriteAllText(path, "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion]\r\n\"RegisteredOwner\"=\"Alice\"\r\n", Encoding.Unicode);

        Assert.Empty(ExecRunner.FindHazards("reg.exe", ["import", path], scratch));
    }

    [Theory]
    [InlineData(@"Remove-Item 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Recurse")]
    [InlineData(@"Remove-Item 'Registry::HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services' -Recurse")]
    [InlineData(@"ri 'HKCU:\Software\Classes\exefile' -Recurse")]
    [InlineData(@"Clear-Item 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies'")]
    [InlineData(@"Move-Item 'HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess' 'HKLM:\SOFTWARE\Old'")]
    [InlineData(@"Rename-Item 'HKLM:\SYSTEM\CurrentControlSet\Control\Class' 'ClassOld'")]
    public void PowerShellRemovingOrMovingAParentKeyIsAHazard(string script)
    {
        Assert.NotEmpty(ExecRunner.FindHazards("powershell.exe", ["-Command", script]));

        var path = Path.Combine(scratch, "probe.ps1");
        File.WriteAllText(path, script);
        Assert.NotEmpty(ScriptHazards.Find(path));
    }

    [Theory]
    [InlineData(@"Remove-Item 'HKLM:\SOFTWARE\MyApp' -Recurse")]
    [InlineData(@"New-Item 'HKLM:\SOFTWARE\Microsoft\MyApp'")]
    [InlineData(@"Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name RegisteredOwner")]
    [InlineData(@"Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name RegisteredOwner -Value Alice")]
    public void HarmlessPowerShellRegistryCommandsHaveNoHazard(string script)
    {
        Assert.Empty(ExecRunner.FindHazards("powershell.exe", ["-Command", script]));

        var path = Path.Combine(scratch, "probe.ps1");
        File.WriteAllText(path, script);
        Assert.Empty(ScriptHazards.Find(path));
    }

    [Theory]
    [InlineData(@"HKLM", "boot")]
    [InlineData(@"HKLM\SYSTEM", "boot")]
    [InlineData(@"HKLM\SYSTEM\ControlSet001\Control", "boot")]
    [InlineData(@"HKLM\SYSTEM\ControlSet002\Services", "security")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class", "driver")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Enum", "driver")]
    [InlineData(@"HKLM\SOFTWARE", "sign-in")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node", "sign-in")]
    [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft\Windows", "security")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies", "security")]
    [InlineData(@"HKCU", "sign-in")]
    [InlineData(@"HKCU\Software\Classes", "sign-in")]
    [InlineData(@"Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "sign-in")]
    public void CoversProtectedKeyFlagsParents(string path, string expectedKind) =>
        Assert.Equal(expectedKind, Hazards.CoversProtectedKey(path)?.Kind);

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon")] // protected key itself: Registry handles it
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows2")] // sibling prefix, not a parent
    [InlineData(@"HKCU\Software\Classes\Directory")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer")]
    [InlineData(@"HKLM\SOFTWARE\MyApp")]
    [InlineData(@"HKCR\CLSID")]
    public void CoversProtectedKeyLeavesUnrelatedAndExactKeysAlone(string path) =>
        Assert.Null(Hazards.CoversProtectedKey(path));
}
