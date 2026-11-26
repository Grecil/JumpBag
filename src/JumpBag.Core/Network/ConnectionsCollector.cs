using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Network;

public sealed record RemoteEndpoint(string Address, int Port, int Connections, bool Local);

/// <summary>Network activity of all processes with one name (for example every svchost or chrome process).</summary>
public sealed record ProcessConnections(
    string Process,
    List<string> Services,
    int Established,
    List<int> ListeningTcp,
    List<int> ListeningUdp,
    List<RemoteEndpoint> TopRemotes);

public sealed record AdapterThroughput(string Adapter, double ReceivedKBps, double SentKBps);

public sealed record ConnectionsReport
{
    public int Established { get; init; }
    public int ListeningPorts { get; init; }
    public List<ProcessConnections> Processes { get; init; } = [];

    /// <summary>Traffic per adapter over about one second. Windows doesn't count bytes per process without tracing.</summary>
    public List<AdapterThroughput> Throughput { get; init; } = [];

    public List<string> Notes { get; init; } = [];
}

/// <summary>Which processes have network connections and listening ports, like Get-NetTCPConnection grouped by process. Read-only.</summary>
public static class ConnectionsCollector
{
    private const int Listen = 2;
    private const int Established = 5;
    private const int FirstEphemeralPort = 49152;

    public static ConnectionsReport Collect(int top = 20)
    {
        var notes = new List<string>();
        var before = Counters();
        var names = new Dictionary<int, string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    names[process.Id] = process.ProcessName;
                }
                catch (InvalidOperationException)
                {
                    // exited meanwhile
                }
            }
        }

        var services = Wmi.Query(Wmi.Cimv2, "SELECT Name, ProcessId FROM Win32_Service WHERE State = 'Running'", notes, "Services")
            .Select(s => (Pid: Wmi.Int(s, "ProcessId") ?? 0, Name: Wmi.Str(s, "Name")))
            .Where(s => s.Pid > 0 && s.Name is not null)
            .ToLookup(s => s.Pid, s => s.Name!);

        var tcp = Wmi.Query(@"root\StandardCimv2", "SELECT LocalAddress, LocalPort, RemoteAddress, RemotePort, State, OwningProcess FROM MSFT_NetTCPConnection", notes, "TCP connections")
            .Select(c => (Local: Wmi.Str(c, "LocalAddress") ?? "", LocalPort: Wmi.Int(c, "LocalPort") ?? 0, Remote: Wmi.Str(c, "RemoteAddress") ?? "",
                RemotePort: Wmi.Int(c, "RemotePort") ?? 0, State: Wmi.Int(c, "State") ?? 0, Pid: Wmi.Int(c, "OwningProcess") ?? 0))
            .ToList();
        var udp = Wmi.Query(@"root\StandardCimv2", "SELECT LocalAddress, LocalPort, OwningProcess FROM MSFT_NetUDPEndpoint", notes, "UDP ports")
            .Select(u => (Local: Wmi.Str(u, "LocalAddress") ?? "", LocalPort: Wmi.Int(u, "LocalPort") ?? 0, Pid: Wmi.Int(u, "OwningProcess") ?? 0))
            .ToList();

        string NameOf(int pid) => pid switch
        {
            0 => "System Idle",
            4 => "System",
            _ => names.GetValueOrDefault(pid) ?? $"process {pid}",
        };

        var established = tcp.Where(c => c.State == Established && !IsLoopback(c.Remote)).ToList();
        var listeningTcp = tcp.Where(c => c.State == Listen && !IsLoopback(c.Local)).ToList();
        var listeningUdp = udp.Where(u => !IsLoopback(u.Local) && u.LocalPort is > 0 and < FirstEphemeralPort).ToList();

        var pids = established.Select(c => c.Pid).Concat(listeningTcp.Select(c => c.Pid)).Concat(listeningUdp.Select(u => u.Pid)).Distinct();
        var processes = pids
            .GroupBy(NameOf, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var ids = group.ToHashSet();
                var mine = established.Where(c => ids.Contains(c.Pid)).ToList();
                return new ProcessConnections(
                    group.Key,
                    ids.SelectMany(pid => services[pid]).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Take(10).ToList(),
                    mine.Count,
                    listeningTcp.Where(c => ids.Contains(c.Pid)).Select(c => c.LocalPort).Distinct().Order().ToList(),
                    listeningUdp.Where(u => ids.Contains(u.Pid)).Select(u => u.LocalPort).Distinct().Order().ToList(),
                    mine.GroupBy(c => (c.Remote, c.RemotePort))
                        .Select(g => new RemoteEndpoint(g.Key.Remote, g.Key.RemotePort, g.Count(), IsLocal(g.Key.Remote)))
                        .OrderByDescending(r => r.Connections)
                        .Take(5)
                        .ToList());
            })
            .OrderByDescending(p => p.Established)
            .ThenByDescending(p => p.ListeningTcp.Count + p.ListeningUdp.Count)
            .Take(top)
            .ToList();

        // At least a second between the two counter readings.
        var wait = TimeSpan.FromSeconds(1) - before.Elapsed.Elapsed;
        if (wait > TimeSpan.Zero)
            Thread.Sleep(wait);
        var throughput = Throughput(before, Counters());

        return new ConnectionsReport
        {
            Established = established.Count,
            ListeningPorts = listeningTcp.Select(c => c.LocalPort).Concat(listeningUdp.Select(u => u.LocalPort)).Distinct().Count(),
            Processes = processes,
            Throughput = throughput,
            Notes = notes.Distinct().ToList(),
        };
    }

    private sealed record Sample(Stopwatch Elapsed, Dictionary<string, (long Received, long Sent)> Bytes);

    private static Sample Counters() => new(
        Stopwatch.StartNew(),
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && !SystemCollector.IsPseudoAdapter(n))
            .GroupBy(n => n.Name)
            .ToDictionary(g => g.Key, g =>
            {
                var stats = g.First().GetIPStatistics();
                return (stats.BytesReceived, stats.BytesSent);
            }));

    private static List<AdapterThroughput> Throughput(Sample before, Sample after)
    {
        var seconds = Math.Max(before.Elapsed.Elapsed.TotalSeconds, 0.1);
        return after.Bytes
            .Where(a => before.Bytes.ContainsKey(a.Key))
            .Select(a => new AdapterThroughput(
                a.Key,
                Math.Round(Math.Max(0, a.Value.Received - before.Bytes[a.Key].Received) / 1024d / seconds, 1),
                Math.Round(Math.Max(0, a.Value.Sent - before.Bytes[a.Key].Sent) / 1024d / seconds, 1)))
            .OrderByDescending(a => a.ReceivedKBps + a.SentKBps)
            .ToList();
    }

    internal static bool IsLoopback(string address) =>
        IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip);

    /// <summary>True for addresses on a local or private network rather than the internet.</summary>
    internal static bool IsLocal(string address)
    {
        if (!IPAddress.TryParse(address, out var ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;

        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }
}
