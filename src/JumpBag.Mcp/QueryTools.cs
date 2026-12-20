using System.ComponentModel;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Two general read-only tools for the long tail no focused tool covers: any registry key, any WMI class.</summary>
[McpServerToolType]
public static class QueryTools
{
    [McpServerTool(Name = "query_registry", Title = "Registry Editor (read-only)", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Reads a registry key, like a read-only Registry Editor, for anything no focused tool covers: the key's values and its subkeys' names, or its subkeys read down to depth levels. Paths start with HKLM, HKCU, HKCR, HKU or HKCC (HKLM\\SOFTWARE\\..., HKEY_LOCAL_MACHINE\\... and HKLM:\\... all work). Every key this process's rights can open is read and every value comes back as it is (binary values as hex, up to 512 bytes); the SAM and SECURITY hives open only as SYSTEM. Capped at 500 keys and 500 values per key to keep the answer readable. Use the focused tools first when they fit (get_policies for policies, get_startup_items for Run keys); to change a value, use the registry pack's actions (undoable) or your own shell. Nothing is changed.")]
    public static string QueryRegistry(
        [Description("The key, such as HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion.")] string path,
        [Description("Only this value of the key.")] string? value = null,
        [Description("How many levels of subkeys to read, 0 to 5. Default 0: the key's values and its subkeys' names.")] int depth = 0,
        [Description("Read the 32-bit view (WOW6432Node), where 32-bit programs keep their settings.")] bool view32 = false) =>
        InsightJson.Serialize(RegistryQuery.Read(path, value, depth, view32));

    [McpServerTool(Name = "query_cim", Title = "WMI / CIM query (read-only)", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Runs one WQL SELECT against WMI (CIM) in any namespace, for facts no focused tool covers, such as SELECT Name, StartMode, State FROM Win32_Service WHERE StartMode = 'Disabled', SELECT * FROM MSFT_PhysicalDisk in root\\Microsoft\\Windows\\Storage, or SELECT Name, CommandLine FROM Win32_Process. SELECT only (WQL can't change anything) and one query at a time; event queries, which wait for something to happen, aren't run. Every property comes back as it is. Capped at 50 rows by default (up to 5,000), 100 properties per row and 30 seconds. Nothing is changed, with one exception: don't query Win32_Product, because Windows Installer then checks every installed program and can repair some. Use get_installed_apps instead.")]
    public static string QueryCim(
        [Description("One WQL SELECT query.")] string query,
        [Description("The namespace. Default root\\cimv2.")] string? @namespace = null,
        [Description("Most rows to return, 1 to 5000. Default 50.")] int max = 50) =>
        InsightJson.Serialize(CimQuery.Run(query, @namespace, max));
}
