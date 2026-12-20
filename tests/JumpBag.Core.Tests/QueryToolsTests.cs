using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>query_registry and query_cim: read-only, read everything this process's rights can open, and stay a readable size.</summary>
public sealed class QueryToolsTests : IDisposable
{
    private readonly string keyName = @"Software\JumpBagPlaceholder\QueryTests\" + Guid.NewGuid().ToString("N");

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft", RegistryHive.LocalMachine, @"SOFTWARE\Microsoft")]
    [InlineData(@"HKEY_CURRENT_USER\Software\X\", RegistryHive.CurrentUser, @"Software\X")]
    [InlineData(@"HKLM:\SYSTEM", RegistryHive.LocalMachine, "SYSTEM")]
    [InlineData(@"Registry::HKEY_USERS\.DEFAULT", RegistryHive.Users, ".DEFAULT")]
    [InlineData(@"HKLM\SOFTWARE\\Microsoft\ Windows NT ", RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT")] // as the registry opens it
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

    // Environment variables, network lists and Explorer's history used to be refused; now they're read like any key.
    [Theory]
    [InlineData(@"HKCU\Environment")]
    [InlineData(@"HKCU\Volatile Environment")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer")]
    public void ReadsKeysThatHoldPersonalData(string path)
    {
        var result = RegistryQuery.Read(path);

        Assert.Null(result.Error);
        Assert.NotNull(result.Key);
    }

    // The saved networks' key opens only for administrators: read when elevated, a clear note otherwise.
    [Fact]
    public void ReadsTheNetworkListWhenElevated()
    {
        var result = RegistryQuery.Read(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\NetworkList", depth: 1);

        if (Elevation.IsElevated())
            Assert.Null(result.Error);
        else
            Assert.Contains("Run elevated", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSamHiveSaysItNeedsSystem()
    {
        var result = RegistryQuery.Read(@"HKLM\SAM\SAM\Domains");

        Assert.True(result.Error is null || result.Error.Contains("SYSTEM", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsValuesAsTheyAre()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(keyName))
        {
            key.SetValue("Text", "hello");
            key.SetValue("Number", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
            key.SetValue("Blob", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
            key.SetValue("NetworkAddress", "00155D0A0B0C");
            using var child = key.CreateSubKey(@"A\B");
            child.SetValue("Deep", "x");
        }

        var result = RegistryQuery.Read($@"HKCU\{keyName}");

        Assert.Null(result.Error);
        Assert.Equal("hello", result.Key!.Values["Text"]);
        Assert.Equal(4294967295L, result.Key.Values["Number"]);
        Assert.Equal("hex:010203", result.Key.Values["Blob"]);
        Assert.Equal("00155D0A0B0C", result.Key.Values["NetworkAddress"]);
        Assert.Equal(["A"], result.Key.SubkeyNames);
    }

    // Planted secrets, Wi-Fi names and addresses come back, under any name or path form.
    [Fact]
    public void PlantedSecretsAndWifiNamesComeBack()
    {
        string[] planted = ["FakeWifiName-7c1e", "sk-proj-FAKEfakeFAKEfakeFAKE1234", "hunter2-fake-pw", "ghp_FAKEfakeFAKEfakeFAKEfake1234", "a4c3f0112233"];
        using (var key = Registry.CurrentUser.CreateSubKey(keyName))
        {
            key.SetValue("DhcpNetworkHint", planted[0]);
            key.SetValue("OPENAI_API_KEY", planted[1]);
            key.SetValue("DefaultPassword", planted[2]);
            key.SetValue("Innocent", planted[3]);
            using var device = key.CreateSubKey($@"Devices\{planted[4]}");
            device.SetValue("Name", "x");
        }

        var doubled = @"HKCU\\" + keyName.Replace(@"\", @"\\", StringComparison.Ordinal);
        foreach (var path in new[] { $@"HKCU\{keyName}", doubled })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(RegistryQuery.Read(path, depth: 2));
            foreach (var value in planted)
                Assert.Contains(value, json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ReadsDownToTheDepthAskedAndNoFurther()
    {
        using (var key = Registry.CurrentUser.CreateSubKey($@"{keyName}\A\B\C\D\E\F\G"))
            key.SetValue("Deep", "x");

        var result = RegistryQuery.Read($@"HKCU\{keyName}", depth: 9); // capped at 5
        var level = result.Key!;
        for (var i = 0; i < RegistryQuery.MaxDepth; i++)
            level = Assert.Single(level.Subkeys);

        Assert.Empty(level.Subkeys);
        Assert.Equal(["F"], level.SubkeyNames);
    }

    [Theory]
    [InlineData("DELETE FROM Win32_Service")]
    [InlineData("Win32_Service")]
    [InlineData("SELECT * FROM Win32_Service; SELECT * FROM Win32_Process")]
    [InlineData("SELECT * FROM __InstanceCreationEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_Process'")]
    [InlineData("SELECT * FROM Win32_ProcessStartTrace")]
    [InlineData("SELECT * FROM Win32_VolumeChangeEvent")]
    public void RunsOnlyOneSelectThatReadsWhatIsThere(string wql) => Assert.NotNull(CimQuery.Check(wql));

    [Theory]
    [InlineData("SELECT * FROM Win32_Environment")]
    [InlineData("SELECT Name FROM Win32_NetworkAdapter WHERE MACAddress = 'AA-BB-CC-DD-EE-FF'")]
    [InlineData("SELECT CommandLine FROM Win32_Process")]
    public void AnySelectIsFine(string wql) => Assert.Null(CimQuery.Check(wql));

    [Theory]
    [InlineData("SELECT Name, Version FROM Win32_Product", true)]
    [InlineData("select * from win32_product where Name like 'A%'", true)]
    [InlineData("SELECT * FROM Win32_ProductCheck", false)]
    [InlineData("SELECT * FROM Win32_Process", false)]
    public void SaysWhenAQueryMakesWindowsInstallerCheckEveryProgram(string wql, bool caution)
    {
        Assert.Null(CimQuery.Check(wql)); // a warning, not a refusal
        Assert.Equal(caution, CimQuery.Caution(wql)?.Contains("get_installed_apps", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void ReturnsEveryPropertyAskedFor()
    {
        var result = CimQuery.Run("SELECT Caption, SerialNumber FROM Win32_OperatingSystem");

        Assert.Null(result.Error);
        var row = Assert.Single(result.Rows);
        Assert.True(row.ContainsKey("Caption"));
        Assert.True(row.ContainsKey("SerialNumber"));
    }

    [Fact]
    public void EnvironmentVariablesComeBack()
    {
        var result = CimQuery.Run("SELECT Name, VariableValue FROM Win32_Environment WHERE Name = 'Path'");

        Assert.Null(result.Error);
        Assert.Contains(result.Rows, r => r["VariableValue"] is string value && value.Length > 0);
    }

    [Fact]
    public void ReadsAnyNamespace()
    {
        var result = CimQuery.Run("SELECT TaskName FROM MSFT_ScheduledTask", @"root\Microsoft\Windows\TaskScheduler", max: 3);

        Assert.Null(result.Error);
        Assert.Equal(@"root\Microsoft\Windows\TaskScheduler", result.Namespace);
    }

    [Fact]
    public void CapsRows()
    {
        var result = CimQuery.Run("SELECT Name FROM Win32_Service", max: 3);

        Assert.Equal(3, result.Rows.Count);
        Assert.True(result.Truncated);
    }

    // On this PC: the connected network's name comes back, and a filter on it runs. Names are compared, never printed.
    [Fact]
    public void TheRealNetworkProfileReturnsTheNetworkName()
    {
        const string ns = @"root\StandardCimv2";
        using var searcher = new System.Management.ManagementObjectSearcher(ns, "SELECT Name FROM MSFT_NetConnectionProfile");
        var names = searcher.Get().Cast<System.Management.ManagementBaseObject>().Select(o => o["Name"]?.ToString()).OfType<string>().ToList();

        var json = System.Text.Json.JsonSerializer.Serialize(CimQuery.Run("SELECT * FROM MSFT_NetConnectionProfile", ns));
        Assert.All(names, n => Assert.Contains(n, json, StringComparison.Ordinal));
        Assert.Null(CimQuery.Run("SELECT * FROM MSFT_NetConnectionProfile WHERE Name = 'guess'", ns).Error);
    }

    // On this PC: device IDs come back whole, the Bluetooth radio's address included. Compared, never printed.
    [Fact]
    public void TheRealDeviceIdsComeBackWhole()
    {
        using var searcher = new System.Management.ManagementObjectSearcher(@"SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'SWD\\RADIO\\%'");
        var ids = searcher.Get().Cast<System.Management.ManagementBaseObject>().Select(o => o["DeviceID"] as string).OfType<string>().ToList();
        if (ids.Count == 0)
            return; // no radios here

        var result = CimQuery.Run(@"SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'SWD\\RADIO\\%'", max: 200);
        Assert.Equal(ids.Order(StringComparer.Ordinal), result.Rows.Select(r => (string)r["DeviceID"]!).Order(StringComparer.Ordinal));
    }
}
