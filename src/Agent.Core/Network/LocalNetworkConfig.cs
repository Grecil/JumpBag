using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Agent.Core.Insight;
using Microsoft.Win32;

namespace Agent.Core.Network;

/// <summary>A TCP port range Windows keeps for itself (Hyper-V, WSL, Docker and winnat reserve them); apps can't listen there.</summary>
public sealed record PortRange(int Start, int End, bool Administered);

public sealed record PortExclusions(int? DynamicStart, int? DynamicCount, List<PortRange> Ranges)
{
    /// <summary>Ports developers commonly use that fall in a reserved range.</summary>
    public List<int> ReservedCommonPorts { get; init; } = [];
}

/// <summary>DNS over HTTPS for one DNS server the main adapter uses.</summary>
public sealed record DohServer(string Server, string Template, string Mode);

/// <summary>A default route (0.0.0.0/0) and the metric Windows compares: route metric plus interface metric.</summary>
public sealed record DefaultRoute(string Adapter, string Kind, int EffectiveMetric);

/// <summary>A route a VPN adds that covers the local network another adapter is on.</summary>
public sealed record OverlappingRoute(string VpnAdapter, string Prefix, string LocalAdapter, string LocalNetwork);

public sealed record RouteReport(List<DefaultRoute> DefaultRoutes, List<OverlappingRoute> Overlaps)
{
    /// <summary>VPNs sending all traffic through the tunnel with two /1 routes.</summary>
    public List<string> FullTunnelVpns { get; init; } = [];
}

/// <summary>
/// Local network configuration the connectivity ladder doesn't test: TCP ports Windows reserves, DNS over
/// HTTPS, and the routing table (VPN routes and adapter metrics). Read-only.
/// </summary>
public static partial class LocalNetworkConfig
{
    private const string StandardCimv2 = @"root\StandardCimv2";

    /// <summary>Ports dev servers and databases usually listen on.</summary>
    internal static readonly int[] CommonPorts = [80, 443, 1433, 3000, 3001, 3306, 4200, 5000, 5001, 5173, 5432, 5500, 6379, 8000, 8080, 8081, 8443, 8888, 9000, 9200, 27017];

    // ----- reserved ports -----

    public static PortExclusions? Ports(ICollection<string> notes)
    {
        var excluded = Netsh("int ipv4 show excludedportrange protocol=tcp");
        var dynamic = Netsh("int ipv4 show dynamicport tcp");
        if (excluded is null)
        {
            notes.Add("Reserved TCP port ranges couldn't be read.");
            return null;
        }

        return ParsePorts(excluded, dynamic);
    }

    /// <summary>netsh's tables are translated, but their numbers aren't: rows are "start end [*]".</summary>
    internal static PortExclusions ParsePorts(string excluded, string? dynamic)
    {
        var ranges = new List<PortRange>();
        foreach (Match m in RangeRow().Matches(excluded))
        {
            ranges.Add(new PortRange(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), m.Groups[3].Success));
        }

        int? start = null, count = null;
        if (dynamic is not null)
        {
            var numbers = DynamicNumber().Matches(dynamic).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
            if (numbers.Count >= 2)
                (start, count) = (numbers[0], numbers[1]);
        }

        return new PortExclusions(start, count, ranges)
        {
            ReservedCommonPorts = CommonPorts.Where(p => ranges.Any(r => p >= r.Start && p <= r.End)).ToList(),
        };
    }

    [GeneratedRegex(@"^\s*(\d{1,5})\s+(\d{1,5})\s*(\*)?\s*$", RegexOptions.Multiline)]
    private static partial Regex RangeRow();

    [GeneratedRegex(@":\s*(\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex DynamicNumber();

    private static string? Netsh(string arguments)
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var process = Process.Start(start);
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(10_000);
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    // ----- DNS over HTTPS -----

    /// <summary>
    /// For each DNS server the adapter uses that has a DoH template: on when Windows upgrades to it
    /// automatically or the adapter's Settings turn it on; "encrypted only" unless plain DNS is allowed.
    /// </summary>
    public static List<DohServer> Doh(NetworkAdapter? primary, ICollection<string> notes)
    {
        if (primary is null || primary.DnsServers.Count == 0)
            return [];

        var templates = Wmi.Query(StandardCimv2, "SELECT ServerAddress, DohTemplate, AutoUpgrade, AllowFallbackToUdp FROM MSFT_DNSClientDohServerAddress", notes, "DNS over HTTPS")
            .Where(s => Wmi.Str(s, "ServerAddress") is not null)
            .GroupBy(s => Wmi.Str(s, "ServerAddress")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (Template: Wmi.Str(g.First(), "DohTemplate") ?? "", Auto: g.First()["AutoUpgrade"] is true, Fallback: g.First()["AllowFallbackToUdp"] is true), StringComparer.OrdinalIgnoreCase);

        var perAdapter = AdapterDohServers();
        return DohFor(primary.DnsServers, templates, perAdapter);
    }

    internal static List<DohServer> DohFor(IEnumerable<string> servers, IReadOnlyDictionary<string, (string Template, bool Auto, bool Fallback)> templates, IReadOnlySet<string> setInSettings)
    {
        var result = new List<DohServer>();
        foreach (var server in servers)
        {
            if (!templates.TryGetValue(server, out var t) || (!t.Auto && !setInSettings.Contains(server)))
                continue;
            result.Add(new DohServer(server, t.Template, t.Fallback ? "encrypted, plain allowed" : "encrypted only"));
        }

        return result;
    }

    /// <summary>Servers some adapter's Settings set to DoH (Dnscache\InterfaceSpecificParameters\{id}\DohInterfaceSettings\Doh\&lt;ip&gt;).</summary>
    private static HashSet<string> AdapterDohServers()
    {
        var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters");
        foreach (var id in root?.GetSubKeyNames() ?? [])
        {
            foreach (var family in new[] { "Doh", "Doh6" })
            {
                using var key = root!.OpenSubKey($@"{id}\DohInterfaceSettings\{family}");
                foreach (var ip in key?.GetSubKeyNames() ?? [])
                    servers.Add(ip);
            }
        }

        return servers;
    }

    // ----- routes -----

    public static RouteReport? Routes(List<NetworkAdapter> adapters, ICollection<string> notes)
    {
        var interfaceMetric = Wmi.Query(StandardCimv2, "SELECT InterfaceAlias, InterfaceMetric FROM MSFT_NetIPInterface WHERE AddressFamily = 2", notes, "Interface metrics")
            .Where(i => Wmi.Str(i, "InterfaceAlias") is not null)
            .GroupBy(i => Wmi.Str(i, "InterfaceAlias")!)
            .ToDictionary(g => g.Key, g => Convert.ToInt32(g.First()["InterfaceMetric"] ?? 0, CultureInfo.InvariantCulture));
        var routes = Wmi.Query(StandardCimv2, "SELECT DestinationPrefix, InterfaceAlias, RouteMetric FROM MSFT_NetRoute WHERE AddressFamily = 2", notes, "Routes")
            .Select(r => (Prefix: Wmi.Str(r, "DestinationPrefix") ?? "", Alias: Wmi.Str(r, "InterfaceAlias") ?? "", Metric: Convert.ToInt32(r["RouteMetric"] ?? 0, CultureInfo.InvariantCulture)))
            .ToList();
        var local = Wmi.Query(StandardCimv2, "SELECT InterfaceAlias, IPAddress, PrefixLength FROM MSFT_NetIPAddress WHERE AddressFamily = 2", notes, "Addresses")
            .Select(a => (Alias: Wmi.Str(a, "InterfaceAlias") ?? "", Address: Wmi.Str(a, "IPAddress") ?? "", Length: Convert.ToInt32(a["PrefixLength"] ?? 32, CultureInfo.InvariantCulture)))
            .ToList();
        if (routes.Count == 0)
            return null;

        return AnalyseRoutes(adapters, routes, interfaceMetric, local);
    }

    internal static RouteReport AnalyseRoutes(
        List<NetworkAdapter> adapters,
        List<(string Prefix, string Alias, int Metric)> routes,
        IReadOnlyDictionary<string, int> interfaceMetric,
        List<(string Alias, string Address, int Length)> addresses)
    {
        var connected = adapters.Where(a => a.Connected).ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
        var defaults = routes
            .Where(r => r.Prefix == "0.0.0.0/0" && connected.ContainsKey(r.Alias))
            .Select(r => new DefaultRoute(r.Alias, connected[r.Alias].Kind, r.Metric + interfaceMetric.GetValueOrDefault(r.Alias)))
            .OrderBy(r => r.EffectiveMetric)
            .ToList();

        // The local networks of the adapters that aren't VPNs, and the routes VPNs add.
        var lans = addresses
            .Where(a => connected.TryGetValue(a.Alias, out var adapter) && adapter.Kind != "vpn" && a.Length is >= 8 and < 32 && !a.Address.StartsWith("169.254.", StringComparison.Ordinal))
            .Select(a => (a.Alias, Network: Network(a.Address, a.Length)))
            .Where(l => l.Network is not null)
            .ToList();
        var overlaps = new List<OverlappingRoute>();
        foreach (var route in routes.Where(r => connected.TryGetValue(r.Alias, out var a) && a.Kind == "vpn"))
        {
            if (route.Prefix == "0.0.0.0/0" || ParsePrefix(route.Prefix) is not { } vpnNet || vpnNet.Length is < 8 or >= 32 || IsSpecial(vpnNet.Address))
                continue;
            foreach (var (alias, lan) in lans)
            {
                // Windows uses the most specific route: a VPN route wider than the LAN leaves the LAN alone.
                if (Overlap(vpnNet, lan!.Value) && vpnNet.Length >= lan.Value.Length)
                    overlaps.Add(new OverlappingRoute(route.Alias, route.Prefix, alias, $"{lan.Value.Address}/{lan.Value.Length}"));
            }
        }

        // OpenVPN and WireGuard send everything through the tunnel with 0.0.0.0/1 and 128.0.0.0/1,
        // which beat any default route without replacing it.
        var fullTunnel = routes
            .Where(r => r.Prefix is "0.0.0.0/1" or "128.0.0.0/1" && connected.TryGetValue(r.Alias, out var a) && a.Kind == "vpn")
            .GroupBy(r => r.Alias)
            .Where(g => g.Select(r => r.Prefix).Distinct().Count() == 2)
            .Select(g => g.Key)
            .ToList();

        return new RouteReport(defaults, overlaps.DistinctBy(o => (o.VpnAdapter, o.Prefix, o.LocalAdapter)).ToList()) { FullTunnelVpns = fullTunnel };
    }

    private static bool IsSpecial(IPAddress address) => address.GetAddressBytes()[0] is 0 or 127 or >= 224;

    private static (IPAddress Address, int Length)? Network(string address, int length) =>
        IPAddress.TryParse(address, out var ip) ? (Mask(ip, length), length) : null;

    private static (IPAddress Address, int Length)? ParsePrefix(string prefix)
    {
        var parts = prefix.Split('/');
        return parts.Length == 2 && IPAddress.TryParse(parts[0], out var ip) && int.TryParse(parts[1], out var length) ? (Mask(ip, length), length) : null;
    }

    private static IPAddress Mask(IPAddress ip, int length)
    {
        var value = ToUInt(ip) & (length == 0 ? 0u : uint.MaxValue << (32 - length));
        return new IPAddress(BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value)));
    }

    private static uint ToUInt(IPAddress ip) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());

    /// <summary>Two networks overlap when the shorter prefix contains the other's start.</summary>
    private static bool Overlap((IPAddress Address, int Length) a, (IPAddress Address, int Length) b)
    {
        var shorter = Math.Min(a.Length, b.Length);
        var mask = shorter == 0 ? 0u : uint.MaxValue << (32 - shorter);
        return (ToUInt(a.Address) & mask) == (ToUInt(b.Address) & mask);
    }
}
