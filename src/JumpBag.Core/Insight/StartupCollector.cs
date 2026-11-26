using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record StartupItem(string Name, string? Command, string Location, bool Enabled);

public sealed record StartupTask(string Path, string Trigger, bool Enabled, string? Command);

public sealed record StartupReport
{
    public int EnabledCount { get; init; }
    public List<StartupItem> Items { get; init; } = [];
    public List<StartupTask> ScheduledTasks { get; init; } = [];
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

        return new StartupReport
        {
            EnabledCount = items.Count(item => item.Enabled) + tasks.Count(task => task.Enabled),
            Items = items,
            ScheduledTasks = tasks,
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
                items.Add(new StartupItem(name, ShortcutTarget(file) ?? file, location, IsApproved(hive, "StartupFolder", name)));
            }
        }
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
                string target = shortcut.TargetPath;
                string arguments = shortcut.Arguments;
                return string.IsNullOrWhiteSpace(target) ? null : $"{target} {arguments}".Trim();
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

            string path = action.Path;
            string? arguments = action.Arguments;
            return $"{path} {arguments}".Trim();
        }

        return null;
    }
}
