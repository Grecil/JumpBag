using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Network;

/// <summary>The current Wi-Fi connection.</summary>
public sealed record WifiLink(
    string Adapter,
    int SignalPercent,
    int RssiDbm,
    string? Band,
    int? Channel,
    string Standard,
    double ReceiveMbps,
    double TransmitMbps,
    string Security)
{
    /// <summary>The access point's channel width (20, 40, 80, 160 MHz), read from its beacon.</summary>
    public int? ChannelWidthMhz { get; init; }

    /// <summary>The network's name (SSID).</summary>
    public string? Ssid { get; init; }

    /// <summary>The access point's address (BSSID).</summary>
    public string? Bssid { get; init; }
}

/// <summary>Access points heard on one channel.</summary>
public sealed record ChannelLoad(string Band, int Channel, int AccessPoints, int StrongestRssiDbm, bool Yours);

/// <summary>One access point heard nearby.</summary>
public sealed record NearbyNetwork(string Ssid, string? Bssid, int RssiDbm, string? Band, int? Channel, int? ChannelWidthMhz, bool Yours);

public sealed record ReasonCount(string Reason, int Count);

public sealed record WifiHistory(int Days, int Disconnects, int FailedConnections, List<ReasonCount> DisconnectReasons, List<ReasonCount> FailureReasons);

public sealed record WifiReport
{
    public WifiLink? Connection { get; init; }
    public bool? PowerSavingAllowed { get; init; }
    public int? NearbyAccessPoints { get; init; }
    public List<ChannelLoad> Channels { get; init; } = [];

    /// <summary>Every access point heard, strongest first.</summary>
    public List<NearbyNetwork> Nearby { get; init; } = [];

    /// <summary>Access points on channels that overlap yours (2.4 GHz) or share it (5 and 6 GHz), not counting your own network's.</summary>
    public int? CompetingAccessPoints { get; init; }

    public int? LeastCrowded24GhzChannel { get; init; }

    /// <summary>True when you are on 2.4 GHz and the same network is also heard on 5 or 6 GHz.</summary>
    public bool? FasterBandAvailable { get; init; }

    public WifiHistory? History { get; init; }
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Reads Wi-Fi state through the Native Wifi API and the WLAN event log. Read-only, apart from asking the adapter to scan.</summary>
public static class WifiCollector
{
    private sealed record Bss(string SsidKey, string BssidKey, int RssiDbm, int FrequencyMhz, int? WidthMhz);

    /// <summary>The current connection only: fast, no scan. Null when no Wi-Fi adapter is connected.</summary>
    public static WifiLink? CurrentLink(List<string>? notes = null)
    {
        var report = Collect(scan: false, historyDays: 0, nearby: false);
        notes?.AddRange(report.Notes);
        return report.Connection;
    }

    public static WifiReport Collect(bool scan = true, int historyDays = 7, bool nearby = true)
    {
        var notes = new List<string>();
        WifiLink? link = null;
        string? ownSsid = null;
        string? ownBssid = null;
        var networks = new List<Bss>();
        var scanned = false;

        IntPtr handle = IntPtr.Zero;
        try
        {
            var opened = WlanNative.WlanOpenHandle(2, IntPtr.Zero, out _, out handle);
            if (opened == WlanNative.ErrorServiceNotActive)
                notes.Add("The WLAN AutoConfig service is not running, so there is no Wi-Fi.");
            else if (opened != 0)
                notes.Add($"Wi-Fi could not be read (error {opened}).");
            else
            {
                foreach (var (guid, description, state) in Interfaces(handle))
                {
                    if (link is null && state == 1)
                        (link, ownSsid, ownBssid) = Connection(handle, guid, description);

                    if (nearby)
                    {
                        if (scan && WlanNative.WlanScan(handle, guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0)
                            scanned = true;
                    }
                }

                // Drivers finish a scan within about four seconds.
                if (scanned)
                    Thread.Sleep(TimeSpan.FromSeconds(4));

                // Even without a fresh scan, Windows' cached list gives the connected access point's band.
                if (nearby || link is not null)
                {
                    foreach (var (guid, _, _) in Interfaces(handle))
                        networks.AddRange(BssList(handle, guid, notes));
                }
            }
        }
        catch (DllNotFoundException)
        {
            notes.Add("This Windows has no Wi-Fi support (wlanapi.dll is missing).");
        }
        catch (EntryPointNotFoundException)
        {
            notes.Add("This Windows has no Wi-Fi support.");
        }
        finally
        {
            if (handle != IntPtr.Zero)
                WlanNative.WlanCloseHandle(handle, IntPtr.Zero);
        }

        // The connected access point's frequency gives the band exactly; channel numbers repeat across bands.
        if (link is not null && networks.FirstOrDefault(n => n.BssidKey == ownBssid) is { } own)
            link = link with { Band = Band(own.FrequencyMhz), Channel = Channel(own.FrequencyMhz), ChannelWidthMhz = own.WidthMhz };

        var channels = nearby ? ChannelLoads(networks, ownSsid) : [];
        var competing = link is { Band: { } band, Channel: { } channel } && nearby && networks.Count > 0
            ? Competing(networks.Where(n => n.SsidKey != ownSsid).ToList(), band, channel)
            : (int?)null;
        var fasterBand = link?.Band == "2.4 GHz" && networks.Count > 0
            ? networks.Any(n => n.SsidKey == ownSsid && Band(n.FrequencyMhz) != "2.4 GHz")
            : (bool?)null;
        var history = historyDays > 0 ? History(historyDays, notes) : null;
        var powerSaving = link is null ? null : PowerSaving(link.Adapter);

        return new WifiReport
        {
            Connection = link,
            PowerSavingAllowed = powerSaving,
            NearbyAccessPoints = nearby && networks.Count > 0 ? networks.Select(n => n.BssidKey).Distinct().Count() : null,
            Channels = channels,
            Nearby = nearby
                ? [.. networks.GroupBy(n => n.BssidKey).Select(g => g.MaxBy(n => n.RssiDbm)!).OrderByDescending(n => n.RssiDbm)
                    .Select(n => new NearbyNetwork(SsidText(n.SsidKey), HardwareAddress.Format(Convert.FromHexString(n.BssidKey)), n.RssiDbm, Band(n.FrequencyMhz), Channel(n.FrequencyMhz), n.WidthMhz, n.SsidKey == ownSsid))]
                : [],
            CompetingAccessPoints = competing,
            LeastCrowded24GhzChannel = nearby && networks.Count > 0 ? LeastCrowded24(networks.Where(n => n.SsidKey != ownSsid).ToList()) : null,
            FasterBandAvailable = fasterBand,
            History = history,
            Findings = Findings(link, competing, fasterBand, history, powerSaving),
            Notes = notes.Distinct().ToList(),
        };
    }

    // ----- Native Wifi -----

    private static List<(Guid Guid, string Description, int State)> Interfaces(IntPtr handle)
    {
        var result = new List<(Guid, string, int)>();
        if (WlanNative.WlanEnumInterfaces(handle, IntPtr.Zero, out var list) != 0)
            return result;

        try
        {
            var count = Marshal.ReadInt32(list, 0);
            for (var i = 0; i < count; i++)
            {
                var item = list + 8 + (i * WlanNative.InterfaceInfoSize);
                result.Add((Marshal.PtrToStructure<Guid>(item), Marshal.PtrToStringUni(item + 16) ?? "", Marshal.ReadInt32(item, 16 + 512)));
            }
        }
        finally
        {
            WlanNative.WlanFreeMemory(list);
        }

        return result;
    }

    private static (WifiLink? Link, string? Ssid, string? Bssid) Connection(IntPtr handle, Guid guid, string description)
    {
        if (WlanNative.WlanQueryInterface(handle, guid, WlanNative.OpcodeCurrentConnection, IntPtr.Zero, out var size, out var data, out _) != 0)
            return (null, null, null);

        try
        {
            if (size < WlanNative.ConnectionAttributesSize)
                return (null, null, null);

            var ssidLength = Math.Clamp(Marshal.ReadInt32(data, 520), 0, 32);
            var ssid = Convert.ToHexString(WlanNative.ReadBytes(data, 524, ssidLength));
            var bssid = Convert.ToHexString(WlanNative.ReadBytes(data, 560, 6));
            var phy = Marshal.ReadInt32(data, 568);
            var quality = Math.Clamp(Marshal.ReadInt32(data, 576), 0, 100);
            var receiveKbps = (uint)Marshal.ReadInt32(data, 580);
            var transmitKbps = (uint)Marshal.ReadInt32(data, 584);
            var secured = Marshal.ReadInt32(data, 588) != 0;
            var auth = Marshal.ReadInt32(data, 596);

            var channel = QueryInt(handle, guid, WlanNative.OpcodeChannelNumber);
            var rssi = QueryInt(handle, guid, WlanNative.OpcodeRssi) is { } measured and < 0 ? measured : (quality / 2) - 100;
            var adapter = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(nic => Guid.TryParse(nic.Id, out var id) && id == guid)?.Name ?? description;

            var link = new WifiLink(
                adapter,
                quality,
                rssi,
                channel is > 0 and <= 14 ? "2.4 GHz" : null,
                channel,
                WlanNative.PhyName(phy),
                Math.Round(receiveKbps / 1000d, 1),
                Math.Round(transmitKbps / 1000d, 1),
                secured ? WlanNative.AuthName(auth) : "Open (no password)")
            {
                Ssid = SsidText(ssid),
                Bssid = HardwareAddress.Format(Convert.FromHexString(bssid)),
            };
            return (link, ssid, bssid);
        }
        finally
        {
            WlanNative.WlanFreeMemory(data);
        }
    }

    private static int? QueryInt(IntPtr handle, Guid guid, int opcode)
    {
        if (WlanNative.WlanQueryInterface(handle, guid, opcode, IntPtr.Zero, out var size, out var data, out _) != 0)
            return null;

        try
        {
            return size >= 4 ? Marshal.ReadInt32(data) : null;
        }
        finally
        {
            WlanNative.WlanFreeMemory(data);
        }
    }

    private static List<Bss> BssList(IntPtr handle, Guid guid, List<string> notes)
    {
        var result = new List<Bss>();
        var status = WlanNative.WlanGetNetworkBssList(handle, guid, IntPtr.Zero, 3, 0, IntPtr.Zero, out var list);
        if (status == WlanNative.ErrorAccessDenied)
        {
            notes.Add("Nearby networks are hidden: Windows treats Wi-Fi scans as location data. Turn on Settings, Privacy & security, Location, \"Let desktop apps access your location\" to include them.");
            return result;
        }

        if (status != 0)
            return result;

        try
        {
            var count = Marshal.ReadInt32(list, 4);
            for (var i = 0; i < count; i++)
            {
                var entry = list + 8 + (i * WlanNative.BssEntrySize);
                var ssidLength = Math.Clamp(Marshal.ReadInt32(entry, 0), 0, 32);
                var frequencyKhz = (uint)Marshal.ReadInt32(entry, 92);
                var ieOffset = Marshal.ReadInt32(entry, 352);
                var ieSize = Marshal.ReadInt32(entry, 356);
                var elements = ieOffset > 0 && ieSize is > 0 and < 4096 ? WlanNative.ReadBytes(entry, ieOffset, ieSize) : [];
                result.Add(new Bss(
                    Convert.ToHexString(WlanNative.ReadBytes(entry, 4, ssidLength)),
                    Convert.ToHexString(WlanNative.ReadBytes(entry, 40, 6)),
                    Marshal.ReadInt32(entry, 56),
                    (int)(frequencyKhz / 1000),
                    ChannelWidth(elements)));
            }
        }
        finally
        {
            WlanNative.WlanFreeMemory(list);
        }

        return result;
    }

    /// <summary>An SSID's bytes (as hex) as text; most are UTF-8. Empty is a hidden network.</summary>
    internal static string SsidText(string hex)
    {
        if (hex.Length == 0)
            return "(hidden network)";
        var bytes = Convert.FromHexString(hex);
        var text = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes);
        return text.Contains('�', StringComparison.Ordinal) ? $"hex:{hex}" : text;
    }

    // ----- channels -----

    /// <summary>
    /// The channel width an access point announces in its beacon: HT Operation (2.4 and 5 GHz, 20 or 40 MHz),
    /// VHT Operation (5 GHz, 80 or 160), and HE Operation's 6 GHz information. Null when none is present.
    /// </summary>
    internal static int? ChannelWidth(ReadOnlySpan<byte> elements)
    {
        int? ht = null, vht = null, sixGhz = null;
        for (var i = 0; i + 2 <= elements.Length;)
        {
            int id = elements[i], length = elements[i + 1];
            if (i + 2 + length > elements.Length)
                break;
            var body = elements.Slice(i + 2, length);
            i += 2 + length;

            switch (id)
            {
                case 61 when body.Length >= 2: // HT Operation: secondary channel offset and STA channel width
                    ht = (body[1] & 0x03) != 0 && (body[1] & 0x04) != 0 ? 40 : 20;
                    break;
                case 192 when body.Length >= 3: // VHT Operation: 0 = use HT, 1 = 80 (160 when segment 1 is set), 2 and 3 = 160
                    vht = body[0] switch { 0 => null, 1 => body[2] != 0 ? 160 : 80, _ => 160 };
                    break;
                case 255 when body.Length >= 7 && body[0] == 36: // HE Operation
                    var parameters = body[1] | (body[2] << 8) | (body[3] << 16);
                    var offset = 7 + ((parameters & (1 << 14)) != 0 ? 3 : 0) + ((parameters & (1 << 15)) != 0 ? 1 : 0);
                    if ((parameters & (1 << 17)) != 0 && body.Length >= offset + 2)
                        sixGhz = (body[offset + 1] & 0x03) switch { 0 => 20, 1 => 40, 2 => 80, _ => 160 };
                    break;
            }
        }

        return sixGhz ?? vht ?? ht;
    }

    internal static string? Band(int frequencyMhz) => frequencyMhz switch
    {
        >= 2400 and < 2500 => "2.4 GHz",
        >= 5000 and < 5925 => "5 GHz",
        >= 5925 and < 7200 => "6 GHz",
        _ => null,
    };

    internal static int? Channel(int frequencyMhz) => frequencyMhz switch
    {
        2484 => 14,
        >= 2412 and < 2484 => (frequencyMhz - 2407) / 5,
        >= 5000 and < 5925 => (frequencyMhz - 5000) / 5,
        >= 5925 and < 7200 => (frequencyMhz - 5950) / 5,
        _ => null,
    };

    private static List<ChannelLoad> ChannelLoads(List<Bss> networks, string? ownSsid) =>
        networks
            .Where(n => Band(n.FrequencyMhz) is not null && Channel(n.FrequencyMhz) is not null)
            .GroupBy(n => (Band: Band(n.FrequencyMhz)!, Channel: Channel(n.FrequencyMhz)!.Value))
            .Select(g => new ChannelLoad(g.Key.Band, g.Key.Channel, g.Select(n => n.BssidKey).Distinct().Count(), g.Max(n => n.RssiDbm), g.Any(n => n.SsidKey == ownSsid)))
            .OrderBy(c => c.Band, StringComparer.Ordinal)
            .ThenBy(c => c.Channel)
            .ToList();

    /// <summary>2.4 GHz channels five or more apart don't overlap; on 5 and 6 GHz only the same channel competes.</summary>
    internal static int Competing(IReadOnlyCollection<(string Band, int Channel)> others, string band, int channel) =>
        others.Count(o => o.Band == band && (band == "2.4 GHz" ? Math.Abs(o.Channel - channel) < 5 : o.Channel == channel));

    private static int Competing(List<Bss> others, string band, int channel) =>
        Competing(others
            .GroupBy(n => n.BssidKey)
            .Select(g => g.First())
            .Where(n => Band(n.FrequencyMhz) is not null && Channel(n.FrequencyMhz) is not null)
            .Select(n => (Band(n.FrequencyMhz)!, Channel(n.FrequencyMhz)!.Value))
            .ToList(), band, channel);

    /// <summary>Of the three non-overlapping 2.4 GHz channels (1, 6, 11), the one with the fewest overlapping access points.</summary>
    internal static int? LeastCrowded24(IReadOnlyCollection<(string Band, int Channel)> others)
    {
        var on24 = others.Where(o => o.Band == "2.4 GHz").ToList();
        return new[] { 1, 6, 11 }.MinBy(candidate => Competing(on24, "2.4 GHz", candidate));
    }

    private static int? LeastCrowded24(List<Bss> others) =>
        LeastCrowded24(others
            .GroupBy(n => n.BssidKey)
            .Select(g => g.First())
            .Where(n => Band(n.FrequencyMhz) == "2.4 GHz" && Channel(n.FrequencyMhz) is not null)
            .Select(n => ("2.4 GHz", Channel(n.FrequencyMhz)!.Value))
            .ToList());

    // ----- history and power -----

    private static WifiHistory? History(int days, List<string> notes)
    {
        const string log = "Microsoft-Windows-WLAN-AutoConfig/Operational";
        var milliseconds = (long)TimeSpan.FromDays(days).TotalMilliseconds;
        var query = new EventLogQuery(log, PathType.LogName,
            $"*[System[(EventID=8003 or EventID=8002) and TimeCreated[timediff(@SystemTime) <= {milliseconds.ToString(CultureInfo.InvariantCulture)}]]]");

        var disconnects = new List<string>();
        var failures = new List<string>();
        try
        {
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    var data = XDocument.Parse(record.ToXml()).Descendants()
                        .Where(e => e.Name.LocalName == "Data")
                        .ToDictionary(e => (string?)e.Attribute("Name") ?? "", e => e.Value, StringComparer.Ordinal);

                    if (record.Id == 8003)
                        disconnects.Add(data.GetValueOrDefault("Reason") is { Length: > 0 } reason ? reason : "unknown");
                    else
                        failures.Add(data.GetValueOrDefault("FailureReason") is { Length: > 0 } reason ? reason : "unknown");
                }
            }
        }
        catch (EventLogException)
        {
            notes.Add("The Wi-Fi event log could not be read.");
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            notes.Add("The Wi-Fi event log needs administrator rights.");
            return null;
        }

        static List<ReasonCount> Top(List<string> reasons) =>
            reasons.GroupBy(r => r.Trim()).Select(g => new ReasonCount(g.Key, g.Count())).OrderByDescending(r => r.Count).Take(5).ToList();

        return new WifiHistory(days, disconnects.Count, failures.Count, Top(disconnects), Top(failures));
    }

    private static bool? PowerSaving(string adapter)
    {
        var notes = new List<string>();
        var escaped = adapter.Replace("'", "\\'", StringComparison.Ordinal);
        var setting = JumpBag.Core.Insight.Wmi.Query(@"root\StandardCimv2", $"SELECT AllowComputerToTurnOffDevice FROM MSFT_NetAdapterPowerManagementSettingData WHERE Name = '{escaped}'", notes, "Adapter power settings").FirstOrDefault();

        // 1 is disabled, 2 is enabled; 0 means the adapter doesn't support it.
        return setting is null ? null : JumpBag.Core.Insight.Wmi.Int(setting, "AllowComputerToTurnOffDevice") switch
        {
            2 => true,
            1 => false,
            _ => null,
        };
    }

    // ----- findings -----

    internal static List<string> Findings(WifiLink? link, int? competing, bool? fasterBand, WifiHistory? history, bool? powerSaving)
    {
        var findings = new List<string>();
        if (link is not null)
        {
            if (link.SignalPercent < 40)
                findings.Add($"Weak signal ({link.SignalPercent}%, {link.RssiDbm} dBm). Expect slow speeds and drops: move closer to the router, remove obstacles, or use a cable or a mesh point.");
            else if (link.SignalPercent < 60)
                findings.Add($"Fair signal ({link.SignalPercent}%, {link.RssiDbm} dBm). Fine for browsing; video calls and games may stutter.");

            if (link.Security.StartsWith("Open", StringComparison.Ordinal) || link.Security.StartsWith("WEP", StringComparison.Ordinal))
                findings.Add($"This network is {link.Security}: others nearby can read unencrypted traffic. Prefer a network with WPA2 or WPA3.");

            if (fasterBand == true)
                findings.Add("You are on 2.4 GHz, but your network is also available on a faster, less crowded band (5 or 6 GHz). Connect to that one, or let the router steer devices between bands.");
            if (link.Band == "2.4 GHz" && competing >= 5)
                findings.Add($"{competing} other access points share or overlap your 2.4 GHz channel {link.Channel}. Congestion makes 2.4 GHz slow; 5 GHz helps most.");
            else if (link.Band is "5 GHz" or "6 GHz" && competing >= 4)
                findings.Add($"{competing} other access points use your channel {link.Channel}. Changing the router's channel may help.");
        }

        if (history is { Disconnects: > 0 } h)
        {
            var perDay = h.Disconnects / (double)h.Days;
            if (perDay >= 1)
            {
                var top = h.DisconnectReasons.FirstOrDefault()?.Reason;
                var line = string.Create(CultureInfo.InvariantCulture, $"Wi-Fi disconnected {h.Disconnects} times in {h.Days} days");
                line += top is null ? "." : $" (most often: \"{top.TrimEnd('.')}\").";
                if (h.DisconnectReasons.Any(r => r.Reason.Contains("driver", StringComparison.OrdinalIgnoreCase)))
                    line += " Disconnects by the driver usually mean a driver problem or power saving: update the Wi-Fi driver from the PC or adapter maker.";
                if (powerSaving == true)
                    line += " Windows may also turn the adapter off to save power (Device Manager, the adapter, Power Management).";
                findings.Add(line);
            }
        }

        return findings;
    }
}
