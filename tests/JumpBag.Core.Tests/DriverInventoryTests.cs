using JumpBag.Core.Devices;

namespace JumpBag.Core.Tests;

/// <summary>
/// The driver list rebuilt from WMI and DISM (for Windows before 11 24H2) agrees with pnputil's own XML on
/// a PC that has both: same installed driver, same third-party alternatives.
/// </summary>
public sealed class DriverInventoryTests
{
    private static readonly string[] Classes = ["Media", "Net", "Display", "Bluetooth", "Camera", "Image", "USB", "HDC", "SCSIAdapter"];

    [Fact]
    public void RanksHardwareIdMatchesBeforeCompatibleIds()
    {
        string[] hardware = [@"PCI\VEN_8086&DEV_2725&SUBSYS_00248086", @"PCI\VEN_8086&DEV_2725"];
        string[] compatible = [@"PCI\CC_028000"];

        Assert.Equal(0x00FF0001u, DriverInventory.Match([@"PCI\VEN_8086&DEV_2725"], hardware, compatible)!.Value.Rank);
        Assert.Equal(0x00FF2000u, DriverInventory.Match([@"pci\cc_028000"], hardware, compatible)!.Value.Rank);
        Assert.Null(DriverInventory.Match([@"USB\VID_0000"], hardware, compatible));
    }

    [Fact]
    public void ReadsWhatAnInfInstallsOn()
    {
        var folder = Path.Combine(Path.GetTempPath(), "agent-inf-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "oem99.inf");
        File.WriteAllText(path, """
            ; a comment
            [Version]
            Signature = "$WINDOWS NT$"
            Class     = Net
            ClassGuid = {4d36e972-e325-11ce-bfc1-08002be10318}
            Provider  = %Maker%
            DriverVer = 3/7/2024,1.2.3.4

            [Manufacturer]
            %Maker% = Maker, NTamd64.10.0, NTx86, NTarm64.10.0

            [Maker.NTamd64.10.0]
            %Card% = Card.Install, PCI\VEN_1234&DEV_5678&SUBSYS_00011234, PCI\VEN_1234&DEV_5678 ; trailing comment

            [Maker.NTx86]
            %Card% = Card.Install, PCI\VEN_9999&DEV_0000

            [Maker.NTarm64.10.0]
            %Card% = Card.Install, PCI\VEN_1234&DEV_A64A

            [Strings]
            Maker = "Example Networks; Inc"
            Card = "Example card"
            """);
        try
        {
            var inf = InfFile.Read(path, System.Runtime.InteropServices.Architecture.X64)!;

            Assert.Equal("{4d36e972-e325-11ce-bfc1-08002be10318}", inf.ClassGuid);
            Assert.Equal("Example Networks; Inc", inf.Provider);
            Assert.Equal(new DateTime(2024, 3, 7), inf.Date);
            Assert.Equal("1.2.3.4", inf.Version);
            Assert.Equal([@"PCI\VEN_1234&DEV_5678", @"PCI\VEN_1234&DEV_5678&SUBSYS_00011234"], inf.Ids.Order(StringComparer.Ordinal)); // not the x86 or ARM64 one
            Assert.Equal([@"PCI\VEN_1234&DEV_A64A"], InfFile.Read(path, System.Runtime.InteropServices.Architecture.Arm64)!.Ids);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheDriversPackFindsADeviceThroughTheEngine()
    {
        // The pack's own script, reading devices through Get-DriverInventory. A sound device where there is one
        // (a server has none), and one whose name no other device has: the pack finds devices by name.
        var notes = new List<string>();
        var device = DevicesCollector.Parse(DriverInventory.Xml(notes)!).GroupBy(d => d.Name).Where(g => g.Count() == 1).Select(g => g.First())
            .Where(d => d.Installed is not null).OrderBy(d => d.Class.Equals("Media", StringComparison.OrdinalIgnoreCase) ? 0 : 1).First();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        var script = Path.Combine(dir!.FullName, "packs", "drivers", "actions", "drivers.ps1");

        using var session = new JumpBag.Engine.ScriptSession();
        var result = (System.Collections.IDictionary)Assert.Single(session.Invoke(script, "GetDeviceDriver", new Dictionary<string, object?> { ["Device"] = device.Name },
            ["Get-DriverInventory", "Where-Object", "ForEach-Object", "Join-Path"]))!;

        Assert.Equal(true, result["present"]);
        Assert.Equal(device.Installed!.Version, result["version"]);
    }

    [Fact]
    public void TheRebuiltListAgreesWithPnpUtil()
    {
        if (Environment.OSVersion.Version.Build < 26100)
            return; // the comparison needs a pnputil that writes XML

        var notes = new List<string>();
        var real = DevicesCollector.Parse(DriverInventory.Xml(notes)!);
        var rebuilt = DevicesCollector.Parse(DriverInventory.Xml(notes, (cls, _) => Classes.Contains(cls, StringComparer.OrdinalIgnoreCase), rebuild: true)!);

        var compared = 0;
        var problems = new List<string>();
        foreach (var device in real.Where(d => Classes.Contains(d.Class, StringComparer.OrdinalIgnoreCase) && d.Installed is not null))
        {
            var twin = rebuilt.FirstOrDefault(r => r.Name == device.Name && r.Installed?.Inf == device.Installed!.Inf);
            if (twin is null)
            {
                problems.Add($"{device.Name}: installed {device.Installed!.Inf} not found in the rebuild");
                continue;
            }

            compared++;
            var realThirdParty = device.Older.Select(p => p.Inf).Append(device.NewerInStore?.Inf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rebuiltThirdParty = twin.Older.Select(p => p.Inf).Append(twin.NewerInStore?.Inf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!realThirdParty.SetEquals(rebuiltThirdParty))
                problems.Add($"{device.Name}: older/newer {string.Join(",", realThirdParty)} vs rebuilt {string.Join(",", rebuiltThirdParty)}");
        }

        Assert.True(compared > 5, $"Only {compared} devices compared. {string.Join("; ", notes)}");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
