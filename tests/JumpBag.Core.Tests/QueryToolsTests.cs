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
    [InlineData(@"HKLM\SOFTWARE\\Microsoft\Windows NT\CurrentVersion\NetworkList")] // .NET collapses the doubled backslash
    [InlineData(@"HKLM\SOFTWARE\Microsoft\ Windows NT \CurrentVersion\NetworkList")]
    [InlineData(@"HKCU\Environment")]
    [InlineData(@"HKCU\Volatile Environment")]
    [InlineData(@"HKU\S-1-5-21-1-2-3-1001\Environment")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment")]
    [InlineData(@"HKLM\SYSTEM\ControlSet001\Control\Session Manager\Environment")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Keys")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs\.txt")]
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
        Assert.Equal(JumpBag.Core.Safety.NeverCollect.HiddenValue, result.Key.Values["NetworkAddress"]);
        Assert.Equal(["A"], result.Key.SubkeyNames);
    }

    // A planted fake Wi-Fi name, API key, password and token: none may come back, under any name or path form.
    [Fact]
    public void PlantedSecretsAndWifiNamesNeverComeBack()
    {
        string[] planted = ["FakeWifiName-7c1e", "sk-proj-FAKEfakeFAKEfakeFAKE1234", "hunter2-fake-pw", "ghp_FAKEfakeFAKEfakeFAKEfake1234"];
        using (var key = Registry.CurrentUser.CreateSubKey(keyName))
        {
            key.SetValue("DhcpNetworkHint", planted[0]);
            key.SetValue("OPENAI_API_KEY", planted[1]);
            key.SetValue("DefaultPassword", planted[2]);
            key.SetValue("Innocent", planted[3]);
            key.SetValue("Fine", "visible");
            using var device = key.CreateSubKey(@"Devices\a4c3f0112233");
            device.SetValue("Name", "x");
        }

        var doubled = @"HKCU\\" + keyName.Replace(@"\", @"\\", StringComparison.Ordinal);
        foreach (var path in new[] { $@"HKCU\{keyName}", doubled })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(RegistryQuery.Read(path, depth: 2));

            Assert.Contains("visible", json, StringComparison.Ordinal);
            foreach (var secret in planted)
                Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
            Assert.DoesNotContain("a4c3f0112233", json, StringComparison.OrdinalIgnoreCase);
        }

        var one = System.Text.Json.JsonSerializer.Serialize(RegistryQuery.Read($@"HKCU\{keyName}", "OPENAI_API_KEY"));
        Assert.DoesNotContain(planted[1], one, StringComparison.Ordinal);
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
    [InlineData("SELECT * FROM __InstanceCreationEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_Process'")]
    [InlineData("SELECT * FROM Win32_ProcessStartTrace")]
    [InlineData("SELECT * FROM Win32_VolumeChangeEvent")]
    public void RefusesAnythingButOneSafeSelect(string wql) => Assert.NotNull(CimQuery.Check(wql));

    [Theory]
    [InlineData("MACAddress", true)]
    [InlineData("PermanentAddress", true)]
    [InlineData("SerialNumber", true)]
    [InlineData("CommandLine", true)]
    [InlineData("SID", true)]
    [InlineData("VariableValue", true)]
    [InlineData("DefaultPassword", true)]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("OPENAI_API_KEY", true)]
    [InlineData("DhcpNetworkHint", true)]
    [InlineData("LinkLayerAddress", true)]
    [InlineData("LocalMac", true)]
    [InlineData("SwitchMAC", true)]
    [InlineData("MAC", true)]
    [InlineData("LOCALMAC", true)]
    [InlineData("DEST_MAC", true)]
    [InlineData("local_mac", true)]
    [InlineData("Hmac", false)]
    [InlineData("UseHMAC", false)]
    [InlineData("HMAC", false)]
    [InlineData("USEHMAC", false)]
    [InlineData("AES_CMAC", false)]
    [InlineData("taxc.IMac", false)] // an integrity MAC, from a real provider's fields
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

    // ----- query_cim: what a WHERE clause may filter on -----

    [Theory]
    [InlineData("SELECT Name FROM Win32_NetworkAdapter WHERE MACAddress = 'AA-BB-CC-DD-EE-FF'")]
    [InlineData("SELECT Caption FROM Win32_BIOS WHERE SerialNumber LIKE 'ABC%'")]
    public void RefusesAFilterOnAHiddenProperty(string wql) => Assert.Contains("never returned", CimQuery.Check(wql), StringComparison.Ordinal);

    [Fact]
    public void QuotedTextIsntAFilteredProperty() =>
        Assert.Null(CimQuery.Check("SELECT Name FROM Win32_Service WHERE Description = 'Uses the MACAddress of the adapter'"));

    private static IReadOnlyList<string>? ProfileAncestry(string space, string cls) =>
        cls == "MSFT_NetConnectionProfile" ? ["MSFT_NetSettingData", "CIM_SettingData", "CIM_ManagedElement"] : [];

    // WHERE Name = 'guess' on the network profile class, or on any class above it, would confirm a guessed network
    // name; it's refused before running, so a right and a wrong guess look the same.
    [Theory]
    [InlineData("SELECT NetworkCategory FROM MSFT_NetConnectionProfile WHERE Name = 'guess'", true)]
    [InlineData("SELECT * FROM CIM_ManagedElement WHERE Name LIKE 'gu%'", true)]
    [InlineData("SELECT * FROM msft_netsettingdata where name='guess'", true)]
    [InlineData("SELECT NetworkCategory FROM MSFT_NetConnectionProfile WHERE InterfaceAlias = 'Wi-Fi'", false)]
    [InlineData("SELECT Name FROM MSFT_NetAdapter WHERE Name = 'Wi-Fi'", false)] // not an ancestor: adapters' names are fine
    public void RefusesFilteringTheNetworkNameThroughAnyAncestor(string wql, bool refused) =>
        Assert.Equal(refused, CimQuery.FiltersOnClassHidden(wql, @"root\StandardCimv2", ProfileAncestry) is not null);

    [Fact]
    public void WithoutTheAncestryAnyNameFilterInThatNamespaceIsRefused() =>
        Assert.NotNull(CimQuery.FiltersOnClassHidden("SELECT Name FROM MSFT_NetAdapter WHERE Name = 'Wi-Fi'", @"root\StandardCimv2", (_, _) => null));

    // On this PC: the connected network's name never comes back, asked directly or through a superclass. Names are
    // compared, never printed.
    [Fact]
    public void TheRealNetworkProfileNeverReturnsTheNetworkName()
    {
        const string ns = @"root\StandardCimv2";
        var direct = CimQuery.Run("SELECT * FROM MSFT_NetConnectionProfile", ns);
        Assert.Null(direct.Error);
        Assert.All(direct.Rows, row => Assert.False(row.ContainsKey("Name")));
        if (direct.Rows.Count > 0)
            Assert.Contains("Name", direct.HiddenProperties);

        using var searcher = new System.Management.ManagementObjectSearcher(ns, "SELECT Name FROM MSFT_NetConnectionProfile");
        var names = searcher.Get().Cast<System.Management.ManagementBaseObject>().Select(o => o["Name"]?.ToString()).OfType<string>().Where(n => n.Length >= 3).ToList();

        foreach (var wql in new[] { "SELECT * FROM MSFT_NetConnectionProfile", "SELECT * FROM MSFT_NetSettingData", "SELECT * FROM CIM_SettingData" })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(CimQuery.Run(wql, ns, max: 200));
            Assert.False(names.Any(n => json.Contains(n, StringComparison.Ordinal)), $"a network name came back from {wql}");
        }

        Assert.NotNull(CimQuery.Run("SELECT * FROM MSFT_NetConnectionProfile WHERE Name = 'guess'", ns).Error);
    }

    // On this PC: the Bluetooth radio's device ID (SWD\RADIO\BLUETOOTH_<address>) and a device container's GUID carry
    // an adapter's address, in device lists and in the registry. Without the JSON layer's masking, the query tools
    // themselves must not return any of this PC's adapter addresses. Compared, never printed.
    [Fact]
    public void TheRealDeviceIdsNeverReturnThisPcsAddresses()
    {
        var addresses = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Select(n => n.GetPhysicalAddress().ToString())
            .Where(a => a.Length == 12 && a.Trim('0').Length > 0 && a != "FFFFFFFFFFFF")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (addresses.Count == 0)
            return;

        var results = new (string What, object Result)[]
        {
            ("Win32_PnPEntity", CimQuery.Run(@"SELECT * FROM Win32_PnPEntity WHERE DeviceID LIKE 'SWD\\%' OR DeviceID LIKE 'BTH%'", max: 200)),
            ("Win32_PnPSignedDriver", CimQuery.Run(@"SELECT DeviceID, DeviceName FROM Win32_PnPSignedDriver WHERE DeviceID LIKE 'SWD\\%' OR DeviceID LIKE 'BTH%'", max: 200)),
            ("Win32_SystemDevices", CimQuery.Run("SELECT * FROM Win32_SystemDevices", max: 200)),
            (@"Enum\SWD", RegistryQuery.Read(@"HKLM\SYSTEM\CurrentControlSet\Enum\SWD", depth: 2)),
            ("DeviceContainers", RegistryQuery.Read(@"HKLM\SYSTEM\CurrentControlSet\Control\DeviceContainers", depth: 1)),
        };

        foreach (var (what, result) in results)
        {
            var flat = System.Text.Json.JsonSerializer.Serialize(result).Replace(":", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
            Assert.False(addresses.Any(a => flat.Contains(a, StringComparison.OrdinalIgnoreCase)), $"an adapter address came back from {what}");
        }
    }

    [Theory]
    [InlineData("BLUETOOTH_0A1B2C3D4E5F", "0A1B2C3D4E5F")]
    [InlineData("Bluetooth_0a1b2c3d4e5f", "0A1B2C3D4E5F")]
    [InlineData("{6E9A5C3B-1D2F-4A8E-9B7C-0D1E2F3A4B5C}", null)]
    [InlineData("BLUETOOTH_0A1B2C3D4E", null)]
    public void ReadsTheRadiosAddressFromItsDeviceId(string name, string? address) =>
        Assert.Equal(address, Safety.NeverCollect.RadioAddress(name) is { } bytes ? Convert.ToHexString(bytes) : null);

    // Device container IDs end in the Bluetooth radio's address. It must count as this PC's own whether or not a
    // Bluetooth network adapter (which also carries it) is installed: the radios read from the registry must be the
    // ones Windows lists as devices, and a GUID ending in one is hidden. Compared, never printed.
    [Fact]
    public void TheRealBluetoothRadioIsOneOfThisPcsOwnAddresses()
    {
        using var searcher = new System.Management.ManagementObjectSearcher(@"SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'SWD\\RADIO\\BLUETOOTH%'");
        var listed = searcher.Get().Cast<System.Management.ManagementBaseObject>()
            .Select(o => (o["DeviceID"] as string ?? "").Split('\\')[^1])
            .Select(Safety.NeverCollect.RadioAddress).OfType<byte[]>().Select(Convert.ToHexString)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (listed.Count == 0)
            return; // no Bluetooth radio here

        var read = Safety.NeverCollect.BluetoothRadioAddresses().Select(Convert.ToHexString).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(listed.IsSubsetOf(read), "a Bluetooth radio's address isn't among this PC's own addresses");
        foreach (var radio in listed)
            Assert.DoesNotContain(radio, Safety.NeverCollect.ScrubAddresses($"{{1E2F3A4B-B422-11F1-9F00-{radio}}}"), StringComparison.OrdinalIgnoreCase);
    }
}
