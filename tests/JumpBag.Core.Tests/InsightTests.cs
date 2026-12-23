using System.Text.Json;
using System.Text.Json.Nodes;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

public class RedactorTests
{
    private readonly Redactor Redactor = new("Lenovo", @"C:\Users\Lenovo", "LAPTOP-7Q2X", "LAPTOP-7Q2X", maker: "LENOVO");

    [Fact]
    public void MasksTheProfilePath()
    {
        Assert.Equal(@"C:\Users\<user>\AppData\Local\Temp", Redactor.Apply(@"C:\Users\Lenovo\AppData\Local\Temp"));
        Assert.Equal("C:/Users/<user>/code", Redactor.Apply("C:/Users/Lenovo/code"));
    }

    [Fact]
    public void KeepsWordsThatOnlyMatchTheUserName()
    {
        // The user name "Lenovo" must not hide the laptop's manufacturer.
        Assert.Equal("LENOVO", Redactor.Apply("LENOVO"));
        Assert.Equal("Lenovo Vantage", Redactor.Apply("Lenovo Vantage"));
    }

    [Fact]
    public void MasksDomainQualifiedUserAndComputerName()
    {
        Assert.Equal(@"<computer>\<user>", Redactor.Apply(@"LAPTOP-7Q2X\Lenovo"));
        Assert.Equal("Connected to <computer>", Redactor.Apply("Connected to LAPTOP-7Q2X"));
    }

    [Fact]
    public void MasksEmailAddresses()
    {
        Assert.Equal(@"C:\Users\<user>\OneDrive - <email>", Redactor.Apply(@"C:\Users\Lenovo\OneDrive - someone@example.com"));
    }

    [Fact]
    public void WalksNestedJson()
    {
        var node = JsonNode.Parse("""{"a":{"path":"C:\\Users\\Lenovo\\x"},"list":["C:\\Users\\Lenovo\\y", 3]}""");

        Redactor.Apply(node);

        Assert.Equal(@"C:\Users\<user>\x", node!["a"]!["path"]!.GetValue<string>());
        Assert.Equal(@"C:\Users\<user>\y", node["list"]![0]!.GetValue<string>());
        Assert.Equal(3, node["list"]![1]!.GetValue<int>());
    }

    // For posting in public: identifiers are masked by what the property is, whatever the value looks like.
    [Fact]
    public void MasksSerialsNetworkNamesAndAddressesByProperty()
    {
        var node = JsonNode.Parse("""{"computer":{"serialNumber":"PF3ABCDE"},"connection":{"ssid":"Home 5G","bssid":"AA-BB-CC-DD-EE-FF"},"adapters":[{"macAddress":"11-22-33-44-55-66","name":"Wi-Fi"}],"networks":[{"networkName":"Home 5G"}]}""");

        Redactor.Apply(node);

        Assert.Equal("<serial>", node!["computer"]!["serialNumber"]!.GetValue<string>());
        Assert.Equal("<network>", node["connection"]!["ssid"]!.GetValue<string>());
        Assert.Equal("<address>", node["connection"]!["bssid"]!.GetValue<string>());
        Assert.Equal("<address 2>", node["adapters"]![0]!["macAddress"]!.GetValue<string>());
        Assert.Equal("Wi-Fi", node["adapters"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("<network>", node["networks"]![0]!["networkName"]!.GetValue<string>());
    }

    // Device IDs carry Bluetooth addresses: the radio's own, and every paired device's.
    [Theory]
    [InlineData(@"SWD\RADIO\BLUETOOTH_0A1B2C3D4E5F", @"SWD\RADIO\BLUETOOTH_<address>")]
    [InlineData(@"BTHLE\DEV_0a1b2c3d4e5f\7&1F1E1D1C&0&BLUETOOTHLEDEVICE", @"BTHLE\DEV_<address>\7&1F1E1D1C&0&BLUETOOTHLEDEVICE")]
    [InlineData(@"BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&200E\7&2BD8FC6&0&0A1B2C3D4E5F_C00000000", @"BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&200E\7&2BD8FC6&0&<address>_C00000000")]
    [InlineData(@"BTHLEDEVICE\{00001800-0000-1000-8000-00805F9B34FB}_DEV_VID&02045E_PID&0B13_REV&0509_0A1B2C3D4E5F\8&3A2B1C0D&0&0001", @"BTHLEDEVICE\{00001800-0000-1000-8000-00805F9B34FB}_DEV_VID&02045E_PID&0B13_REV&0509_<address>\8&3A2B1C0D&0&0001")]
    [InlineData(@"PCI\VEN_8086&DEV_A0F0&SUBSYS_00748086&REV_20\3&11583659&0&A0", @"PCI\VEN_8086&DEV_A0F0&SUBSYS_00748086&REV_20\3&11583659&0&A0")]
    [InlineData(@"USB\VID_046D&PID_C52B\5&2B8C1234&0&3", @"USB\VID_046D&PID_C52B\5&2B8C1234&0&3")]
    public void MasksBluetoothAddressesInDeviceIds(string id, string expected) => Assert.Equal(expected, Redactor.Apply(id));

    [Fact]
    public void MasksThisPcsOwnAdapterAddressesAnywhere()
    {
        var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Select(n => n.GetPhysicalAddress().ToString())
            .FirstOrDefault(a => a.Length == 12 && a.Trim('0').Length > 0 && a != "FFFFFFFFFFFF");
        if (own is null)
            return; // no adapter with an address here

        var masked = Redactor.Apply($"{{1E2F3A4B-B422-11F1-9F00-{own}}} and 0x{own.ToLowerInvariant()}");

        Assert.DoesNotContain(own, masked, StringComparison.OrdinalIgnoreCase);
    }
}

public class InsightParsingTests
{
    [Theory]
    [InlineData("\"C:\\Program Files\\App\\svc.exe\" -k run", @"C:\Program Files\App\svc.exe")]
    [InlineData(@"C:\Tools\svc.exe /service", @"C:\Tools\svc.exe")]
    [InlineData(@"\??\C:\Drivers\thing.exe", @"C:\Drivers\thing.exe")]
    [InlineData("", null)]
    public void ExtractsServiceExecutable(string commandLine, string? expected)
    {
        Assert.Equal(expected, ServicesCollector.ExecutablePath(commandLine));
    }

    [Fact]
    public void AServiceThatIsntInstalledHasNoStatus()
    {
        var notes = new List<string>();

        var status = ServicesCollector.Status(["EventLog", "NoSuchService123"], notes, "Services");

        Assert.True(Assert.Single(status).Value.Running);
        Assert.Null(status.GetValueOrDefault("NoSuchService123"));
        Assert.Empty(notes);
    }

    [Theory]
    [InlineData(new byte[] { 2, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 6, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 3, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 7, 0, 0, 0 }, false)]
    public void ReadsStartupApprovedFlags(byte[] value, bool enabled)
    {
        Assert.Equal(enabled, StartupCollector.IsApprovedValue(value));
    }

    [Fact]
    public void MissingStartupApprovedValueMeansEnabled()
    {
        Assert.True(StartupCollector.IsApprovedValue(null));
    }

    [Theory]
    [InlineData("Application Error", 1000L, "app crash")]
    [InlineData("Microsoft-Windows-WER-SystemErrorReporting", 1001L, null)]
    [InlineData("EventLog", 6008L, null)]
    [InlineData("MsiInstaller", 11707L, null)]
    public void ClassifiesReliabilityRecords(string source, long eventId, string? kind)
    {
        Assert.Equal(kind, HealthCollector.Classify(source, eventId));
    }

    [Theory]
    [InlineData("9NMPJ99VJBWV-Microsoft.YourPhone", "failed app update")]
    [InlineData("2026-11 Cumulative Update for Windows 11 (KB5070000)", "failed update")]
    [InlineData(null, "failed update")]
    public void SeparatesStoreAppUpdatesFromWindowsUpdates(string? product, string kind)
    {
        Assert.Equal(kind, HealthCollector.Classify("Microsoft-Windows-WindowsUpdateClient", 20, product));
    }

    [Theory]
    [InlineData("Security Intelligence Update for Microsoft Defender Antivirus - KB2267602", false)]
    [InlineData("Mise à jour de la veille de sécurité pour Microsoft Defender Antivirus - KB2267602 (version 1.467.8.0)", false)]
    [InlineData("Windows Malicious Software Removal Tool x64 - v5.148 (KB890830)", false)]
    [InlineData("Lenovo System Driver Update (26.10.0.6)", false)]
    [InlineData("2026-12 .NET 10.0.16 Security Update for x64 Client (KB5137383)", false)]
    [InlineData("2026-10 Kumulatives Update für .NET Framework 3.5 und 4.8.1 für Windows 11, version 25H2 für x64 (KB5130000)", false)]
    [InlineData("Security Update for Microsoft Office 2016 (KB5002700) 64-Bit Edition", false)]
    [InlineData("Update for Windows Security platform - KB5007651 (Version 10.0.29700.1004)", false)]
    [InlineData("2026-10 Mise à jour cumulative pour Windows 11, version 25H2 pour les systèmes x64 (KB5130001)", true)]
    [InlineData("9NBLGGH4NNS1-Microsoft.DesktopAppInstaller", false)]
    [InlineData("2026-12 Update (KB5143899) (26300.10253)", true)]
    [InlineData("2026-12 Sicherheitsupdate (KB5143579) (26300.10251)", true)]
    [InlineData("Windows 11, version 26H2", true)]
    public void OnlyAnUpdateOfWindowsItselfSaysThatWindowsIsCurrent(string title, bool windows)
    {
        Assert.Equal(windows, SecurityCollector.UpdatesWindows(title));
    }

    [Theory]
    [InlineData(@"C:\Users\a\Downloads\x.zip", @"C:\Users\a\Downloads", true)]
    [InlineData(@"C:\Users\a\Downloads2\x.zip", @"C:\Users\a\Downloads", false)]
    [InlineData(@"C:\Users\a\Downloads", @"C:\Users\a\Downloads", false)]
    public void ChecksPathContainment(string path, string folder, bool inside)
    {
        Assert.Equal(inside, DiskUsageCollector.IsUnder(path, folder));
    }
}

public class BootTimingTests
{
    [Fact]
    public void SaysWhenTheLastStartWasNotTimed()
    {
        var boot = new DateTime(2026, 12, 20, 9, 0, 0);
        Assert.Contains("2026-11-30", BootCollector.Untimed(boot, new DateTime(2026, 11, 30, 8, 0, 0), boot.AddDays(1)), StringComparison.Ordinal);
        Assert.Contains("yet", BootCollector.Untimed(boot, new DateTime(2026, 11, 30, 8, 0, 0), boot.AddMinutes(1)), StringComparison.Ordinal); // it writes that some minutes later
        Assert.Null(BootCollector.Untimed(boot, boot.AddMinutes(2), boot.AddDays(1)));
        Assert.Contains("no start", BootCollector.Untimed(boot, null, boot.AddDays(1)), StringComparison.Ordinal);
    }
}

public class DiskMeasureTests
{
    [Fact]
    public void MeasuresFilesRecursively()
    {
        var root = Path.Combine(Path.GetTempPath(), "agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllBytes(Path.Combine(root, "a.bin"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(root, "sub", "b.bin"), new byte[234]);
        try
        {
            var seen = 0;
            // A sparse file is as long as it was made, and takes no space until something is written.
            var sparse = Path.Combine(root, "sparse.bin");
            File.WriteAllBytes(sparse, []);
            using (var fsutil = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil", ["sparse", "setflag", sparse]) { CreateNoWindow = true })!)
                fsutil.WaitForExit();
            using (var stream = File.OpenWrite(sparse))
                stream.SetLength(50_000_000);
            Assert.True(File.GetAttributes(sparse).HasFlag(FileAttributes.SparseFile));

            var (bytes, partial) = DiskUsageCollector.Measure(root, DateTime.UtcNow.AddMinutes(1), (_, _) => seen++);

            Assert.Equal(1234, bytes);
            Assert.False(partial);
            Assert.Equal(3, seen);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

/// <summary>Runs the real collectors on the test machine (a fresh Windows VM in CI). They only read.</summary>
public class CollectorSmokeTests
{
    [Fact]
    public void SystemOverviewDescribesWindows()
    {
        var overview = SystemCollector.Collect();

        Assert.NotNull(overview.Os);
        Assert.Contains("Windows", overview.Os!.Name);
        Assert.NotEmpty(overview.Volumes);
        Assert.True(overview.Cpu?.LogicalProcessors > 0);
    }

    [Fact]
    public void MemoryReportListsProcesses()
    {
        var report = MemoryCollector.Collect(top: 5, sampleMilliseconds: 200);

        Assert.True(report.ProcessCount > 0);
        Assert.InRange(report.TopByMemory.Count, 1, 5);
        Assert.True(report.TotalBytes > 0);
    }

    [Fact]
    public void SnapshotSerializesWithRedactionWhenAsked()
    {
        var snapshot = Snapshot.Collect(["system", "security"]);
        var json = InsightJson.Serialize(snapshot, redact: true);

        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.TryGetProperty("system", out _));
        Assert.False(document.RootElement.TryGetProperty("disk", out _));
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownSectionIsRejected()
    {
        Assert.Throws<ArgumentException>(() => Snapshot.Collect(["nope"]));
    }
}
