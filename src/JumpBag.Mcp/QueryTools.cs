using System.ComponentModel;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Two general read-only tools for the long tail no focused tool covers, so the agent never needs a shell to look.</summary>
[McpServerToolType]
public static class QueryTools
{
    [McpServerTool(Name = "query_registry", Title = "Registry Editor (read-only)", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Reads a registry key, like a read-only Registry Editor, for settings no focused tool covers: the key's values and its subkeys' names, or its subkeys read down to depth levels. Paths start with HKLM, HKCU, HKCR, HKU or HKCC (HKLM\\SOFTWARE\\..., HKEY_LOCAL_MACHINE\\... and HKLM:\\... all work). Not read: the SAM and SECURITY hives, environment variables, Wi-Fi networks, Bluetooth pairing, and lists of recent files and commands. Values named like secrets (passwords, tokens, keys) or Wi-Fi hints, and values that look like hardware addresses or tokens, are hidden. Binary values show their size only. Capped at 150 keys and 100 values per key; names and paths are masked. Use the focused tools first when they fit (get_policies for policies, get_startup_items for Run keys); changes go through the registry pack's actions, never this. Nothing is changed.")]
    public static string QueryRegistry(
        [Description("The key, such as HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion.")] string path,
        [Description("Only this value of the key.")] string? value = null,
        [Description("How many levels of subkeys to read, 0 to 3. Default 0: the key's values and its subkeys' names.")] int depth = 0,
        [Description("Read the 32-bit view (WOW6432Node), where 32-bit programs keep their settings.")] bool view32 = false) =>
        InsightJson.Serialize(RegistryQuery.Read(path, value, depth, view32));

    [McpServerTool(Name = "query_cim", Title = "WMI / CIM query (read-only)", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Runs one WQL SELECT against WMI (CIM) for facts no focused tool covers, such as SELECT Name, StartMode, State FROM Win32_Service WHERE StartMode = 'Disabled', or SELECT * FROM MSFT_PhysicalDisk in root\\Microsoft\\Windows\\Storage. SELECT only (WQL can't change anything), one query at a time, in these namespaces: root\\cimv2 (default), root\\StandardCimv2, root\\wmi, root\\SecurityCenter2, root\\Microsoft\\Windows\\Storage, root\\Microsoft\\Windows\\Defender, root\\Microsoft\\Windows\\DeviceGuard, root\\cimv2\\power, root\\cimv2\\Security\\MicrosoftVolumeEncryption, root\\cimv2\\Security\\MicrosoftTpm, root\\Microsoft\\Windows\\WindowsUpdate. Properties that identify hardware or people or can hold secrets (MAC addresses, serial numbers, UUIDs, SSIDs, SIDs, product keys, command lines) are left out and listed in hiddenProperties; Win32_Environment isn't read. Capped at 50 rows by default (up to 200), 30 properties per row and 15 seconds; names and paths are masked. Nothing is changed.")]
    public static string QueryCim(
        [Description("One WQL SELECT query.")] string query,
        [Description("The namespace. Default root\\cimv2.")] string? @namespace = null,
        [Description("Most rows to return, 1 to 200. Default 50.")] int max = 50) =>
        InsightJson.Serialize(CimQuery.Run(query, @namespace, max));
}
