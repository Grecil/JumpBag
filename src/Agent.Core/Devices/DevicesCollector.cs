using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Agent.Core.Insight;

namespace Agent.Core.Devices;

/// <summary>A driver package that matches a device. Inf is the published name (oem12.inf) or an inbox name.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(DriverPackageText))]
public sealed record DriverPackage(string Inf, string Provider, string Version, DateOnly? Date, [property: System.Text.Json.Serialization.JsonIgnore] string Rank, [property: System.Text.Json.Serialization.JsonIgnore] string Status)
{
    public bool Inbox => !Inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Writes a package as one readable line, which is all the model needs: "22.80.0.9 from Intel, 2021-08-19".</summary>
public sealed class DriverPackageText : System.Text.Json.Serialization.JsonConverter<DriverPackage>
{
    public override DriverPackage Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
        throw new NotSupportedException("Driver packages are only written.");

    public override void Write(System.Text.Json.Utf8JsonWriter writer, DriverPackage value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(Describe(value));

    internal static string Describe(DriverPackage p) =>
        p.Inbox
            ? $"Windows' generic driver ({p.Inf})"
            : $"{p.Version} from {p.Provider}{(p.Date is { } d ? $", {d:yyyy-MM-dd}" : "")} ({p.Inf})";
}

/// <summary>
/// A device and its drivers. Instance IDs aren't included: they can contain hardware serial numbers.
/// Older lists previous versions from a maker still in the driver store; FallbackIfRemoved is the one
/// it would pick if the installed package were removed (what rolling back does).
/// </summary>
public sealed record DeviceDrivers(
    string Name,
    string Class,
    string Status,
    int? ProblemCode,
    string? Problem,
    DriverPackage? Installed,
    int? AgeYears,
    List<DriverPackage> Older,
    DriverPackage? FallbackIfRemoved,
    DriverPackage? NewerInStore);

public sealed record DriverUpdateOffer(string Title, string? Provider, DateOnly? Date, string? Model);

public sealed record DevicesReport
{
    public int DevicesChecked { get; init; }
    public List<DeviceDrivers> ProblemDevices { get; init; } = [];

    /// <summary>Graphics, network, audio, Bluetooth, storage and camera devices, and anything with a non-Microsoft driver.</summary>
    public List<DeviceDrivers> Devices { get; init; } = [];

    /// <summary>Driver updates Windows Update offers (only when asked for; it searches online).</summary>
    public List<DriverUpdateOffer>? WindowsUpdateOffers { get; init; }

    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Reads devices, their drivers and the alternatives in the driver store. Read-only.</summary>
public static class DevicesCollector
{
    /// <summary>Software-only components (audio effects, vendor helper services): never the cause of a device problem.</summary>
    private static readonly HashSet<string> SoftwareOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "SoftwareComponent", "AudioProcessingObject", "SoftwareDevice", "Extension",
    };

    private static readonly HashSet<string> KeyClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Display", "Net", "Media", "Bluetooth", "SCSIAdapter", "HDC", "Camera", "Image", "USB",
    };

    public static DevicesReport Collect(bool checkWindowsUpdate = false)
    {
        var notes = new List<string>();
        var problems = Wmi.Query(Wmi.Cimv2, "SELECT Name, PNPClass, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0", notes, "Device problems")
            .Select(d => (Name: Wmi.Str(d, "Name") ?? "Unknown device", Class: Wmi.Str(d, "PNPClass") ?? "", Code: Wmi.Int(d, "ConfigManagerErrorCode") ?? 0))
            .Where(p => p.Code != 0)
            .ToList();

        var xml = PnpUtil("/enum-devices /drivers /format xml /connected", notes);
        var devices = xml is null ? [] : Parse(xml);
        if (xml is null)
            notes.Add("This Windows version's pnputil can't list drivers as XML (it needs Windows 11 24H2 or later), so alternatives in the driver store aren't shown.");

        var problemDevices = problems
            .Select(p => devices.FirstOrDefault(d => d.Name == p.Name) is { } found
                ? found with { ProblemCode = p.Code, Problem = ProblemMeaning(p.Code) }
                : new DeviceDrivers(p.Name, p.Class, "Problem", p.Code, ProblemMeaning(p.Code), null, null, [], null, null))
            .ToList();

        var key = devices
            .Where(d => d.Status != "Stopped" || d.ProblemCode is not null)
            .Where(d => !SoftwareOnly.Contains(d.Class))
            .Where(d => KeyClasses.Contains(d.Class) && (d.Installed is null || !d.Installed.Inbox || d.Class == "Display")
                || d.Installed is { Inbox: false } && (d.Older.Count > 0 || d.NewerInStore is not null))
            .GroupBy(d => (d.Name, d.Installed?.Inf))
            .Select(g => g.First())
            .OrderBy(d => d.Class, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var offers = checkWindowsUpdate ? WindowsUpdateDrivers(notes) : null;
        return new DevicesReport
        {
            DevicesChecked = devices.Count,
            ProblemDevices = problemDevices,
            Devices = key,
            WindowsUpdateOffers = offers,
            Findings = Findings(problemDevices, key, offers, DateOnly.FromDateTime(DateTime.Today)),
            Notes = notes,
        };
    }

    private static string? PnpUtil(string arguments, List<string> notes)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), arguments)
            {
                RedirectStandardOutput = true,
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

    /// <summary>Parses pnputil's /enum-devices /drivers XML.</summary>
    internal static List<DeviceDrivers> Parse(string xml)
    {
        var result = new List<DeviceDrivers>();
        foreach (var device in XDocument.Parse(xml).Descendants("Device"))
        {
            var packages = device.Element("MatchingDrivers")?.Elements("DriverName")
                .Select(d =>
                {
                    var (date, version) = SplitVersion((string?)d.Element("DriverVersion"));
                    return new DriverPackage((string?)d.Attribute("DriverName") ?? "", (string?)d.Element("ProviderName") ?? "", version, date,
                        (string?)d.Element("Rank") ?? "", (string?)d.Element("Status") ?? "");
                })
                .Where(p => !p.Status.Contains("Extension", StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => p.Inf, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(p => p.Status.Contains("Installed", StringComparison.Ordinal) ? 0 : 1).First())
                .ToList() ?? [];

            var installedInf = (string?)device.Element("DriverName");
            var installed = packages.FirstOrDefault(p => string.Equals(p.Inf, installedInf, StringComparison.OrdinalIgnoreCase));
            var others = packages.Where(p => p != installed).ToList();
            // Previous versions from a maker. Windows' generic built-in drivers would only repeat on every device;
            // where a removal would land, generic or not, is FallbackIfRemoved.
            var older = installed is null ? [] : others.Where(p => !p.Inbox && Compare(p, installed) < 0).OrderByDescending(p => p.Date).ToList();
            var newer = installed is null ? null : others.Where(p => Compare(p, installed) > 0 && !p.Inbox).OrderByDescending(p => p.Date).FirstOrDefault();

            // Lower rank values win; Windows would pick the best-ranked package that remains.
            var fallback = others.OrderBy(p => RankValue(p.Rank)).ThenByDescending(p => p.Date).FirstOrDefault();

            result.Add(new DeviceDrivers(
                (string?)device.Element("DeviceDescription") ?? "Unknown device",
                (string?)device.Element("ClassName") ?? "",
                (string?)device.Element("Status") ?? "",
                null,
                null,
                installed,
                installed?.Date is { } d ? Age(d, DateOnly.FromDateTime(DateTime.Today)) : null,
                older,
                fallback,
                newer));
        }

        return result;
    }

    /// <summary>pnputil writes "08/14/2022 22.160.0.4": the date (month first, in any language) and the version.</summary>
    internal static (DateOnly? Date, string Version) SplitVersion(string? text)
    {
        var parts = (text ?? "").Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        // Intel's chipset INFs carry 07/18/1968 on purpose, so that any real driver outranks them: no real date.
        if (parts.Length == 2 && DateOnly.TryParseExact(parts[0], "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return (date.Year < 1990 ? null : date, parts[1]);
        return (null, text ?? "");
    }

    private static int Compare(DriverPackage a, DriverPackage b) =>
        Version.TryParse(a.Version, out var va) && Version.TryParse(b.Version, out var vb) && string.Equals(a.Provider, b.Provider, StringComparison.OrdinalIgnoreCase)
            ? va.CompareTo(vb)
            : Nullable.Compare(a.Date, b.Date);

    private static long RankValue(string rank) =>
        long.TryParse(rank, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : long.MaxValue;

    internal static int Age(DateOnly date, DateOnly today) =>
        today.Year - date.Year - (today.DayOfYear < date.DayOfYear ? 1 : 0);

    // ----- Windows Update -----

    private static List<DriverUpdateOffer> WindowsUpdateDrivers(List<string> notes)
    {
        var offers = new List<DriverUpdateOffer>();
        try
        {
            dynamic? session = Com.Create("Microsoft.Update.Session");
            if (session is null)
                return offers;
            dynamic searcher = session.CreateUpdateSearcher();
            dynamic found = searcher.Search("IsInstalled=0 and Type='Driver'");
            dynamic updates = found.Updates;
            int count = updates.Count;
            for (var i = 0; i < count; i++)
            {
                dynamic update = updates.Item(i);
                DateOnly? date = null;
                try
                {
                    DateTime when = update.DriverVerDate;
                    date = DateOnly.FromDateTime(when);
                }
                catch (Exception ex) when (ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException)
                {
                    // no driver date on this update
                }

                offers.Add(new DriverUpdateOffer((string)update.Title, (string?)update.DriverProvider, date, (string?)update.DriverModel));
            }
        }
        catch (COMException ex)
        {
            notes.Add($"Windows Update could not be searched (0x{ex.HResult:X8}); it needs the internet and the Windows Update service.");
        }

        return offers;
    }


    // ----- meanings and findings -----

    /// <summary>Device Manager's problem codes, in plain words.</summary>
    internal static string ProblemMeaning(int code) => code switch
    {
        1 => "not configured correctly (code 1): reinstall the driver",
        3 => "the driver may be corrupted, or Windows is low on memory (code 3)",
        10 => "can't start (code 10): usually a driver problem; update or roll back the driver",
        12 => "can't find enough free resources (code 12): another device conflicts, or a BIOS setting",
        14 => "needs a restart to work (code 14)",
        18 => "drivers need reinstalling (code 18)",
        19 => "its registry configuration is damaged (code 19): uninstall the device and scan for hardware changes",
        21 => "Windows is removing this device (code 21): restart",
        22 => "disabled in Device Manager (code 22): enable it if it should work",
        24 => "not present or not working, or not all drivers are installed (code 24)",
        28 => "no driver installed (code 28): install one from Windows Update or the device maker",
        29 => "disabled in the BIOS/UEFI firmware (code 29)",
        31 => "Windows can't load its driver (code 31)",
        32 => "its driver's service is disabled (code 32)",
        37 => "the driver failed to initialize (code 37)",
        38 => "an older copy of the driver is still in memory (code 38): restart",
        39 => "the driver is corrupted or missing (code 39): reinstall it",
        40 => "the driver's registry entry is damaged (code 40)",
        41 => "the driver loaded but the device wasn't found (code 41)",
        43 => "Windows stopped it because it reported problems (code 43): often a failing device or a bad driver",
        45 => "not connected (code 45)",
        47 => "prepared for safe removal (code 47): unplug and plug it back in",
        48 => "its driver is blocked as known to cause problems (code 48): get an updated driver",
        49 => "the system registry is too large (code 49)",
        52 => "the driver's signature can't be verified (code 52)",
        _ => $"a problem (code {code})",
    };

    internal static List<string> Findings(List<DeviceDrivers> problems, List<DeviceDrivers> devices, List<DriverUpdateOffer>? offers, DateOnly today)
    {
        var findings = new List<string>();
        foreach (var p in problems.Where(p => p.ProblemCode is not (22 or 45 or 24)))
            findings.Add($"{p.Name}: {p.Problem}.");
        var disabled = problems.Where(p => p.ProblemCode == 22).Select(p => p.Name).ToList();
        if (disabled.Count > 0)
            findings.Add($"Disabled on purpose or by mistake: {string.Join(", ", disabled)}.");

        foreach (var d in devices.Where(d => d.Class.ToUpperInvariant() is "DISPLAY" or "NET" or "MEDIA" or "BLUETOOTH" && d.Installed is { Inbox: false } && d.AgeYears >= 3))
            findings.Add($"{d.Name} uses a driver from {d.Installed!.Date:yyyy} ({d.Installed.Version}). Newer ones from Windows Update or {d.Installed.Provider} often fix crashes, drops and sleep problems.");

        foreach (var d in devices.Where(d => d.NewerInStore is not null))
            findings.Add($"{d.Name}: a newer driver ({d.NewerInStore!.Version}, {d.NewerInStore.Inf}) is already on this PC but {d.Installed?.Version} is still in use. A restart usually switches to it.");

        if (offers is { Count: > 0 })
            findings.Add($"Windows Update offers {offers.Count} driver update(s): {string.Join("; ", offers.Take(5).Select(o => o.Title))}. Install them from Settings, Windows Update, Advanced options, Optional updates.");

        return findings;
    }
}
