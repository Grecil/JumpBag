using System.ComponentModel;
using JumpBag.Core.Insight;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only insight tools. Each returns JSON with what it found, nothing masked.</summary>
[McpServerToolType]
public static class InsightTools
{
    [McpServerTool(Name = "get_system_overview", Title = "System overview", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Windows version and build, uptime, PC model, CPU, RAM and memory modules, GPUs with driver versions, physical disks (type, bus, health), volumes with free space, network adapters, and battery charge. Start here to explain a PC.")]
    public static string GetSystemOverview() => InsightJson.Serialize(SystemCollector.Collect());

    [McpServerTool(Name = "get_disk_usage", Title = "Disk usage", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Where disk space goes: free space per volume, Recycle Bin, pagefile and hibernation files, known space users (temp files, Windows Update cache, Windows.old, developer caches, browser caches, Docker and WSL disks) with hints on whether each is safe to clear, the biggest folders in the user profile and AppData, and the largest files. Takes up to budget_seconds; results marked partial are lower bounds.")]
    public static string GetDiskUsage(
        [Description("Time limit for the scan in seconds (5 to 300). Default 25.")] int budget_seconds = 25,
        [Description("How many of the largest files (over 100 MB) to list. Default 20.")] int largest_files = 20) =>
        InsightJson.Serialize(DiskUsageCollector.Collect(budget_seconds, Math.Clamp(largest_files, 0, 100)));

    [McpServerTool(Name = "get_folder_usage", Title = "Folder usage drill-down", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Where a folder's space sits, in one scan (the system drive by default; hidden and system files counted, junctions listed but not followed): up to 20 hotspots, the deepest folders holding at least 1% of it, each with its label, size, file count, last change and largest items, plus the largest files anywhere under it. Labels: windows, app, cache, rebuildable, repo, personal (anything not recognized is personal), other-account. Windows' own folders, caches, rebuildable folders (node_modules, venv, build output) and .git are totals, never broken down; an app's folder is a total unless you ask for its path. Breakdown \"folders\" means asking for that path shows more; \"files\" means its own files are the space. leftover marks app data that looks left by an uninstalled app. Results marked partial are lower bounds.")]
    public static string GetFolderUsage(
        [Description("The folder to scan. Default: the system drive.")] string? path = null,
        [Description("Time limit in seconds (5 to 300). Default 25; a whole drive often needs 60 to 120.")] int budget_seconds = 25,
        [Description("How many of the largest files to list. Default 15.")] int largest_files = 15) =>
        InsightJson.Serialize(FolderUsageCollector.Collect(string.IsNullOrWhiteSpace(path) ? null : path, budget_seconds, Math.Clamp(largest_files, 0, 100)));

    [McpServerTool(Name = "get_startup_items", Title = "Startup items", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Programs that start with Windows, with findings for entries whose program no longer exists: Run registry keys, Startup folders, Store apps' startup tasks (on, off, turned off by the user or by a policy), and scheduled tasks that run at boot or logon (all but Windows' own under \\Microsoft\\Windows, so Office's count), each with its command and whether it is enabled (as in Task Manager's Startup tab).")]
    public static string GetStartupItems() => InsightJson.Serialize(StartupCollector.Collect());

    [McpServerTool(Name = "get_boot_performance", Title = "Boot performance", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("How long recent boots took and which apps, drivers and services made them slower (needs administrator rights), plus last boot, uptime, Fast Startup state, boots in the last 30 days, and the number of enabled startup items.")]
    public static string GetBootPerformance() => InsightJson.Serialize(BootCollector.Collect());

    [McpServerTool(Name = "get_memory_usage", Title = "Memory and CPU usage", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Total and available RAM, commit charge, and the processes using the most memory and CPU right now, grouped by name (for example all Chrome processes together). CPU is sampled over about one second.")]
    public static string GetMemoryUsage(
        [Description("How many process groups to list. Default 15.")] int top = 15) =>
        InsightJson.Serialize(MemoryCollector.Collect(Math.Clamp(top, 1, 100)));

    [McpServerTool(Name = "get_installed_apps", Title = "Installed apps", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Installed apps: desktop apps with version, publisher, install date and size, and Microsoft Store apps registered for this user that have a Start entry (scope \"store\", with version and publisher; frameworks and Windows' own system components left out).")]
    public static string GetInstalledApps(
        [Description("Optional text to match against app name or publisher.")] string? filter = null) =>
        InsightJson.Serialize(AppsCollector.Collect(string.IsNullOrWhiteSpace(filter) ? null : filter));

    [McpServerTool(Name = "get_services", Title = "Services", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Windows services with state, start mode, executable and publisher. By default only non-Microsoft services are listed; counts always cover all services.")]
    public static string GetServices(
        [Description("Also list Microsoft's own services. Default false.")] bool include_microsoft = false) =>
        InsightJson.Serialize(ServicesCollector.Collect(include_microsoft));

    [McpServerTool(Name = "get_security_status", Title = "Security status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Security posture, read only: antivirus products, Microsoft Defender status, firewall per profile, other firewall apps and whether they are on, Secure Boot, BitLocker on the system drive, TPM, UAC, Remote Desktop, the last Windows update installed, and whether the user is an administrator. Problems and findings say which protections are off or out of date, and how to turn them on.")]
    public static string GetSecurityStatus() => InsightJson.Serialize(SecurityCollector.Collect());

    [McpServerTool(Name = "get_recovery_options", Title = "File recovery options", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("What decides whether deleted files can be recovered: each drive's type (SSD or HDD), file system, free space and shadow copies (previous versions) with the space they use and their limit, System Restore points (these need administrator rights), whether TRIM is on, the Recycle Bin, File History, OneDrive, and whether Windows File Recovery (winfr) is installed. Call this first when someone has lost files.")]
    public static string GetRecoveryOptions() => InsightJson.Serialize(RecoveryCollector.Collect());

    [McpServerTool(Name = "get_hardware_health", Title = "Hardware health", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Disk health (and temperature, wear and errors with administrator rights), battery wear and cycle count, and reliability over the last N days: Windows' stability index, app crashes and hangs, failed updates and the most-crashing apps. Blue screens and unexpected shutdowns: get_crash_history.")]
    public static string GetHardwareHealth(
        [Description("How many days of reliability history to include. Default 30.")] int days = 30) =>
        InsightJson.Serialize(HealthCollector.Collect(Math.Clamp(days, 1, 90)));
}
