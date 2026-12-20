using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record StartupItem(string Name, string? Command, string Location, bool Enabled)
{
    /// <summary>The command names a full path to a program that no longer exists (it was uninstalled or moved).</summary>
    public bool ProgramMissing { get; init; }
}

public sealed record StartupTask(string Path, string Trigger, bool Enabled, string? Command)
{
    public bool ProgramMissing { get; init; }
}

public sealed record StartupReport
{
    public int EnabledCount { get; init; }
    public List<StartupItem> Items { get; init; } = [];
    public List<StartupTask> ScheduledTasks { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public static class StartupCollector
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOncePath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    private const int TriggerBoot = 8;
    private const int TriggerLogon = 9;
    private const int ActionExec = 0;

    public static StartupReport Collect()
    {
        var notes = new List<string>();
        var items = new List<StartupItem>();

        ReadRunKey(RegistryHive.CurrentUser, RegistryView.Registry64, RunPath, "Run");
        ReadRunKey(RegistryHive.CurrentUser, RegistryView.Registry64, RunOncePath, null);
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, RunPath, "Run");
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry32, RunPath, "Run32");
        ReadRunKey(RegistryHive.LocalMachine, RegistryView.Registry64, RunOncePath, null);
        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), RegistryHive.CurrentUser, "Startup folder (user)");
        ReadStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), RegistryHive.LocalMachine, "Startup folder (all users)");

        ReadStoreStartupTasks();
        var tasks = ReadScheduledTasks(notes);
        notes.Add("Scheduled tasks under \\Microsoft\\Windows\\ are Windows' own and are not listed.");

        items = [.. items.Select(item => item.Location == "Store app startup task" ? item : item with { ProgramMissing = IsMissing(item.Command) })];
        tasks = [.. tasks.Select(task => task with { ProgramMissing = IsMissing(task.Command) })];

        return new StartupReport
        {
            EnabledCount = items.Count(item => item.Enabled) + tasks.Count(task => task.Enabled),
            Items = items,
            ScheduledTasks = tasks,
            Findings = Findings(items, tasks),
            Notes = notes,
        };

        void ReadRunKey(RegistryHive hive, RegistryView view, string path, string? approvedSubkey)
        {
            using var key = Reg.Open(hive, path, view);
            if (key is null)
                return;

            var location = $"{(hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM")}\\{path}{(view == RegistryView.Registry32 ? " (32-bit)" : "")}";
            foreach (var name in key.GetValueNames().Where(n => n.Length > 0))
            {
                var enabled = approvedSubkey is null || IsApproved(hive, approvedSubkey, name);
                items.Add(new StartupItem(name, key.GetValue(name)?.ToString(), location, enabled));
            }
        }

        // Store apps' own startup tasks (Settings, Apps, Startup lists them with the rest).
        void ReadStoreStartupTasks()
        {
            foreach (var package in StorePackages.Read(notes).Where(p => p.StartupTasks.Count > 0))
            {
                foreach (var task in package.StartupTasks)
                {
                    var (enabled, why) = StorePackages.StartupState(package.FamilyName, task);
                    items.Add(new StartupItem(package.DisplayName, $"Store app {package.Name}, startup task {task.TaskId} ({why})", "Store app startup task", enabled));
                }
            }
        }

        void ReadStartupFolder(string folder, RegistryHive hive, string location)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return;

            foreach (var file in Directory.EnumerateFiles(folder).Where(f => !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            {
                var name = Path.GetFileName(file);
                items.Add(new StartupItem(name, ShortcutTarget(file) ?? CommandLine(file, null), location, IsApproved(hive, "StartupFolder", name)));
            }
        }
    }

    internal static List<string> Findings(IEnumerable<StartupItem> items, IEnumerable<StartupTask> tasks)
    {
        var findings = new List<string>();
        // Windows removes a RunOnce entry by itself when it runs it.
        foreach (var item in items.Where(i => i.ProgramMissing && i.Enabled && !i.Location.Contains(@"\RunOnce", StringComparison.OrdinalIgnoreCase)))
        {
            var action = item.Location.StartsWith("HKCU", StringComparison.Ordinal) || item.Location.Contains("(user)", StringComparison.Ordinal)
                ? "startup.user-item.disable" : "startup.machine-item.disable";
            findings.Add($"Startup entry '{item.Name}' ({item.Location}) starts a program that no longer exists, usually left by an uninstalled app. It does nothing but can show an error at sign-in: turn it off with {action}.");
        }

        foreach (var task in tasks.Where(t => t.ProgramMissing && t.Enabled))
            findings.Add($"Scheduled task '{task.Path}' runs {task.Trigger} a program that no longer exists, usually left by an uninstalled app. Turn it off in Task Scheduler.");
        return findings;
    }

    /// <summary>
    /// True only when the program is genuinely not there: "access denied" or any other doubt counts as present,
    /// because the finding suggests turning the entry off. A 32-bit program's System32 is SysWOW64 (and Sysnative
    /// the real System32), so a path there counts as missing only when it's in none of them.
    /// </summary>
    internal static bool IsMissing(string? command, Func<string, bool?>? exists = null)
    {
        exists ??= Exists;
        var readings = Readings(command);
        return readings.Count > 0 && readings.TrueForAll(Path.IsPathFullyQualified)
            && !Directory.Exists(Expand(command).Trim('"')) // an entry can open a folder
            && readings.SelectMany(Candidates).All(candidate => exists(candidate) == false);
    }

    private static IEnumerable<string> Candidates(string path)
    {
        yield return path;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var folder in new[] { "System32", "Sysnative" })
        {
            var prefix = Path.Combine(windows, folder) + Path.DirectorySeparatorChar;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = path[prefix.Length..];
                yield return Path.Combine(windows, "SysWOW64", rest);
                yield return Path.Combine(windows, "System32", rest);
            }
        }
    }

    /// <summary>True when found, false when Windows says it isn't there, null when it can't tell (access denied, a drive or network path that isn't there now).</summary>
    internal static bool? Exists(string path)
    {
        try
        {
            return !File.GetAttributes(path).HasFlag(FileAttributes.Directory);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A drive that isn't there now says nothing: it may be unplugged or locked, or a network drive that an
            // elevated terminal doesn't have.
            return Directory.Exists(Path.GetPathRoot(path)) ? false : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Expand(string? command) => Environment.ExpandEnvironmentVariables(command?.Trim() ?? "");

    /// <summary>
    /// Every program Windows could start for a command, in its order. That's the quoted part, or for an unquoted line
    /// each longer part up to a space ("C:\Program", then "C:\Program Files\Tool"), also with .exe when it has no extension.
    /// </summary>
    internal static List<string> Readings(string? command)
    {
        var text = Expand(command);
        var readings = new List<string>();
        if (text.StartsWith('"'))
        {
            Add(text[1..].Split('"')[0]);
            return readings;
        }

        for (var end = 0; end < text.Length;)
        {
            end = text.IndexOf(' ', end + 1);
            if (end < 0)
                end = text.Length;
            var part = text[..end];
            // From a quote, a second colon or the like on, it's arguments: no path holds those.
            if (part.Length > 2 && part.AsSpan(2).IndexOfAny("\"<>|?*:") >= 0)
                break;
            Add(part.TrimEnd());
            if (part.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                break;
        }

        return readings;

        void Add(string program)
        {
            if (program.Length == 0)
                return;
            readings.Add(program);
            if (!Path.HasExtension(program))
                readings.Add(program + ".exe");
        }
    }

    /// <summary>A command line with the program quoted, so that a path with spaces stays whole.</summary>
    internal static string? CommandLine(string? program, string? arguments)
    {
        var path = program?.Trim();
        if (string.IsNullOrEmpty(path))
            return null;
        return $"{(path.StartsWith('"') ? path : $"\"{path}\"")} {arguments}".Trim();
    }

    /// <summary>
    /// Task Manager records disabled startup entries under StartupApproved. The first byte of the value is
    /// even when the entry is enabled and odd when it is disabled. A missing value means enabled.
    /// </summary>
    internal static bool IsApprovedValue(object? value) => value is not byte[] { Length: > 0 } data || (data[0] & 1) == 0;

    private static bool IsApproved(RegistryHive hive, string subkey, string name) =>
        IsApprovedValue(Reg.Get(hive, $@"{ApprovedPath}\{subkey}", name));

    private static string? ShortcutTarget(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            return Com.RunSta<string?>(() =>
            {
                dynamic? shell = Com.Create("WScript.Shell");
                if (shell is null)
                    return null;
                dynamic shortcut = shell.CreateShortcut(path);
                string? target = shortcut.TargetPath;
                string? arguments = shortcut.Arguments;
                return CommandLine(target, arguments);
            });
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static List<StartupTask> ReadScheduledTasks(List<string> notes)
    {
        var tasks = new List<StartupTask>();
        try
        {
            dynamic? service = Com.Create("Schedule.Service");
            if (service is null)
            {
                notes.Add("Scheduled tasks: Task Scheduler is not available.");
                return tasks;
            }

            service.Connect();
            WalkFolder(service.GetFolder("\\"), tasks);
        }
        catch (COMException ex)
        {
            notes.Add($"Scheduled tasks: could not be read (0x{ex.HResult:X8}).");
        }

        return tasks;
    }

    internal static bool IsWindowsTaskFolder(string path) =>
        path.Equals(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase);

    private static void WalkFolder(dynamic folder, List<StartupTask> tasks)
    {
        // Windows' own tasks live under \Microsoft\Windows; other Microsoft products (Office, Visual Studio)
        // keep theirs elsewhere under \Microsoft and count like any other app's.
        string folderPath = folder.Path;
        if (IsWindowsTaskFolder(folderPath))
            return;

        try
        {
            dynamic registered = folder.GetTasks(1); // include hidden tasks
            int count = registered.Count;
            for (var i = 1; i <= count; i++)
            {
                dynamic task = registered[i];
                dynamic definition = task.Definition;
                string? trigger = StartupTrigger(definition.Triggers);
                if (trigger is null)
                    continue;

                string path = task.Path;
                bool enabled = task.Enabled;
                string? command = FirstCommand(definition.Actions);
                tasks.Add(new StartupTask(path, trigger, enabled, command));
            }

            dynamic subfolders = folder.GetFolders(0);
            int folderCount = subfolders.Count;
            for (var i = 1; i <= folderCount; i++)
                WalkFolder(subfolders[i], tasks);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            // Folders we may not read are skipped.
        }
    }

    private static string? StartupTrigger(dynamic triggers)
    {
        int count = triggers.Count;
        for (var i = 1; i <= count; i++)
        {
            int type = triggers[i].Type;
            if (type == TriggerBoot)
                return "at boot";
            if (type == TriggerLogon)
                return "at logon";
        }

        return null;
    }

    private static string? FirstCommand(dynamic actions)
    {
        int count = actions.Count;
        for (var i = 1; i <= count; i++)
        {
            dynamic action = actions[i];
            if ((int)action.Type != ActionExec)
                continue;

            string? path = action.Path;
            string? arguments = action.Arguments;
            return CommandLine(path, arguments);
        }

        return null;
    }
}
