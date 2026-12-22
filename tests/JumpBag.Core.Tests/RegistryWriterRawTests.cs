using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using JumpBag.Engine;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace JumpBag.Core.Tests;

/// <summary>Raw registry values (REG_NONE, odd-sized DWORD and QWORD) survive capture and restore.</summary>
public sealed class RegistryWriterRawTests : IDisposable
{
    private readonly string subkey = $@"Software\JumpBagPlaceholder\{Guid.NewGuid():N}";

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(subkey, throwOnMissingSubKey: false);

    private string KeyPath => $@"HKCU:\{subkey}";

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegSetValueExW")]
    private static extern int RegSetValueEx(SafeRegistryHandle key, string? valueName, int reserved, uint type, byte[]? data, int dataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string? valueName, IntPtr reserved, out uint type, byte[]? data, ref int dataSize);

    private void WriteRaw(string name, uint type, byte[] data)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subkey, writable: true);
        var code = RegSetValueEx(key.Handle, name, 0, type, data.Length == 0 ? null : data, data.Length);
        Assert.Equal(0, code);
    }

    private (uint Type, byte[] Data) ReadRaw(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subkey, writable: false)!;
        var size = 0;
        var first = RegQueryValueEx(key.Handle, name, IntPtr.Zero, out var type, null, ref size);
        Assert.Equal(0, first);
        if (size == 0)
            return (type, []);
        var buffer = new byte[size];
        var second = RegQueryValueEx(key.Handle, name, IntPtr.Zero, out type, buffer, ref size);
        Assert.Equal(0, second);
        return (type, buffer[..size]);
    }

    [Theory]
    [InlineData("NoneBytes", 0u, new byte[] { 1, 2, 3 })]
    [InlineData("NoneEmpty", 0u, new byte[] { })]
    [InlineData("OddDword5", 4u, new byte[] { 1, 2, 3, 4, 5 })]
    [InlineData("OddDword0", 4u, new byte[] { })]
    [InlineData("OddQword3", 11u, new byte[] { 9, 8, 7 })]
    [InlineData("OddQword10", 11u, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 })]
    public void RestoresNoneAndOddSizedNumbersWithOriginalTypeAndBytes(string name, uint type, byte[] expected)
    {
        WriteRaw(name, type, expected);
        var saved = StepRunner.RegistryValueState(KeyPath, name);

        using (var key = Registry.CurrentUser.OpenSubKey(subkey, writable: true)!)
            key.DeleteValue(name);

        RegistryWriter.Restore(new JsonObject { ["path"] = KeyPath, ["name"] = name }, saved);

        var (actualType, actualData) = ReadRaw(name);
        Assert.Equal(type, actualType);
        Assert.Equal(expected, actualData);
    }

    [Theory]
    [InlineData(8u, new byte[] { 1, 2, 3, 4, 5 })] // REG_RESOURCE_LIST: .NET reads no data
    [InlineData(8u, new byte[0])]
    [InlineData(5u, new byte[] { 0, 0, 0, 1 })] // REG_DWORD_BIG_ENDIAN: .NET reads the bytes
    [InlineData(5u, new byte[0])]
    [InlineData(3u, new byte[0])] // ordinary types with no data
    [InlineData(4u, new byte[0])]
    [InlineData(11u, new byte[0])]
    public void RestoresAnExoticOrEmptyValueWithItsOwnTypeAndBytes(uint savedType, byte[] savedData)
    {
        WriteRaw("Resources", savedType, savedData);
        var saved = JsonNode.Parse(StepRunner.RegistryValueState(KeyPath, "Resources").ToJsonString())!; // as the journal keeps it

        using (var key = Registry.CurrentUser.OpenSubKey(subkey, writable: true)!)
            key.SetValue("Resources", "changed", RegistryValueKind.String);

        RegistryWriter.Restore(new JsonObject { ["path"] = KeyPath, ["name"] = "Resources" }, saved);

        using var restored = Registry.CurrentUser.OpenSubKey(subkey)!;
        var (type, data) = RegistryWriter.QueryRaw(restored, "Resources")!.Value;
        Assert.Equal(savedType, type);
        Assert.Equal(savedData, data);
    }

    [Fact]
    public void AValueOfAnExoticTypeSavedWithoutItsTypeIsNotPutBack()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(subkey, writable: true))
            key.SetValue("Resources", "current", RegistryValueKind.String);
        var saved = JsonNode.Parse("""{ "keyExists": true, "valueExists": true, "kind": "Unknown", "value": [1, 2, 3] }""")!;

        Assert.Throws<EngineException>(() => RegistryWriter.Restore(new JsonObject { ["path"] = KeyPath, ["name"] = "Resources" }, saved));

        using var left = Registry.CurrentUser.OpenSubKey(subkey)!;
        Assert.Equal(RegistryValueKind.String, left.GetValueKind("Resources"));
        Assert.Equal("current", left.GetValue("Resources"));
    }

    [Fact]
    public void RestoresDefaultValueWithRegNone()
    {
        WriteRaw("", 0u, [4, 5, 6]);
        var saved = StepRunner.RegistryValueState(KeyPath, "(default)");

        using (var key = Registry.CurrentUser.OpenSubKey(subkey, writable: true)!)
            key.DeleteValue("");

        RegistryWriter.Restore(new JsonObject { ["path"] = KeyPath, ["name"] = "(default)" }, saved);

        var (actualType, actualData) = ReadRaw("");
        Assert.Equal(0u, actualType);
        Assert.Equal([4, 5, 6], actualData);
    }
}
