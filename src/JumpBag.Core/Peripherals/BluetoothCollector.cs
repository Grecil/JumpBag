using System.Globalization;
using System.Management;
using System.Text.RegularExpressions;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Peripherals;

public sealed record BluetoothAdapter(string Name, string State, string? Problem);

/// <summary>A paired device, with its Bluetooth address read from its device ID.</summary>
public sealed record BluetoothDevice(string Name, string Kind, bool? Connected, int? BatteryPercent, string? Problem, string? Address = null);

public sealed record BluetoothReport
{
    public List<BluetoothAdapter> Adapters { get; init; } = [];

    /// <summary>"on", "off", "disabled" (as Quick Settings shows it), or null when unknown.</summary>
    public string? Radio { get; init; }

    public bool AirplaneMode { get; init; }

    /// <summary>The Bluetooth Support Service (bthserv): state and start type.</summary>
    public string? SupportService { get; init; }

    public List<BluetoothDevice> Devices { get; init; } = [];

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Bluetooth: the adapter and its driver state, whether the radio is on, airplane mode, the support service,
/// and paired devices with whether they're connected and their battery. Read-only.
/// </summary>
public static partial class BluetoothCollector
{
    private const string ConnectedKey = "{83DA6326-97A6-4088-9453-A1923F573B29} 15";
    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    public static BluetoothReport Collect()
    {
        var notes = new List<string>();
        var entities = Wmi.Query(Wmi.Cimv2, "SELECT Name, PNPDeviceID, ConfigManagerErrorCode, PNPClass FROM Win32_PnPEntity WHERE PNPClass = 'Bluetooth'", notes, "Bluetooth devices");

        var adapters = new List<BluetoothAdapter>();
        var devices = new List<BluetoothDevice>();
        foreach (var e in entities)
        {
            var id = Wmi.Str(e, "PNPDeviceID") ?? "";
            var name = Wmi.Str(e, "Name") ?? "Bluetooth device";
            var code = e["ConfigManagerErrorCode"] is { } c ? Convert.ToInt32(c, CultureInfo.InvariantCulture) : 0;
            var problem = code is 0 or 22 ? null : $"device error {code}";
            if (IsPairedDevice(id))
            {
                var (connected, battery) = Properties(e);
                devices.Add(new BluetoothDevice(name, id.StartsWith("BTHLE", StringComparison.OrdinalIgnoreCase) ? "low energy" : "classic", connected, battery, problem, DeviceAddress(id)));
            }
            else if (IsAdapter(id))
            {
                adapters.Add(new BluetoothAdapter(name, code switch { 0 => "working", 22 => "disabled", _ => "problem" }, problem));
            }
        }

        var report = new BluetoothReport
        {
            Adapters = adapters,
            Radio = adapters.Count > 0 ? RadioState.Bluetooth(notes) : null,
            AirplaneMode = AirplaneModeOn(),
            SupportService = Service(notes),
            Devices = devices.OrderByDescending(d => d.Connected == true).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            Notes = notes,
        };
        return report with { Problems = Problems(report), Findings = Findings(report) };
    }

    /// <summary>A paired device's own node: BTHENUM\DEV_... (classic) or BTHLE\DEV_... (low energy); its service nodes are left out.</summary>
    private static bool IsPairedDevice(string id) =>
        id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase);

    /// <summary>The radio itself sits on USB, PCI or SDIO; the BTH\ nodes are Windows' own enumerators and protocols.</summary>
    private static bool IsAdapter(string id) =>
        !id.StartsWith(@"BTH", StringComparison.OrdinalIgnoreCase) && !id.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase);

    private static (bool? Connected, int? Battery) Properties(ManagementBaseObject entity)
    {
        if (entity is not ManagementObject device)
            return (null, null);
        try
        {
            using var input = device.GetMethodParameters("GetDeviceProperties");
            input["devicePropertyKeys"] = new[] { ConnectedKey, BatteryKey };
            using var output = device.InvokeMethod("GetDeviceProperties", input, null);
            bool? connected = null;
            int? battery = null;
            foreach (var property in output?["deviceProperties"] as ManagementBaseObject[] ?? [])
            {
                var key = Wmi.Str(property, "KeyName");
                var data = property["Data"];
                if (key == ConnectedKey && data is bool on)
                    connected = on;
                else if (key == BatteryKey && data is not null)
                    battery = Convert.ToInt32(data, CultureInfo.InvariantCulture) is var b and >= 0 and <= 100 ? b : null;
            }

            return (connected, battery);
        }
        catch (Exception ex) when (ex is ManagementException or System.Runtime.InteropServices.COMException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// A paired device's address from its device ID (BTHLE\DEV_&lt;address&gt;\..., BTHENUM\...&amp;0&amp;&lt;address&gt;_C00000000,
    /// BTHLEDEVICE\..._&lt;address&gt;\...), as AA-BB-CC-DD-EE-FF; null when the ID holds none.
    /// </summary>
    internal static string? DeviceAddress(string deviceId) =>
        DeviceAddressPattern().Match(deviceId) is { Success: true } match ? HardwareAddress.Format(Convert.FromHexString(match.Groups[1].Value)) : null;

    [GeneratedRegex(@"(?:\bDEV_|&0&|_)([0-9A-F]{12})(?=_C|\\|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceAddressPattern();

    /// <summary>Airplane mode: RadioManagement's SystemRadioState is 1 while it's on.</summary>
    private static bool AirplaneModeOn()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\RadioManagement\SystemRadioState");
        return key?.GetValue(null) is int state && state == 1;
    }

    private static string? Service(List<string> notes)
    {
        var service = Wmi.Query(Wmi.Cimv2, "SELECT State, StartMode FROM Win32_Service WHERE Name = 'bthserv'", notes, "Bluetooth service").FirstOrDefault();
        return service is null ? null : $"{Wmi.Str(service, "State")}, start {Wmi.Str(service, "StartMode")}";
    }

    internal static List<string> Problems(BluetoothReport r)
    {
        var problems = new List<string>();
        foreach (var a in r.Adapters.Where(a => a.State == "disabled"))
            problems.Add($"{a.Name} is disabled in Device Manager, so Bluetooth is gone from Settings. Enable it there (right-click, Enable device).");
        foreach (var a in r.Adapters.Where(a => a.State == "problem"))
            problems.Add($"{a.Name} has a driver problem ({a.Problem}). get_devices explains the code and the drivers available; a restart, then the PC maker's Bluetooth driver, are the usual fixes.");

        if (r.Adapters.Count > 0 && r.SupportService is { } service && service.Contains("Disabled", StringComparison.OrdinalIgnoreCase))
            problems.Add("The Bluetooth Support Service is disabled, so devices can't pair or reconnect. \"Debloat\" tools often do this; set it back to Manual (services.start-type.set).");
        return problems;
    }

    internal static List<string> Findings(BluetoothReport r)
    {
        var findings = new List<string>();
        if (r.Adapters.Count == 0)
        {
            findings.Add("Windows sees no Bluetooth adapter. It may be turned off in the BIOS or by a laptop key, its driver may be missing (get_devices shows unknown devices), or the PC has none: a USB Bluetooth adapter adds it.");
            return findings;
        }

        if (r.SupportService is { } service && service.StartsWith("Stopped", StringComparison.OrdinalIgnoreCase) && !service.Contains("Disabled", StringComparison.OrdinalIgnoreCase) && r.Devices.Any(d => d.Connected == true) is false && r.Devices.Count > 0)
            findings.Add("The Bluetooth Support Service isn't running, so paired devices can't reconnect. It normally starts on demand; a restart usually brings it back.");

        if (r.AirplaneMode)
            findings.Add("Airplane mode is on, which turns Bluetooth off. Turn it off in Quick Settings (Windows+A), or turn Bluetooth back on alone there.");
        else if (r.Radio is "off")
            findings.Add("Bluetooth is turned off. Turn it on in Quick Settings (Windows+A) or Settings, Bluetooth & devices.");
        else if (r.Radio is "disabled")
            findings.Add("The Bluetooth radio is disabled at the hardware or driver level (a laptop key or switch, or the BIOS); the toggle in Settings can't turn it on.");

        foreach (var d in r.Devices.Where(d => d.Problem is not null))
            findings.Add($"{d.Name} has a problem ({d.Problem}). Removing it in Settings, Bluetooth & devices and pairing it again usually fixes it.");
        foreach (var d in r.Devices.Where(d => d.BatteryPercent is < 20 && d.Connected != false))
            findings.Add($"{d.Name}'s battery is at {d.BatteryPercent}%. Low battery makes Bluetooth devices drop out and lag.");

        return findings;
    }
}
