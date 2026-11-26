using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>query_registry and query_cim: read-only, refuse what holds secrets, hide what identifies, stay small.</summary>
public sealed class QueryToolsTests : IDisposable
{
    private readonly string keyName = @"Software\JumpBagPlaceholder\QueryTests\" + Guid.NewGuid().ToString("N");

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft", RegistryHive.LocalMachine, @"SOFTWARE\Microsoft")]
    [InlineData(@"HKEY_CURRENT_USER\Software\X\", RegistryHive.CurrentUser, @"Software\X")]
    [InlineData(@"HKLM:\SYSTEM", RegistryHive.LocalMachine, "SYSTEM")]
    [InlineData(@"Registry::HKEY_USERS\.DEFAULT", RegistryHive.Users, ".DEFAULT")]
    [InlineData("HKCU", RegistryHive.CurrentUser, "")]
    public void ParsesTheUsualPathForms(string path, RegistryHive hive, string subPath) =>
        Assert.Equal((hive, subPath), RegistryQuery.Parse(path, out _));

    [Theory]
    [InlineData("SOFTWARE")]
    [InlineData(@"HKLMX\SOFTWARE")]
    public void RefusesAPathWithoutAHive(string path)
    {
        Assert.Null(RegistryQuery.Parse(path, out var error));
        Assert.Contains("hive", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"HKLM\SAM")]
    [InlineData(@"hklm\sam\SAM\Domains")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SECURITY\Policy\Secrets")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList\Profiles")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\NetworkList")]
    [InlineData(@"\HKLM\SOFTWARE\Microsoft\WlanSvc")]
    public void RefusesSecretsAndWifiNames(string path)
    {
        var result = RegistryQuery.Read(path.TrimStart('\\'));

        Assert.StartsWith("Not read", result.Error, StringComparison.Ordinal);
        Assert.Null(result.Key);
    }

    [Fact]
    public void ReadsValuesHidingBinaryDataAndHardwareAddresses()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(keyName))
        {
            key.SetValue("Text", "hello");
            key.SetValue("Number", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            key.SetValue("Blob", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
            key.SetValue("NetworkAddress", "00155D0A0B0C");
            using var child = key.CreateSubKey(@"A\B\C\D");
            child.SetValue("Deep", "x");
        }

        var result = RegistryQuery.Read($@"HKCU\{keyName}");

        Assert.Null(result.Error);
        Assert.Equal("hello", result.Key!.Values["Text"]);
        Assert.Equal(4294967295L, result.Key.Values["Number"]);
        Assert.Equal("(binary, 3 bytes)", result.Key.Values["Blob"]);
        Assert.Equal("(hardware address, not shown)", result.Key.Values["NetworkAddress"]);
        Assert.Equal(["A"], result.Key.SubkeyNames);
    }

    [Fact]
    public void ReadsDownToTheDepthAskedAndNoFurther()
    {
        using (var key = Registry.CurrentUser.CreateSubKey($@"{keyName}\A\B\C\D\E"))
            key.SetValue("Deep", "x");

        var result = RegistryQuery.Read($@"HKCU\{keyName}", depth: 9); // capped at 3
        var level = result.Key!;
        for (var i = 0; i < 3; i++)
            level = Assert.Single(level.Subkeys);

        Assert.Empty(level.Subkeys);
        Assert.Equal(["D"], level.SubkeyNames);
    }

    [Theory]
    [InlineData("DELETE FROM Win32_Service")]
    [InlineData("Win32_Service")]
    [InlineData("SELECT * FROM Win32_Service; SELECT * FROM Win32_Process")]
    [InlineData("SELECT * FROM Win32_Environment")]
    [InlineData("select Name from win32_environment where Name = 'Path'")]
    public void RefusesAnythingButOneSafeSelect(string wql) => Assert.NotNull(CimQuery.Check(wql));

    [Theory]
    [InlineData("MACAddress", true)]
    [InlineData("PermanentAddress", true)]
    [InlineData("SerialNumber", true)]
    [InlineData("CommandLine", true)]
    [InlineData("SID", true)]
    [InlineData("VariableValue", true)]
    [InlineData("MachineName", false)]
    [InlineData("Caption", false)]
    public void HidesWhatIdentifiesHardwareOrPeople(string property, bool hidden) =>
        Assert.Equal(hidden, CimQuery.Hidden(property));

    [Fact]
    public void RunsASelectAndLeavesOutHiddenProperties()
    {
        var result = CimQuery.Run("SELECT Caption, SerialNumber FROM Win32_OperatingSystem");

        Assert.Null(result.Error);
        var row = Assert.Single(result.Rows);
        Assert.True(row.ContainsKey("Caption"));
        Assert.False(row.ContainsKey("SerialNumber"));
        Assert.Contains("SerialNumber", result.HiddenProperties);
    }

    [Fact]
    public void RefusesNamespacesOutsideTheList()
    {
        var result = CimQuery.Run("SELECT * FROM __EventConsumer", @"root\subscription");

        Assert.Contains("isn't allowed", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void CapsRows()
    {
        var result = CimQuery.Run("SELECT Name FROM Win32_Service", max: 3);

        Assert.Equal(3, result.Rows.Count);
        Assert.True(result.Truncated);
    }
}
