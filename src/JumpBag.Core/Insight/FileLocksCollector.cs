using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace JumpBag.Core.Insight;

/// <summary>A program that has the file open. App is its display name, Process its program name.</summary>
public sealed record FileLock(string App, string Process, int Pid, string Kind, string? Service);

public sealed record FileLocksReport
{
    public string Path { get; init; } = "";
    public bool Exists { get; init; }

    /// <summary>For a folder: how many files under it were checked.</summary>
    public int FilesChecked { get; init; }
    public List<FileLock> LockedBy { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Which programs have a file open, or any file under a folder. It asks Windows' Restart Manager, as installers do
/// before they replace files, so it needs no driver and no extra download. Read-only: it never asks a program to close.
/// </summary>
public static class FileLocksCollector
{
    private const int MaxFiles = 5000;
    private const string Self = "JumpBag itself";

    public static FileLocksReport Collect(string path)
    {
        var notes = new List<string>();
        path = System.IO.Path.GetFullPath(path);
        var folder = Directory.Exists(path);
        if (!folder && !File.Exists(path))
            return new FileLocksReport { Path = path, Findings = [$"{path} doesn't exist, or this account can't see it."] };

        var files = folder ? FilesUnder(path, notes) : [path];
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || System.IO.Path.GetPathRoot(path) is { } root && new DriveInfo(root).DriveType == DriveType.Network)
            notes.Add("This is on another PC or a NAS. Only programs on this PC show up here; the file can also be open on another one.");

        if (files.Count == 0)
            notes.Add("The folder has no files in it that this account can see, so there was nothing to check.");
        var locks = files.Count == 0 ? [] : Ask(files, notes);
        return new FileLocksReport
        {
            Path = path,
            Exists = true,
            FilesChecked = files.Count,
            LockedBy = locks ?? [],
            Findings = locks is null ? [] : Findings(locks, folder),
            Notes = notes,
        };
    }

    private static List<string> FilesUnder(string folder, List<string> notes)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = Directory.EnumerateFiles(folder, "*", options).Take(MaxFiles + 1).ToList();
        if (files.Count > MaxFiles)
        {
            files.RemoveAt(MaxFiles);
            notes.Add($"Only the first {MaxFiles} files in this folder were checked. Ask about a smaller folder, or the file itself.");
        }

        return files;
    }

    internal static List<string> Findings(List<FileLock> locks, bool folder)
    {
        var what = folder ? "a file in this folder" : "this file";
        if (locks.Count == 0)
            return [$"No program has {what} open. If Windows still refuses to change it, look at its permissions (get_permissions) or the read-only setting."
                + (folder ? " A terminal or program that works inside the folder also blocks deleting it, and doesn't show up here: close those, or use Sysinternals Handle (sysinternals playbook)." : "")];

        return [.. locks.Select(l =>
        {
            var name = l.App.Equals(l.Process, StringComparison.OrdinalIgnoreCase) ? l.App : $"{l.App} ({l.Process})";
            return $"{name}, process {l.Pid}, has {what} open. " + l.Kind switch
            {
                "app" => "Save your work there and close it.",
                "File Explorer" => "Close its windows, or turn off the preview pane. Restarting Windows Explorer in Task Manager frees it too.",
                "service" => $"It's the service {l.Service}. get_services shows what it belongs to. Stop it only if you know that nothing needs it, and start it again afterwards.",
                "console program" => "Let it finish, or stop it in its terminal.",
                Self => "That's JumpBag's own program file. It's free again when this command ends, or when you close the AI app that runs JumpBag.",
                "critical Windows process" => "It can't be closed while Windows runs. Restart, and change the file before that program opens it again.",
                _ => "It has no window. Close the app it belongs to, or its icon near the clock.",
            };
        })];
    }

    // ----- Restart Manager -----

    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess
    {
        public int Pid;
        public FILETIME Started;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public int Type;
        public uint Status;
        public uint Session;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint fileCount, string[] files, uint appCount, IntPtr apps, uint serviceCount, IntPtr services);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? processes, out uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);

    private const int MoreData = 234;

    /// <summary>Null when Windows couldn't answer, which isn't the same as nobody having it open.</summary>
    private static List<FileLock>? Ask(List<string> files, List<string> notes)
    {
        var error = RmStartSession(out var session, 0, new StringBuilder(33));
        if (error != 0)
            return Failed(error);
        try
        {
            error = RmRegisterResources(session, (uint)files.Count, [.. files], 0, IntPtr.Zero, 0, IntPtr.Zero);
            if (error != 0)
                return Failed(error);

            // The list can grow between the two calls, so ask again until it fits.
            ProcessInfo[] processes = [];
            uint count = 0;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                error = RmGetList(session, out var needed, ref count, processes.Length == 0 ? null : processes, out _);
                if (error != MoreData)
                    break;
                processes = new ProcessInfo[needed + 4];
                count = (uint)processes.Length;
            }

            if (error != 0)
                return Failed(error);

            // A big folder takes seconds to check, so a program on the list can be gone by now. Then it holds nothing.
            var locks = new List<FileLock>();
            foreach (var p in processes.Take((int)count))
                if (NameOf(p.Process.Pid) is { } name)
                    locks.Add(new FileLock(p.AppName is { Length: > 0 } app ? app : name, name, p.Process.Pid,
                        p.Process.Pid == Environment.ProcessId ? Self : Kind(p.Type), p.ServiceName is { Length: > 0 } service ? service : null));
            return locks;
        }
        finally
        {
            _ = RmEndSession(session);
        }

        List<FileLock>? Failed(int code)
        {
            notes.Add($"Windows couldn't say who has it open ({new System.ComponentModel.Win32Exception(code).Message.TrimEnd('.')}).{(Elevation.IsElevated() ? "" : " Administrator rights may help.")}");
            return null;
        }
    }

    private static string Kind(int type) => type switch
    {
        1 or 2 => "app",
        3 => "service",
        4 => "File Explorer",
        5 => "console program",
        1000 => "critical Windows process",
        _ => "background program",
    };

    private static string? NameOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
