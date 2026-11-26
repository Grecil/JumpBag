using System.Runtime.InteropServices;

namespace JumpBag.Core.Network;

/// <summary>
/// The Native Wifi API (wlanapi.dll). Used instead of parsing "netsh wlan" output, which is translated
/// into the Windows display language. Structures are read at fixed offsets from the Windows SDK headers.
/// </summary>
internal static class WlanNative
{
    public const int ErrorAccessDenied = 5;
    public const int ErrorServiceNotActive = 1062;

    // WLAN_INTF_OPCODE values.
    public const int OpcodeCurrentConnection = 7;
    public const int OpcodeChannelNumber = 8;
    public const int OpcodeRssi = 0x10000102;

    // Sizes and offsets (x64 and x86 alike: these structures hold no pointers).
    public const int InterfaceInfoSize = 532;     // WLAN_INTERFACE_INFO: GUID, WCHAR[256], state
    public const int ConnectionAttributesSize = 604;
    public const int BssEntrySize = 360;          // WLAN_BSS_ENTRY

    [DllImport("wlanapi.dll")]
    public static extern int WlanOpenHandle(int clientVersion, IntPtr reserved, out int negotiatedVersion, out IntPtr handle);

    [DllImport("wlanapi.dll")]
    public static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    public static extern int WlanQueryInterface(IntPtr handle, in Guid iface, int opcode, IntPtr reserved, out int dataSize, out IntPtr data, out int valueType);

    [DllImport("wlanapi.dll")]
    public static extern int WlanScan(IntPtr handle, in Guid iface, IntPtr ssid, IntPtr informationElement, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern int WlanGetNetworkBssList(IntPtr handle, in Guid iface, IntPtr ssid, int bssType, int securityEnabled, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    public static extern void WlanFreeMemory(IntPtr memory);

    public static byte[] ReadBytes(IntPtr pointer, int offset, int count)
    {
        var bytes = new byte[count];
        Marshal.Copy(pointer + offset, bytes, 0, count);
        return bytes;
    }

    public static string PhyName(int phy) => phy switch
    {
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "802.11n (Wi-Fi 4)",
        8 => "802.11ac (Wi-Fi 5)",
        10 => "802.11ax (Wi-Fi 6/6E)",
        11 => "802.11be (Wi-Fi 7)",
        _ => "other",
    };

    public static string AuthName(int algorithm) => algorithm switch
    {
        1 => "Open",
        2 => "WEP (shared key)",
        3 => "WPA-Enterprise",
        4 => "WPA-Personal",
        6 => "WPA2-Enterprise",
        7 => "WPA2-Personal",
        8 or 11 => "WPA3-Enterprise",
        9 => "WPA3-Personal",
        10 => "Enhanced Open (OWE)",
        _ => "other",
    };
}
