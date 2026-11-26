using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace JumpBag.Core.Network;

/// <summary>Checks that a device on the local network is there, even when it ignores pings.</summary>
public static class LocalLink
{
    [DllImport("iphlpapi.dll")]
    private static extern int SendARP(uint destination, uint source, byte[] macAddress, ref uint length);

    /// <summary>
    /// True when the IPv4 address answers ARP, the local network's "who has this address?" request.
    /// Routers and PCs whose firewall drops pings still answer it. The hardware address it returns is
    /// discarded: only the yes or no is used.
    /// </summary>
    public static bool AnswersArp(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var mac = new byte[6];
        var length = (uint)mac.Length;
        var destination = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
        try
        {
            return SendARP(destination, 0, mac, ref length) == 0 && length > 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }
}
