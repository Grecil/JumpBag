using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using JumpBag.Core;
using JumpBag.Core.Insight;

namespace JumpBag.Engine.Checkpoints;

internal sealed record SavedTask(string Path, bool Enabled, string Xml);

internal sealed record TaskChange(string Path, SavedTask? Old, SavedTask? New);

/// <summary>The tasks saved, and the folders that couldn't be read (left out of diff and rollback both times).</summary>
internal sealed class TaskSnapshot
{
    public List<SavedTask> Tasks { get; set; } = [];
    public List<string> Unreadable { get; set; } = [];
}

/// <summary>
/// Scheduled tasks: whether each is on, and its definition. Debloat scripts turn off or delete telemetry tasks;
/// rollback turns them back on and re-creates them from the saved XML. Windows rewrites the definitions of its own
/// tasks (\Microsoft\Windows) during updates, so for those only on, off, added and removed count.
/// </summary>
internal sealed class TasksArea : ICheckpointArea
{
    public string Name => "tasks";

    private const string FileName = "tasks.json.gz";

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        var tasks = Read(info.Tasks, notes, out var unreadable);
        if (unreadable.Count > 0)
            notes.Add($"tasks: {unreadable.Count} task folder(s) couldn't be read{(info.Elevated ? "" : " without administrator rights")} and are left out.");
        CheckpointStore.WriteGzip(Path.Combine(folder, FileName), new TaskSnapshot { Tasks = tasks, Unreadable = unreadable });
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        var old = CheckpointStore.ReadGzip<TaskSnapshot>(Path.Combine(folder, FileName));
        if (old is null)
            return [];
        var now = Read(info.Tasks, notes, out var unreadableNow);

        // A folder that couldn't be read then (or now) is left out: run elevated, a checkpoint taken without
        // administrator rights would otherwise see Windows' own tasks as added since, and rollback would delete them.
        var hidden = old.Unreadable.Concat(unreadableNow).ToList();
        if (!info.Elevated && Elevation.IsElevated())
        {
            hidden.Add(@"\Microsoft\");
            notes.Add(@"tasks: this checkpoint was taken without administrator rights, so Windows' own tasks (\Microsoft\) are left out.");
        }

        bool Visible(SavedTask task) => !hidden.Any(f => task.Path.StartsWith(f.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase));
        return Compare(old.Tasks.Where(Visible).ToList(), now.Where(Visible).ToList());
    }

    internal static List<Change> Compare(List<SavedTask> old, List<SavedTask> now)
    {
        old = old.Where(t => !IsNoise(t.Path)).ToList();
        now = now.Where(t => !IsNoise(t.Path)).ToList();
        var before = old.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        var after = now.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        var changes = new List<Change>();
        foreach (var task in old.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!after.TryGetValue(task.Path, out var current))
            {
                // A task set to delete itself once it expires went the way it was made to.
                if (task.Xml.Contains("<DeleteExpiredTaskAfter>", StringComparison.Ordinal) || OneRun(task.Path))
                    continue;
                changes.Add(Make("removed", task.Path, OnOff(task), null, new TaskChange(task.Path, task, null)));
                continue;
            }

            if (task.Enabled != current.Enabled)
                changes.Add(Make("changed", task.Path, OnOff(task), OnOff(current), new TaskChange(task.Path, task, current)));
            else if (!IsWindows(task.Path) && Hash(task.Xml) != Hash(current.Xml))
                changes.Add(Make("changed", task.Path, "definition " + Hash(task.Xml)[..8], "definition " + Hash(current.Xml)[..8], new TaskChange(task.Path, task, current)));
        }

        foreach (var task in now.Where(t => !before.ContainsKey(t.Path)).OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
            changes.Add(Make("added", task.Path, null, OnOff(task), new TaskChange(task.Path, null, task)));
        return changes;
    }

    private static Change Make(string what, string path, string? before, string? after, TaskChange key) => new()
    {
        Area = "tasks",
        Item = path,
        What = what,
        Before = before,
        After = after,
        NeedsAdmin = path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase),
        Key = key,
    };

    /// <summary>
    /// Windows' own tasks that it turns on and off by itself, and won't let anyone else turn back (access denied
    /// even elevated): left out, like the registry's noise.
    /// </summary>
    private static readonly string[] NoisePatterns =
    [
        @"\\Microsoft\\Windows\\WindowsAI\\ClickToDo\\ModelCachingIdle",
    ];

    private static readonly Regex Noise = new(string.Join('|', NoisePatterns.Select(p => $"^(?:{p})$")),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsNoise(string path) => Noise.IsMatch(path);

    /// <summary>Tasks Windows registers for a single run and deletes itself (the registry's region update).</summary>
    private static bool OneRun(string path) => path.StartsWith(@"\Microsoft\Windows\Registry\rgnupdt-", StringComparison.OrdinalIgnoreCase);

    private static string OnOff(SavedTask task) => task.Enabled ? "on" : "off";

    private static bool IsWindows(string path) => path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase);

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        foreach (var change in changes)
        {
            var task = (TaskChange)change.Key!;
            ProcessResult? result;
            string did;
            if (task.Old is null)
            {
                result = Schtasks(["/delete", "/tn", task.Path, "/f"]);
                did = "deleted";
            }
            else if (task.New is null || (!IsWindows(task.Path) && task.New.Xml != task.Old.Xml))
            {
                var xml = Path.Combine(Path.GetTempPath(), $"jumpbag-task-{Guid.NewGuid():N}.xml");
                File.WriteAllText(xml, task.Old.Xml, Encoding.Unicode);
                try
                {
                    result = Schtasks(["/create", "/tn", task.Path, "/xml", xml, "/f"]);
                }
                finally
                {
                    File.Delete(xml);
                }

                did = "re-created from the saved definition";
                if (result is { Succeeded: true } && !task.Old.Enabled)
                    result = Schtasks(["/change", "/tn", task.Path, "/disable"]);
            }
            else
            {
                result = Schtasks(["/change", "/tn", task.Path, task.Old.Enabled ? "/enable" : "/disable"]);
                did = task.Old.Enabled ? "turned on" : "turned off";
            }

            log.Record(change, result is { Succeeded: true }, result is { Succeeded: true } ? did : $"schtasks failed: {(result is null ? "it couldn't be started" : (result.Error + " " + result.Output).Trim())}");
        }
    }

    private static ProcessResult? Schtasks(string[] arguments) =>
        ProcessRunner.Run(RegistryArea.System32("schtasks.exe"), arguments, TimeSpan.FromSeconds(60));

    // ---- reading -------------------------------------------------------------------------------------------

    /// <summary>Every task, or those under the paths given. Runs on its own STA thread, as Task Scheduler's COM objects like.</summary>
    internal static List<SavedTask> Read(IReadOnlyCollection<string> only, List<string> notes, out List<string> unreadable)
    {
        var tasks = new List<SavedTask>();
        var skipped = new List<string>();
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                dynamic? service = Com.Create("Schedule.Service");
                if (service is null)
                    return;
                service.Connect();
                Walk((object)service.GetFolder("\\"), tasks, skipped);
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromMinutes(3)))
        {
            notes.Add("tasks: Task Scheduler didn't answer within 3 minutes; tasks are left out.");
            unreadable = [];
            return [];
        }

        if (error is not null)
            notes.Add($"tasks: Task Scheduler couldn't be read ({error.Message}).");
        unreadable = skipped;
        if (only.Count == 0)
            return tasks;
        only = only.Select(p => '\\' + p.Trim().TrimStart('\\')).ToList();
        return tasks.Where(t => only.Any(p => t.Path.Equals(p, StringComparison.OrdinalIgnoreCase) || t.Path.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    private static void Walk(object folderObject, List<SavedTask> tasks, List<string> unreadable)
    {
        dynamic folder = folderObject;
        try
        {
            dynamic registered = folder.GetTasks(1); // hidden ones too
            int count = registered.Count;
            for (var i = 1; i <= count; i++)
            {
                try
                {
                    dynamic task = registered[i];
                    tasks.Add(new SavedTask((string)task.Path, (bool)task.Enabled, (string)task.Xml));
                }
                catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
                {
                }
            }

            dynamic subfolders = folder.GetFolders(0);
            int folders = subfolders.Count;
            for (var i = 1; i <= folders; i++)
                Walk((object)subfolders[i], tasks, unreadable);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            string path;
            try
            {
                path = (string)folder.Path;
            }
            catch (Exception inner) when (inner is COMException or UnauthorizedAccessException)
            {
                path = "\\";
            }

            unreadable.Add(path);
        }
    }
}
