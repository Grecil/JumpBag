using System.Text.Json;
using System.Text.Json.Nodes;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

public class RedactorTests
{
    private static readonly Redactor Redactor = new("Lenovo", @"C:\Users\Lenovo", "LAPTOP-7Q2X", "LAPTOP-7Q2X");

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
    [InlineData("Microsoft-Windows-WER-SystemErrorReporting", 1001L, "blue screen")]
    [InlineData("EventLog", 6008L, "unexpected shutdown")]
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
    [InlineData("Security Intelligence Update for Microsoft Defender Antivirus - KB2267602", true)]
    [InlineData("2026-11 Cumulative Update for Windows 11 Version 26H2", false)]
    public void IgnoresDefinitionUpdates(string title, bool isDefinition)
    {
        Assert.Equal(isDefinition, SecurityCollector.IsDefinitionUpdate(title));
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
            var (bytes, partial) = DiskUsageCollector.Measure(root, DateTime.UtcNow.AddMinutes(1), _ => seen++);

            Assert.Equal(1234, bytes);
            Assert.False(partial);
            Assert.Equal(2, seen);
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
    public void SnapshotSerializesWithRedaction()
    {
        var snapshot = Snapshot.Collect(["system", "security"]);
        var json = InsightJson.Serialize(snapshot);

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
