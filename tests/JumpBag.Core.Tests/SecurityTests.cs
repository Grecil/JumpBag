using System.Text.Json.Nodes;
using JumpBag.Core.Safety;
using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>
/// What an elevated run may trust: admin-only locations, and journal entries checked again on undo so a
/// tampered entry can't steer a restore somewhere the action itself couldn't write.
/// </summary>
public sealed class SecurityTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-security-tests", Guid.NewGuid().ToString("N"));
    private readonly string keySubpath = $@"Software\JumpBagSecurityTests\{Guid.NewGuid():N}";

    public SecurityTests() => Directory.CreateDirectory(scratch);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(keySubpath + "-other", throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    [Fact]
    public void TrustsWindowsOwnFoldersButNotUserFolders()
    {
        Assert.Null(TrustedLocations.WhyNotAdminOnly(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules", "CimCmdlets")));

        var why = TrustedLocations.WhyNotAdminOnly(scratch);
        Assert.NotNull(why);
        Assert.Contains(scratch.TrimEnd('\\'), why, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnAdminOnlyFolderInsideAUserFolderIsStillNotTrusted()
    {
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return; // only an administrator can create one

        var folder = Path.Combine(scratch, "locked");
        TrustedLocations.CreateAdminOnly(folder);

        // The user owns the folder above it, so they could rename it away and put their own in its place.
        var why = TrustedLocations.WhyNotAdminOnly(folder);
        Assert.NotNull(why);
        Assert.Contains("owned by", why, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("function F { param($k) New-Item -Path \"HKCU:\\Software\\$k\" -Force }", true)]
    [InlineData("function F { param($k) Remove-Item -LiteralPath \"HKLM:\\SOFTWARE\\$k\" }", true)]
    [InlineData("function F { param($p) Set-ItemProperty -Path $p -Name X -Value 1 }", true)]
    [InlineData("function F { param($file) Remove-Item -LiteralPath $file -Force }", false)]
    [InlineData("function F { New-Item -Path 'HKCU:\\Software\\Fixed' -Force }", false)]
    public void FlagsRegistryWritesToComputedPaths(string script, bool computed)
    {
        var path = Path.Combine(scratch, "probe.ps1");
        File.WriteAllText(path, script);

        Assert.Equal(computed, ScriptHost.WritesComputedRegistryPaths(path, "F"));
    }

    [Fact]
    public void RestoringAProtectedValueIsRefused()
    {
        var args = new JsonObject { ["path"] = @"HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\notepad.exe", ["name"] = "Debugger" };
        var state = JsonNode.Parse("""{ "keyExists": true, "valueExists": true, "kind": "String", "value": "C:\\evil.exe" }""")!;

        var ex = Assert.Throws<EngineException>(() => RegistryWriter.Restore(args, state));

        Assert.Contains("protected", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UndoRestoresOnlyTheValuesATweakWrites()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", $$"""
                id: demo.flag.set
                version: 1.0.0
                title: Set a flag
                tier: auto-undo
                elevation: none
                reboot: none
                touches: [registry]
                set_registry:
                  - path: 'HKCU:\{{keySubpath}}'
                    name: Flag
                    type: DWord
                    value: '1'
                """);
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var engine = new TransactionEngine(ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!), journal, TestEngineOptions.Safe());
        var run = engine.Run("demo.flag.set", new Dictionary<string, string>(), new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);

        // Someone edits the saved state to point at a value the action never writes.
        var entry = journal.Load(run.Id)!;
        entry.Captured[0].Args!["path"] = $@"HKCU:\{keySubpath}-other";
        journal.Save(entry);

        var undo = engine.Undo(run.Id, new RunRequest(Approved: true));

        Assert.NotEqual(Outcomes.Undone, undo.Outcome);
        Assert.Contains(undo.Steps, s => s.Detail.Contains("doesn't write", StringComparison.Ordinal));
        using var other = Registry.CurrentUser.OpenSubKey(keySubpath + "-other");
        Assert.Null(other);
    }

    [Fact]
    public void UndoChecksTheSavedTargetAgain()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), journal, TestEngineOptions.Safe());
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = $@"HKCU:\{keySubpath}", ["name"] = "Flag", ["type"] = "DWord", ["value"] = "1" },
            new RunRequest(Approved: true));
        Assert.Equal(Outcomes.Committed, run.Outcome);

        // Someone edits the saved parameters to aim the undo at a key used to bypass UAC.
        var entry = journal.Load(run.Id)!;
        entry.Parameters["path"] = @"HKCU:\Software\Classes\ms-settings\shell\open\command";
        journal.Save(entry);

        var undo = engine.Undo(run.Id, new RunRequest(Approved: true));

        Assert.Equal(Outcomes.Refused, undo.Outcome);
        Assert.Contains("registry_write_allowed", undo.Error!, StringComparison.Ordinal);
    }
}
