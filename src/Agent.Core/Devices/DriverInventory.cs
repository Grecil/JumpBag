using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Agent.Core.Insight;

namespace Agent.Core.Devices;

/// <summary>
/// Connected devices, their installed driver and the driver store packages that match them, as the XML
/// of "pnputil /enum-devices /drivers /format xml". Windows 11 24H2 and later write that XML themselves.
/// Older versions (Windows 10, Windows 11 before 24H2) can't, so the same XML is built from WMI (devices,
/// installed drivers, hardware IDs), the INF files every driver package keeps in %SystemRoot%\INF (the
/// device IDs each installs on, its version, date and provider), and Windows' index of which of its own
/// INFs name each device ID. Everything that reads it, the device report and the drivers pack, works on
/// either. (The DISM API can list the store too, but takes about a minute.)
/// </summary>
public static class DriverInventory
{
    /// <summary>
    /// The XML, from pnputil when it can write it, otherwise rebuilt. <paramref name="include"/> limits
    /// the rebuild to the devices that matter, by class and name.
    /// </summary>
    public static string? Xml(List<string> notes, Func<string, string, bool>? include = null, bool rebuild = false)
    {
        if (!rebuild && PnpUtilXml(notes) is { } xml)
            return xml;

        try
        {
            return Rebuild(include ?? ((_, _) => true), notes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Management.ManagementException)
        {
            notes.Add($"Drivers in the driver store couldn't be listed ({ex.Message}).");
            return null;
        }
    }

    private static string? PnpUtilXml(List<string> notes)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), "/enum-devices /drivers /format xml /connected")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 && output.TrimStart().StartsWith("<?xml", StringComparison.Ordinal) ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            notes.Add("pnputil could not be run.");
            return null;
        }
    }

    private static string InfFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");

    private static string Rebuild(Func<string, string, bool> include, List<string> notes)
    {
        var devices = Wmi.Query(Wmi.Cimv2,
            "SELECT Name, PNPClass, ClassGuid, DeviceID, ConfigManagerErrorCode, HardwareID, CompatibleID FROM Win32_PnPEntity WHERE Present = TRUE", notes, "Devices");
        var installed = Wmi.Query(Wmi.Cimv2, "SELECT DeviceID, InfName FROM Win32_PnPSignedDriver", notes, "Installed drivers")
            .Where(d => Wmi.Str(d, "DeviceID") is not null && Wmi.Str(d, "InfName") is not null)
            .GroupBy(d => Wmi.Str(d, "DeviceID")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Wmi.Str(g.First(), "InfName")!, StringComparer.OrdinalIgnoreCase);

        // Third-party packages: every oemNN.inf, a few hundred small files.
        var thirdParty = Directory.EnumerateFiles(InfFolder, "oem*.inf").Select(InfFile.Read).OfType<InfFile>().ToList();
        var cache = thirdParty.ToDictionary(i => i.Name, i => (InfFile?)i, StringComparer.OrdinalIgnoreCase);
        InfFile? Inf(string name)
        {
            if (!cache.TryGetValue(name, out var inf))
                cache[name] = inf = InfFile.Read(Path.Combine(InfFolder, name));
            return inf;
        }

        var root = new XElement("PnpUtil", new XAttribute("Version", Environment.OSVersion.Version.ToString()), new XAttribute("Source", "rebuilt from WMI and the INF files"));
        foreach (var device in devices)
        {
            var name = Wmi.Str(device, "Name") ?? "Unknown device";
            var className = Wmi.Str(device, "PNPClass") ?? "";
            if (!include(className, name))
                continue;

            var id = Wmi.Str(device, "DeviceID") ?? "";
            var classGuid = Wmi.Str(device, "ClassGuid") ?? "";
            var hardwareIds = Strings(device["HardwareID"]);
            var compatibleIds = Strings(device["CompatibleID"]);
            var inf = installed.GetValueOrDefault(id);

            var matching = new List<(InfFile Inf, uint Rank, string Id)>();
            foreach (var package in thirdParty.Where(p => p.ClassGuid is null || p.ClassGuid.Equals(classGuid, StringComparison.OrdinalIgnoreCase)))
            {
                if (Match(package.Ids, hardwareIds, compatibleIds) is { } match)
                    matching.Add((package, match.Rank, match.Id));
            }

            // Windows' own packages (hundreds): Windows' index of which of its INFs name each device ID.
            foreach (var (deviceId, rank) in hardwareIds.Select((h, i) => (h, (uint)(0x00FF0000 + i))).Concat(compatibleIds.Select((c, i) => (c, (uint)(0x00FF2000 + i)))))
            {
                foreach (var indexed in IndexedInfs(deviceId).Where(n => !n.StartsWith("oem", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!matching.Any(m => m.Inf.Name.Equals(indexed, StringComparison.OrdinalIgnoreCase)) && Inf(indexed) is { } package)
                        matching.Add((package, rank, deviceId));
                }
            }

            if (inf is not null && !matching.Any(m => m.Inf.Name.Equals(inf, StringComparison.OrdinalIgnoreCase)) && Inf(inf) is { } current)
                matching.Add((current, 0x00FF0000, hardwareIds.FirstOrDefault() ?? ""));

            var best = matching.OrderBy(m => m.Rank).ThenByDescending(m => m.Inf.Date).FirstOrDefault();
            var code = Convert.ToInt32(device["ConfigManagerErrorCode"] ?? 0, CultureInfo.InvariantCulture);
            root.Add(new XElement("Device",
                new XAttribute("InstanceId", id),
                new XElement("DeviceDescription", name),
                new XElement("ClassName", className),
                new XElement("ClassGuid", classGuid),
                new XElement("Status", code switch { 0 => "Started", 22 => "Disabled", _ => "Problem" }),
                inf is null ? null : new XElement("DriverName", inf),
                new XElement("MatchingDrivers", matching.OrderBy(m => m.Rank).Select(m => new XElement("DriverName",
                    new XAttribute("DriverName", m.Inf.Name),
                    new XElement("ProviderName", m.Inf.Provider),
                    new XElement("ClassGuid", m.Inf.ClassGuid),
                    new XElement("DriverVersion", $"{m.Inf.Date?.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)} {m.Inf.Version}".Trim()),
                    new XElement("MatchingDeviceId", m.Id),
                    new XElement("Rank", m.Rank.ToString("X8", CultureInfo.InvariantCulture)),
                    new XElement("Status", Status(m.Inf.Name.Equals(inf, StringComparison.OrdinalIgnoreCase), ReferenceEquals(m.Inf, best.Inf))))))));
        }

        notes.Add("This Windows version's pnputil can't list drivers as XML (it needs Windows 11 24H2 or later), so the list was rebuilt from WMI and the driver INF files; driver ranks are approximate (hardware ID matches before compatible ID matches).");
        return new XDocument(new XDeclaration("1.0", "utf-8", null), root).ToString();
    }

    private static string Status(bool installed, bool best) => (installed, best) switch
    {
        (true, true) => "BestRanked/Installed",
        (true, false) => "Installed",
        (false, true) => "BestRanked",
        _ => "Outranked",
    };

    /// <summary>
    /// How well a package matches a device: a device hardware ID (most specific first) beats a device
    /// compatible ID. Lower is better, as in pnputil's ranks.
    /// </summary>
    internal static (uint Rank, string Id)? Match(IReadOnlyCollection<string> packageIds, IReadOnlyList<string> hardwareIds, IReadOnlyList<string> compatibleIds)
    {
        for (var i = 0; i < hardwareIds.Count; i++)
        {
            if (packageIds.Contains(hardwareIds[i], StringComparer.OrdinalIgnoreCase))
                return ((uint)(0x00FF0000 + i), hardwareIds[i]);
        }

        for (var i = 0; i < compatibleIds.Count; i++)
        {
            if (packageIds.Contains(compatibleIds[i], StringComparer.OrdinalIgnoreCase))
                return ((uint)(0x00FF2000 + i), compatibleIds[i]);
        }

        return null;
    }

    private static IEnumerable<string> IndexedInfs(string deviceId)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\DriverDatabase\DeviceIds\{deviceId}");
        return key?.GetValueNames().Where(n => n.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
    }

    private static List<string> Strings(object? value) => value is string[] items ? items.Where(i => i.Length > 0).ToList() : [];
}
