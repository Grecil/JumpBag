using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace JumpBag.Core.Network;

/// <summary>
/// One DNS server's reply to one query. <see cref="Responded"/> is false on a timeout or network error;
/// <see cref="Works"/> is true only when the server answered with at least one record.
/// </summary>
public sealed record DnsAnswer(string Server, bool Responded, string Result, int Answers, double? Milliseconds)
{
    public bool Works => Responded && Result == "ok" && Answers > 0;
}

/// <summary>
/// Asks a DNS server directly over UDP, bypassing Windows' DNS cache, so a broken server shows up even
/// while cached answers still work. It sends one A query and reads only the reply's header.
/// </summary>
public static class DnsProbe
{
    /// <summary>The name Windows itself looks up to test connectivity.</summary>
    public const string ProbeName = "www.msftconnecttest.com";

    /// <summary>
    /// Asks Windows' own DNS client, the way it's set up (over HTTPS, through a VPN's rules), but for a fresh answer:
    /// one from its cache says nothing about whether lookups work now.
    /// </summary>
    internal static bool ResolvesWithoutCache(string name = ProbeName)
    {
        const ushort addressRecord = 1;
        const uint bypassCache = 0x8;
        var records = IntPtr.Zero;
        try
        {
            return DnsQuery(name, addressRecord, bypassCache, IntPtr.Zero, out records, IntPtr.Zero) == 0 && records != IntPtr.Zero;
        }
        finally
        {
            if (records != IntPtr.Zero)
                DnsFree(records, 1);
        }
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery(string name, ushort type, uint options, IntPtr extra, out IntPtr records, IntPtr reserved);

    [DllImport("dnsapi.dll")]
    private static extern void DnsFree(IntPtr data, int freeType);

    public static readonly IPAddress[] PublicResolvers = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8")];

    public static async Task<DnsAnswer> QueryAsync(IPAddress server, string name, TimeSpan timeout, CancellationToken cancel = default)
    {
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        var query = BuildQuery(id, name);
        using var udp = new UdpClient(server.AddressFamily);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timer.CancelAfter(timeout);
        var watch = Stopwatch.StartNew();
        try
        {
            await udp.SendAsync(query, new IPEndPoint(server, 53), timer.Token);
            while (true)
            {
                var reply = await udp.ReceiveAsync(timer.Token);
                if (!reply.RemoteEndPoint.Address.Equals(server))
                    continue;
                if (ParseHeader(reply.Buffer) is { } header && header.Id == id && header.IsResponse)
                    return new DnsAnswer(server.ToString(), true, ResultName(header.ResponseCode), header.AnswerCount, Math.Round(watch.Elapsed.TotalMilliseconds, 1));
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new DnsAnswer(server.ToString(), false, "no reply", 0, null);
        }
        catch (SocketException ex)
        {
            // An ICMP "port unreachable" shows up as ConnectionReset on Windows.
            var result = ex.SocketErrorCode == SocketError.ConnectionReset ? "port closed" : ex.SocketErrorCode.ToString();
            return new DnsAnswer(server.ToString(), false, result, 0, null);
        }
    }

    /// <summary>Asks each server in parallel. Each gets two tries, because a single UDP packet can be lost.</summary>
    public static async Task<List<DnsAnswer>> QueryAllAsync(IEnumerable<IPAddress> servers, string name = ProbeName, CancellationToken cancel = default)
    {
        async Task<DnsAnswer> Twice(IPAddress server)
        {
            var first = await QueryAsync(server, name, TimeSpan.FromSeconds(1.5), cancel);
            return first.Responded ? first : await QueryAsync(server, name, TimeSpan.FromSeconds(1.5), cancel);
        }

        return [.. await Task.WhenAll(servers.Distinct().Select(Twice))];
    }

    internal static byte[] BuildQuery(ushort id, string name)
    {
        var labels = name.TrimEnd('.').Split('.');
        if (name.Length > 253 || labels.Any(label => label.Length is 0 or > 63 || label.Any(c => c > 127)))
            throw new ArgumentException($"'{name}' is not a valid DNS name.", nameof(name));

        var packet = new List<byte>(18 + name.Length);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[0..], id);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], 0x0100); // a standard query, recursion desired
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], 1);      // one question
        packet.AddRange(header.ToArray());

        foreach (var label in labels)
        {
            packet.Add((byte)label.Length);
            packet.AddRange(Encoding.ASCII.GetBytes(label));
        }

        packet.Add(0);
        packet.AddRange([0, 1, 0, 1]); // type A, class IN
        return [.. packet];
    }

    internal readonly record struct ReplyHeader(ushort Id, bool IsResponse, int ResponseCode, int AnswerCount);

    internal static ReplyHeader? ParseHeader(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < 12)
            return null;

        var flags = BinaryPrimitives.ReadUInt16BigEndian(reply[2..]);
        return new ReplyHeader(
            BinaryPrimitives.ReadUInt16BigEndian(reply),
            (flags & 0x8000) != 0,
            flags & 0x000F,
            BinaryPrimitives.ReadUInt16BigEndian(reply[6..]));
    }

    internal static string ResultName(int responseCode) => responseCode switch
    {
        0 => "ok",
        2 => "server failure",
        3 => "name does not exist",
        5 => "refused",
        _ => $"error {responseCode}",
    };
}
