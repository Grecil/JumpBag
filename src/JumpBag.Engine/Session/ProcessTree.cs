using System.Diagnostics;
using System.Runtime.InteropServices;

namespace JumpBag.Engine.Session;

/// <summary>A process, named by its id and start time together: ids are reused, the pair isn't.</summary>
public sealed record ProcessIdentity(int Id, DateTime Started, string Name);

/// <summary>
/// Parent and child processes. A session belongs to the agent: the process that runs the shells the agent's
/// commands run in (Claude Code, Cursor, VS Code, Claude Desktop). Only that process's descendants may use it.
/// </summary>
public static class ProcessTree
{
    /// <summary>Programs that only carry a command: a session binds to whatever started them.</summary>
    private static readonly HashSet<string> Carriers = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "bash", "sh", "zsh", "fish", "conhost", "OpenConsole", "wsl", "wslhost", "git-bash", "mintty",
        "jumpbag", "jumpbag-mcp", "dotnet", "node", "uv", "uvx", "npx", "python", "python3", "timeout", "runas",
    };

    /// <summary>Where the walk up stops: desktop and service hosts, which run everything else too.</summary>
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "WindowsTerminal", "sihost", "svchost", "services", "wininit", "winlogon", "userinit", "System", "Idle", "smss", "csrss", "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost",
        "Taskmgr", "PowerToys.PowerLauncher",
    };

    /// <summary>
    /// The agent a command line comes from: up from this process, past shells and carriers, to the first program
    /// that isn't one. Started from a terminal by hand, that's the terminal or Explorer, which run everything: then
    /// the session binds to the outermost shell instead, so only that window's commands may use it. With no shell between
    /// (the Run box, a shortcut), there's no owner, and no session starts.
    /// </summary>
    /// <param name="fromPid">The parent of the process that asks.</param>
    /// <param name="childStarted">When the process that asks started: a parent younger than that has a reused id.</param>
    public static ProcessIdentity? Agent(int fromPid, DateTime? childStarted = null) => Agent(fromPid, childStarted, Parents(), Identify);

    internal static ProcessIdentity? Agent(int fromPid, DateTime? childStarted, Dictionary<int, int> parents, Func<int, ProcessIdentity?> identify)
    {
        if (fromPid <= 4)
            return null; // no parent known (0 is Idle, 4 is System): no owner to bind a session to
        if (identify(fromPid) is { } first && first.Started > childStarted)
            return null; // the real parent is gone
        ProcessIdentity? outermostCarrier = null;
        var pid = fromPid;
        for (var depth = 0; depth < 32 && identify(pid) is { } current; depth++)
        {
            if (Hosts.Contains(current.Name))
                return outermostCarrier; // never the host itself: everything started from the desktop descends from it
            if (!Carriers.Contains(current.Name))
                return Topmost(current, parents, identify);
            outermostCarrier = current;
            if (!parents.TryGetValue(pid, out var parent) || identify(parent) is not { } next || next.Started > current.Started)
                return outermostCarrier; // the parent is gone (or its id was reused by a younger process)
            pid = parent;
        }

        return outermostCarrier;
    }

    /// <summary>
    /// The app's own top process. Electron apps (Claude Desktop, VS Code, Cursor) run as a main process with helpers of
    /// the same name under it: the MCP server runs under one helper and the terminal under another. Binding to the
    /// helper would refuse the same app's other half, so the session binds to the main one, and every part of that
    /// app may use it.
    /// </summary>
    private static ProcessIdentity Topmost(ProcessIdentity process, Dictionary<int, int> parents, Func<int, ProcessIdentity?> identify)
    {
        var top = process;
        for (var depth = 0; depth < 16; depth++)
        {
            if (!parents.TryGetValue(top.Id, out var parent) || identify(parent) is not { } next
                || next.Started > top.Started || !next.Name.Equals(top.Name, StringComparison.OrdinalIgnoreCase))
                return top;
            top = next;
        }

        return top;
    }

    /// <summary>Whether a process is the ancestor, or one of its descendants (each parent started before its child).</summary>
    public static bool Descends(int pid, ProcessIdentity ancestor)
    {
        var parents = Parents();
        for (var depth = 0; depth < 64; depth++)
        {
            if (Identify(pid) is not { } current)
                return false;
            if (current.Id == ancestor.Id)
                return Math.Abs((current.Started - ancestor.Started).TotalSeconds) < 1;
            if (!parents.TryGetValue(pid, out var parent) || Identify(parent) is not { } next || next.Started > current.Started)
                return false;
            pid = parent;
        }

        return false;
    }

    /// <summary>The process at which the way up ends because its parent is gone. Null when it leads to the top.</summary>
    internal static ProcessIdentity? LostAt(int pid)
    {
        var parents = Parents();
        for (var depth = 0; depth < 64 && Identify(pid) is { } current && !Hosts.Contains(current.Name); depth++)
        {
            if (!parents.TryGetValue(pid, out var parent) || Identify(parent) is not { } next || next.Started > current.Started)
                return current;
            pid = parent;
        }

        return null;
    }

    public static ProcessIdentity? Identify(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return new ProcessIdentity(pid, process.StartTime.ToUniversalTime(), process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Every process's parent, from one snapshot.</summary>
    public static Dictionary<int, int> Parents()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == new IntPtr(-1))
            return parents;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
                parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return parents;
    }

    private const uint SnapProcess = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
