using JumpBag.Core.Packs;

namespace JumpBag.Core.Tests;

public class PackValidatorTests
{
    private static List<string> ErrorCodes(TempPack pack) =>
        PackValidator.Validate(pack.Dir).Issues
            .Where(issue => issue.Severity == Severity.Error)
            .Select(issue => issue.Code)
            .ToList();

    private static TempPack WithAction(string actionYaml) =>
        TempPack.Valid().Write("actions/flag.set.yaml", actionYaml);

    [Fact]
    public void ValidPack_HasNoIssues()
    {
        using var pack = TempPack.Valid();

        var report = PackValidator.Validate(pack.Dir);

        Assert.Empty(report.Issues);
        Assert.Equal("demo", report.PackName);
        Assert.Equal(1, report.ActionCount);
    }

    [Fact]
    public void EmptyPack_IsValid()
    {
        using var pack = new TempPack().Write("pack.yaml", TempPack.PackYaml);

        var report = PackValidator.Validate(pack.Dir);

        Assert.False(report.HasErrors);
        Assert.Equal(0, report.ActionCount);
    }

    [Fact]
    public void MissingPackYaml_IsAnError()
    {
        using var pack = new TempPack();

        Assert.Contains("pack.missing", ErrorCodes(pack));
    }

    [Fact]
    public void FolderNameMustMatchPackName()
    {
        using var pack = new TempPack("other").Write("pack.yaml", TempPack.PackYaml);

        Assert.Contains("pack.folder", ErrorCodes(pack));
    }

    [Fact]
    public void UnknownKey_IsAnError()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("rollback:", "rolback:"));

        Assert.Contains("yaml.invalid", ErrorCodes(pack));
    }

    [Fact]
    public void ReversibleAction_WithoutRollback_IsAnError()
    {
        using var pack = WithAction(TempPack.ActionYaml
            .Replace("- registry_value: { path: 'HKCU:\\Software\\Test', name: Flag }", "- service_state: { name: Spooler }")
            .Replace("rollback: flag.ps1#Rollback", ""));

        Assert.Contains("action.rollback", ErrorCodes(pack));
    }

    [Fact]
    public void ReversibleAction_ThatOnlySavesRegistryValues_NeedsNoRollback()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("rollback: flag.ps1#Rollback", ""));

        Assert.DoesNotContain("action.rollback", ErrorCodes(pack));
    }

    [Fact]
    public void ReversibleAction_WithoutCapture_IsAnError()
    {
        var yaml = TempPack.ActionYaml.ReplaceLineEndings("\n").Replace(
            "capture:\n  - registry_value: { path: 'HKCU:\\Software\\Test', name: Flag }\n",
            "");
        Assert.DoesNotContain("capture:", yaml);
        using var pack = WithAction(yaml);

        Assert.Contains("action.capture", ErrorCodes(pack));
    }

    [Fact]
    public void IrreversibleAction_NeedsAReason()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("tier: auto-undo", "tier: confirm\nirreversible: true"));

        var report = PackValidator.Validate(pack.Dir);

        Assert.Contains(report.Issues, issue => issue.Code == "action.irreversible-reason");
        Assert.Contains(report.Issues, issue => issue is { Code: "action.rollback-ignored", Severity: Severity.Warning });
    }

    [Fact]
    public void IrreversibleAction_CannotBeAutoUndo()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace(
            "tier: auto-undo",
            "tier: auto-undo\nirreversible: true\nirreversible_reason: Deletes files"));

        Assert.Contains("action.irreversible-tier", ErrorCodes(pack));
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("cmd.exe")]
    [InlineData("Start-Process")]
    [InlineData("Invoke-Expression")]
    public void ShellsAndScriptHostsAreAllowed(string command)
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("commands: [Set-ItemProperty]", $"commands: [Set-ItemProperty, {command}]"));

        Assert.Empty(ErrorCodes(pack));
    }

    [Theory]
    [InlineData("recipe: setting", null)]
    [InlineData("recipe: temporary", null)]
    [InlineData("recipe: forever", "action.recipe")]
    [InlineData("state:\n  - registry_value_equals: { path: 'HKCU:\\Software\\Test', name: Flag, value: '1' }", null)]
    [InlineData("recipe: one-off\nstate:\n  - registry_value_equals: { path: 'HKCU:\\Software\\Test', name: Flag, value: '1' }", "action.state")]
    [InlineData("state:\n  - registry_value_equalz: { path: 'HKCU:\\Software\\Test', name: Flag, value: '1' }", "action.state")]
    [InlineData("setting_key: []", null)]
    [InlineData("params:\n  name: { type: string }\nsetting_key: [name]", null)]
    [InlineData("params:\n  name: { type: string }\nsetting_key: [nmae]", "action.setting-key")]
    [InlineData("recipe: one-off\nsetting_key: []", "action.setting-key")]
    public void ChecksHowARecipeTreatsTheAction(string extra, string? error)
    {
        using var pack = WithAction(TempPack.ActionYaml.ReplaceLineEndings("\n") + "\n" + extra + "\n");

        var errors = ErrorCodes(pack);

        if (error is null)
            Assert.Empty(errors);
        else
            Assert.Contains(error, errors);
    }

    /// <summary>
    /// A .set action replaces a value, so without setting_key every parameter counts, the value included, and export
    /// keeps a replaced value that drift then reports as changed back.
    /// </summary>
    [Theory]
    [InlineData("demo.flag.set", "params:\n  name: { type: string }", true)]
    [InlineData("demo.flag.set", "params:\n  name: { type: string }\nsetting_key: [name]", false)]
    [InlineData("demo.flag.set", "params:\n  name: { type: string }\nrecipe: one-off", false)]
    [InlineData("demo.flag.set", "", false)]
    [InlineData("demo.flag.add", "params:\n  name: { type: string }", false)]
    public void AsksASetActionWhichParametersNameTheSetting(string id, string extra, bool warned)
    {
        using var pack = WithAction(TempPack.ActionYaml.ReplaceLineEndings("\n").Replace("id: demo.flag.set", "id: " + id) + "\n" + extra + "\n");

        var report = PackValidator.Validate(pack.Dir);

        Assert.Equal(warned, report.Issues.Any(issue => issue is { Code: "action.setting-key", Severity: Severity.Warning }));
    }

    private const string TweakYaml = """
        id: demo.flag.set
        version: 1.0.0
        title: A tweak
        tier: auto-undo
        elevation: none
        reboot: none
        touches: [registry]
        set_registry:
          - path: 'HKCU:\Software\Test'
            name: Flag
            type: DWord
            value: '1'
        """;

    private static TempPack WithTweak(string yaml) => new TempPack()
        .Write("pack.yaml", TempPack.PackYaml)
        .Write("actions/flag.set.yaml", yaml)
        .Write("tests/flag.Tests.ps1", TempPack.TestScript);

    [Fact]
    public void DeclarativeTweak_IsValidWithoutScripts()
    {
        using var pack = WithTweak(TweakYaml);

        Assert.Empty(ErrorCodes(pack));
    }

    [Theory]
    [InlineData(@"HKLM:\SOFTWARE\Example", "Flag", "action.elevation")]
    [InlineData(@"HKCU:\Software\Policies\Example", "Flag", "action.elevation")]
    [InlineData(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "Flag", "action.elevation")]
    [InlineData(@"HKCR:\Example", "Flag", "action.set-registry")]
    public void DeclarativeTweak_RefusesMissingElevation(string path, string name, string code)
    {
        using var pack = WithTweak(TweakYaml.Replace(@"HKCU:\Software\Test", path).Replace("name: Flag", $"name: {name}"));

        Assert.Contains(code, ErrorCodes(pack));
    }

    [Fact]
    public void DeclarativeTweak_ChecksValueTypes()
    {
        using var pack = WithTweak(TweakYaml.Replace("value: '1'", "value: '0x10'"));

        Assert.Contains("action.set-registry", ErrorCodes(pack));
    }

    [Fact]
    public void DeclarativeTweak_CannotBeMixedWithScripts()
    {
        using var pack = WithTweak(TweakYaml + "\napply: flag.ps1#Apply\n");

        Assert.Contains("action.set-registry", ErrorCodes(pack));
    }

    [Fact]
    public void NeverTier_IsRejectedInPacks()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("tier: auto-undo", "tier: never"));

        Assert.Contains("action.tier-never", ErrorCodes(pack));
    }

    [Fact]
    public void BootAction_WithoutATrial_IsAnError()
    {
        // A boot change is tried once (Start-BootTrial); a dead-man check can't run before Windows starts.
        using var pack = WithAction(TempPack.ActionYaml.Replace("touches: [registry]", "touches: [boot]"));

        var codes = ErrorCodes(pack);
        Assert.Contains("action.boot-trial", codes);
        Assert.DoesNotContain("action.deadman", codes);
    }

    [Theory]
    [InlineData(@"'HKLM:\SOFTWARE\Test\$name'", true)] // stays as written: only ${name} is replaced inside a string
    [InlineData(@"'HKLM:\SOFTWARE\Test\${name}'", false)]
    [InlineData("$name", false)] // the whole value is fine
    [InlineData(@"'C:\$Recycle.Bin\$Windows.~BT'", false)] // folders, not parameters this action has
    public void AParameterInsideAStringMustBeBraced(string path, bool error)
    {
        var yaml = TempPack.ActionYaml.Replace(@"path: 'HKCU:\Software\Test', name: Flag }", $"path: {path}, name: Flag }}") // the capture step
            + "\nparams:\n  name:\n    type: string\n    required: true\n    max_length: 50\n";
        Assert.Contains(path, yaml);
        using var pack = WithAction(yaml);

        Assert.Equal(error, ErrorCodes(pack).Contains("action.parameter-reference"));
    }

    // What a parameter holds is known only at plan time, so only the literal parts are checked.
    [Theory]
    [InlineData("$text", "$text", "$text", null)]
    [InlineData(@"'HKCU:\Software\${text}'", "DWord", "$text", null)]
    [InlineData(@"'HKCU:\Software\${text}'", "DWord", "'0x10'", "action.set-registry")]
    [InlineData(@"'HKLM:\SOFTWARE\${text}'", "DWord", "$text", "action.elevation")]
    [InlineData(@"'HKCU:\Software\$text'", "DWord", "'1'", "action.parameter-reference")]
    public void ASetRegistryParameterIsNotTypeChecked(string path, string type, string value, string? error)
    {
        using var pack = WithTweak(TweakYaml.Replace(@"'HKCU:\Software\Test'", path).Replace("type: DWord", $"type: {type}").Replace("value: '1'", $"value: {value}")
            + "\nparams:\n  text:\n    type: string\n    required: true\n    max_length: 50\n");
        pack.Write("tests/roundtrip.yaml", "cases:\n  - action: demo.flag.set\n    params: { text: x }\n");

        Assert.Equal(error is null ? [] : new[] { error }, ErrorCodes(pack));
    }

    // Earlier versions loaded a pack with one of these mistakes, so only 'jumpbag pack validate' reports it.
    [Theory]
    [InlineData("name: Flag", "name: Flag\n    name: Flag", "yaml.duplicate-key")]
    [InlineData("value: '1'", "value: $other", "action.unknown-parameter")]
    [InlineData("name: Flag", "name: 'a${other}'", "action.unknown-parameter")]
    [InlineData("value: '1'", "value: '007'", "action.leading-zero")]
    public void AMistakeEarlierVersionsDidntReportStillLoads(string from, string to, string code)
    {
        Assert.Contains(from, TweakYaml);
        using var pack = WithTweak(TweakYaml.Replace(from, to));

        Assert.Equal([code], ErrorCodes(pack));
        var catalog = JumpBag.Engine.ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!);
        Assert.Empty(catalog.Problems);
        Assert.NotNull(catalog.Find("demo.flag.set"));
    }

    [Fact]
    public void BootMenuAction_NeedsNoTrial() =>
        Assert.DoesNotContain("action.boot-trial", ErrorCodes(WithAction(TempPack.ActionYaml.Replace("touches: [registry]", "touches: [boot-menu]"))));

    [Fact]
    public void NetworkAction_WithoutDeadman_IsAnError()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("touches: [registry]", "touches: [network]"));

        Assert.Contains("action.deadman", ErrorCodes(pack));
    }

    [Fact]
    public void NetworkAction_WithDeadman_IsValid()
    {
        var yaml = TempPack.ActionYaml.Replace("touches: [registry]", "touches: [network]")
            + "\ndeadman:\n  window_s: 60\n  check: internet_reachable\n";
        using var pack = WithAction(yaml);

        Assert.Empty(ErrorCodes(pack));
    }

    [Fact]
    public void Deadman_CannotUseAScriptCheck()
    {
        var yaml = TempPack.ActionYaml.Replace("touches: [registry]", "touches: [network]")
            + "\ndeadman:\n  window_s: 60\n  check: script\n";
        using var pack = WithAction(yaml);

        Assert.Contains("action.deadman-check", ErrorCodes(pack));
    }

    [Fact]
    public void ActionIdMustStartWithPackName()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("id: demo.flag.set", "id: other.flag.set"));

        Assert.Contains("action.id-prefix", ErrorCodes(pack));
    }

    [Fact]
    public void ManifestFileNameMustMatchActionId()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/wrong-name.yaml", TempPack.ActionYaml)
            .Write("actions/flag.ps1", TempPack.Script)
            .Write("tests/flag.Tests.ps1", TempPack.TestScript);

        Assert.Contains("action.file-name", ErrorCodes(pack));
    }

    [Fact]
    public void UnknownCaptureProvider_IsAnError()
    {
        using var pack = WithAction(TempPack.ActionYaml.Replace("- registry_value:", "- registry_snapshot:"));

        Assert.Contains("action.capture", ErrorCodes(pack));
    }

    [Fact]
    public void MissingScriptFunction_IsAnError()
    {
        using var pack = TempPack.Valid().Write("actions/flag.ps1", "function Apply { }");

        Assert.Contains("action.script-function", ErrorCodes(pack));
    }

    [Fact]
    public void FunctionNamePrefix_DoesNotCountAsDefinition()
    {
        using var pack = TempPack.Valid().Write("actions/flag.ps1", "function Apply { }\nfunction Rollback-Helper { }");

        Assert.Contains("action.script-function", ErrorCodes(pack));
    }

    [Fact]
    public void MissingScript_IsAnError()
    {
        using var pack = TempPack.Valid().Write("actions/flag.set.yaml", TempPack.ActionYaml.Replace("flag.ps1#Apply", "missing.ps1#Apply"));

        Assert.Contains("action.script-missing", ErrorCodes(pack));
    }

    [Fact]
    public void ActionsWithoutTests_IsAnError()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", TempPack.ActionYaml)
            .Write("actions/flag.ps1", TempPack.Script);

        Assert.Contains("pack.tests", ErrorCodes(pack));
    }

    // A hazard is named in the plan when the action runs; it isn't a validation error.
    [Fact]
    public void ScriptUsingAHazardousOperation_IsValid()
    {
        using var pack = TempPack.Valid().Write("actions/flag.ps1", TempPack.Script + "\nfunction Helper { bcdedit /set nx AlwaysOff }");

        Assert.Empty(ErrorCodes(pack));
    }
}
