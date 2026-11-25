using Agent.Core.Packs;
using Agent.Engine;
using Microsoft.Win32;

namespace Agent.Core.Tests;

/// <summary>Undoing a declarative registry write removes every key it created, and only those.</summary>
public sealed class RegistryRestoreTests : IDisposable
{
    private readonly string root = $@"Software\AgentRegistryRestoreTests-{Guid.NewGuid():N}";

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
