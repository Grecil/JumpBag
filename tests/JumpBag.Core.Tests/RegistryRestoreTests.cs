using JumpBag.Core.Packs;
using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>Undoing a declarative registry write removes every key it created, and only those.</summary>
public sealed class RegistryRestoreTests : IDisposable
{
    private readonly string root = $@"Software\JumpBagRegistryRestoreTests-{Guid.NewGuid():N}";

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);

    private static RegistryWrite Write(string subkey) => new() { Path = $@"HKCU:\{subkey}", Name = "Flag", Type = "DWord", Value = "1" };

    [Fact]
    public void RemovesParentKeysTheWriteCreated()
    {
        // Like a policy under HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU when neither key existed.
        var write = Write($@"{root}\Policies\AU");
        var saved = StepRunner.RegistryValueState(write.Path, write.Name);
        Assert.Equal("Software", saved["existingParent"]!.ToString());

        RegistryWriter.Write(write, "test.policy");
        RegistryWriter.Restore(new System.Text.Json.Nodes.JsonObject { ["path"] = write.Path, ["name"] = write.Name }, saved);

        using var left = Registry.CurrentUser.OpenSubKey(root);
        Assert.Null(left);
    }

    [Fact]
    public void KeepsParentsThatHoldSomethingElseOrExistedBefore()
    {
        using (var existing = Registry.CurrentUser.CreateSubKey($@"{root}\Kept"))
            existing.SetValue("Other", 1);
        var write = Write($@"{root}\Kept\New\Deeper");
        var saved = StepRunner.RegistryValueState(write.Path, write.Name);

        RegistryWriter.Write(write, "test.policy");
        RegistryWriter.Restore(new System.Text.Json.Nodes.JsonObject { ["path"] = write.Path, ["name"] = write.Name }, saved);

        using var kept = Registry.CurrentUser.OpenSubKey($@"{root}\Kept");
        Assert.NotNull(kept);
        Assert.Equal(1, kept!.GetValue("Other"));
        Assert.Empty(kept.GetSubKeyNames());
    }

    [Fact]
    public void RestoresNumbersSavedAsText()
    {
        // A theme capture passed through PowerShell once saved DWORDs as "0" and bytes as "153".
        var key = $@"HKCU:\{root}\Numbers";
        RegistryWriter.Restore(new System.Text.Json.Nodes.JsonObject { ["path"] = key, ["name"] = "Dword" },
            System.Text.Json.Nodes.JsonNode.Parse("""{ "keyExists": true, "valueExists": true, "kind": "DWord", "value": "-2675036" }""")!);
        RegistryWriter.Restore(new System.Text.Json.Nodes.JsonObject { ["path"] = key, ["name"] = "Bytes" },
            System.Text.Json.Nodes.JsonNode.Parse("""{ "keyExists": true, "valueExists": true, "kind": "Binary", "value": ["153", 235, "0"] }""")!);

        using var written = Registry.CurrentUser.OpenSubKey($@"{root}\Numbers");
        Assert.Equal(-2675036, written!.GetValue("Dword"));
        Assert.Equal(new byte[] { 153, 235, 0 }, written.GetValue("Bytes"));
    }

    [Fact]
    public void PassesBuiltNumbersToScriptsAsNumbers()
    {
        Assert.Equal(5L, ScriptHost.ToPowerShell(System.Text.Json.Nodes.JsonValue.Create(5)));
        Assert.Equal(true, ScriptHost.ToPowerShell(System.Text.Json.Nodes.JsonValue.Create(true)));
        Assert.Equal("0", ScriptHost.ToPowerShell(System.Text.Json.Nodes.JsonValue.Create("0")));
    }

    [Fact]
    public void ANumberAndTheSameNumberAsTextAreTheSameState()
    {
        Assert.True(StepRunner.SameState(System.Text.Json.Nodes.JsonNode.Parse("""{ "a": [0, "x"] }"""), System.Text.Json.Nodes.JsonNode.Parse("""{ "a": ["0", "x"] }""")));
        Assert.False(StepRunner.SameState(System.Text.Json.Nodes.JsonNode.Parse("""{ "a": 0 }"""), System.Text.Json.Nodes.JsonNode.Parse("""{ "a": 1 }""")));
        Assert.False(StepRunner.SameState(System.Text.Json.Nodes.JsonNode.Parse("""{ "a": 0 }"""), System.Text.Json.Nodes.JsonNode.Parse("""{ "a": 0, "b": 0 }""")));
    }

    [Fact]
    public void OlderSavedStatesRemoveOnlyTheKeyItself()
    {
        var write = Write($@"{root}\Old\Key");
        var saved = new System.Text.Json.Nodes.JsonObject { ["keyExists"] = false, ["valueExists"] = false };

        RegistryWriter.Write(write, "test.policy");
        RegistryWriter.Restore(new System.Text.Json.Nodes.JsonObject { ["path"] = write.Path, ["name"] = write.Name }, saved);

        using var parent = Registry.CurrentUser.OpenSubKey($@"{root}\Old");
        Assert.NotNull(parent);
        Assert.Empty(parent!.GetSubKeyNames());
    }
}
