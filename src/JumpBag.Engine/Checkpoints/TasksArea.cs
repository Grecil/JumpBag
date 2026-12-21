using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using JumpBag.Core;
using JumpBag.Core.Insight;

namespace JumpBag.Engine.Checkpoints;

internal sealed record SavedTask(string Path, bool Enabled, string Xml);

/// <param name="OnlyOnOff">Rollback turns the task on or off and leaves its definition: its program updated that since.</param>
internal sealed record TaskChange(string Path, SavedTask? Old, SavedTask? New, bool OnlyOnOff = false);

/// <summary>The tasks saved, and what couldn't be read: nothing is known about that, so diff and rollback leave it out.</summary>
internal sealed class TaskSnapshot
{
    public List<SavedTask> Tasks { get; set; } = [];

    /// <summary>Folders, with everything below them. The root when Task Scheduler itself couldn't be read.</summary>
    public List<string> Unreadable { get; set; } = [];

    /// <summary>Single tasks, in folders that could be read.</summary>
    public List<string> UnreadableTasks { get; set; } = [];

    public bool Knows(string path) =>
        !Unreadable.Any(folder => TasksArea.Under(path, folder)) && !UnreadableTasks.Contains(path, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Scheduled tasks: whether each is on, and its definition. Debloat scripts turn off or delete telemetry tasks;
/// rollback turns them back on and re-creates them from the saved XML. Windows rewrites the definitions of its own
/// tasks (\Microsoft\Windows) during updates, so for those only on, off, added and removed count.
/// </summary>
internal sealed partial class TasksArea : ICheckpointArea
{
    public string Name => "tasks";

    private const string FileName = "tasks.json.gz";
    private const string Root = "\\";

    internal static string Normalize(string path) => Root + path.Trim().Replace('/', '\\').Trim('\\');

    /// <summary>Whether a task or folder is this one, or below it.</summary>
    internal static bool Under(string path, string folder) =>
        folder == Root || (path + Root).StartsWith(folder.TrimEnd('\\') + Root, StringComparison.OrdinalIgnoreCase);

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        var snapshot = Read(info.Tasks, notes);
        CheckpointStore.WriteGzip(Path.Combine(folder, FileName), snapshot);
        Describe(info, snapshot, notes);
    }

    internal static void Describe(CheckpointInfo info, TaskSnapshot snapshot, List<string> notes)
    {
        var unread = snapshot.Unreadable.Count(f => f != Root) + snapshot.UnreadableTasks.Count;
        if (unread > 0)
            notes.Add($"tasks: {unread} task(s) or task folder(s) couldn't be read{(info.Elevated ? "" : " without administrator rights")} and are left out.");
        if (info.Kind != CheckpointKinds.Capture)
            return;
        foreach (var path in info.Tasks.Select(Normalize).Where(p => snapshot.Knows(p) && !snapshot.Tasks.Any(t => Under(t.Path, p))))
        {
            notes.Add(info.Elevated
                ? $"tasks: {path} isn't there now. If it appears later, rollback removes it."
                : $"tasks: {path} isn't there now, or can't be seen without administrator rights. If it appears later, a rollback with those rights leaves it alone.");
        }
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        var old = CheckpointStore.ReadGzip<TaskSnapshot>(Path.Combine(folder, FileName));
        if (old is null)
            return [];
        return Compare(info, old, Read(info.Tasks, notes), Elevation.IsElevated(), notes, SystemCollector.WindowsBuild());
    }

    internal static List<Change> Compare(CheckpointInfo info, TaskSnapshot old, TaskSnapshot now, bool elevated, List<string> notes, string? windowsBuild = null)
    {
        // Windows always has tasks: an earlier JumpBag saved a Task Scheduler it couldn't read as having none.
        if (info.Tasks.Count == 0 && old.Tasks.Count == 0 && old.Unreadable.Count == 0)
            old.Unreadable.Add(Root);
        if (old.Unreadable.Contains(Root))
            notes.Add("tasks: Task Scheduler couldn't be read when this checkpoint was taken, so tasks are left out.");
        bool Known(SavedTask task) => old.Knows(task.Path) && now.Knows(task.Path);
        var changes = Compare(old.Tasks.Where(Known).ToList(), now.Tasks.Where(Known).ToList(), newBuild: TimeMachine.UpdatedSince(info, windowsBuild) is not null);

        // Task Scheduler doesn't say that it leaves out tasks this account may not see. So a task that only the reading
        // with administrator rights has may have been there all along, or be there still.
        var unsure = info.Elevated == elevated ? 0 : changes.RemoveAll(c => c.What == (elevated ? "added" : "removed"));
        if (unsure > 0)
        {
            notes.Add(elevated
                ? $"tasks: {unsure} task(s) that this checkpoint doesn't have are left out. It was taken without administrator rights, so they may have been there already."
                : $"tasks: {unsure} task(s) are left out. They can't be seen without administrator rights, so this can't tell whether they're still there.");
        }

        return changes;
    }

    /// <param name="newBuild">Windows was updated in between: that adds tasks of its own.</param>
    internal static List<Change> Compare(List<SavedTask> old, List<SavedTask> now, Func<string, bool>? fileExists = null, bool newBuild = false)
    {
        fileExists ??= path => StartupCollector.Exists(path) != false; // a drive that isn't there now says nothing
        old = old.Where(t => !IsNoise(t.Path)).ToList();
        now = now.Where(t => !IsNoise(t.Path)).ToList();
        var before = old.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        var after = now.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
        var changes = new List<Change>();
        var renamed = NamedForTheirVersion(old.Where(t => !after.ContainsKey(t.Path)), now.Where(t => !before.ContainsKey(t.Path)));
        foreach (var task in old.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!after.TryGetValue(task.Path, out var current))
            {
                if (renamed.Contains(task.Path))
                    continue;

                // A task set to delete itself once it expires went the way it was made to.
                if (task.Xml.Contains("<DeleteExpiredTaskAfter>", StringComparison.Ordinal) || OneRun(task.Path))
                    continue;
                changes.Add(Make("removed", task.Path, OnOff(task), null, new TaskChange(task.Path, task, null),
                    ProgramGone(task, fileExists) is { } gone ? $"its program ({gone}) is gone, so rollback leaves the task out" : null));
                continue;
            }

            var updated = UpdatedSince(task, current, fileExists);
            if (task.Enabled != current.Enabled)
                changes.Add(Make("changed", task.Path, OnOff(task), OnOff(current), new TaskChange(task.Path, task, current, OnlyOnOff: updated is not null)));
            else if (!IsWindows(task.Path) && Hash(task.Xml) != Hash(current.Xml))
                changes.Add(Make("changed", task.Path, "definition " + Hash(task.Xml)[..8], "definition " + Hash(current.Xml)[..8], new TaskChange(task.Path, task, current), updated));
        }

        foreach (var task in now.Where(t => !before.ContainsKey(t.Path) && !renamed.Contains(t.Path)).OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
            changes.Add(Make("added", task.Path, null, OnOff(task), new TaskChange(task.Path, null, task),
                newBuild && IsWindows(task.Path) ? "it is among Windows' own tasks, and Windows was updated since the checkpoint. Rollback leaves it there (delete it yourself if something else added it)" : null));
        return changes;
    }

    /// <summary>The first program a task runs that is named by its full path and isn't there. Null when there's none.</summary>
    private static string? ProgramGone(SavedTask task, Func<string, bool> fileExists) => Command().Matches(task.Xml)
        .Select(m => Environment.ExpandEnvironmentVariables(System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)).Trim().Trim('"'))
        .FirstOrDefault(command => StartupCollector.Readings(command) is { Count: > 0 } readings && readings.TrueForAll(path => DrivePath().IsMatch(path) && !fileExists(path)));

    /// <summary>What a task does, whatever version of its program does it.</summary>
    private static string Does(SavedTask task) => VersionInName().Replace(Actions().Match(task.Xml).Value, "*");

    /// <summary>Why the old definition stays away: the task's program updated itself since, and changed the task to match.</summary>
    private static string? UpdatedSince(SavedTask old, SavedTask now, Func<string, bool> fileExists)
    {
        if (ProgramGone(old, fileExists) is { } gone && ProgramGone(now, fileExists) is null)
            return $"the old definition runs {gone}, which is gone. Rollback leaves the new one";
        static string? Version(SavedTask task) => RegisteredVersion().Match(task.Xml) is { Success: true } match ? match.Groups[1].Value : null;
        return Version(old) is { } then && Version(now) is { } current && then != current && Does(old).Equals(Does(now), StringComparison.OrdinalIgnoreCase)
            ? $"its program updated the task since the checkpoint (version {then}, now {current}). Rollback leaves the new one"
            : null;
    }

    /// <summary>
    /// Tasks whose name holds their program's version: an update deletes one and adds the next, which runs the same
    /// program in its new folder. The paths on both sides that pair up.
    /// </summary>
    private static HashSet<string> NamedForTheirVersion(IEnumerable<SavedTask> removed, IEnumerable<SavedTask> added)
    {
        static string Bare(SavedTask task) => $"{VersionOrId().Replace(task.Path, "*")}\n{task.Enabled}\n{Does(task)}";
        var next = added.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase).GroupBy(Bare, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<string>(g.Select(t => t.Path)), StringComparer.OrdinalIgnoreCase);
        var paired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in removed.Where(t => VersionInName().IsMatch(t.Path)))
        {
            if (next.TryGetValue(Bare(task), out var again) && again.TryDequeue(out var path))
            {
                paired.Add(task.Path);
                paired.Add(path);
            }
        }

        return paired;
    }

    [GeneratedRegex(@"<Command>([^<]+)</Command>", RegexOptions.CultureInvariant)]
    private static partial Regex Command();

    [GeneratedRegex(@"<Actions\b.*</Actions>", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Actions();

    [GeneratedRegex(@"<RegistrationInfo>(?:(?!</RegistrationInfo>).)*<Version>([^<]+)</Version>", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex RegisteredVersion();

    [GeneratedRegex(@"^[A-Za-z]:\\", RegexOptions.CultureInvariant)]
    private static partial Regex DrivePath();

    [GeneratedRegex(@"[0-9]+(\.[0-9]+){2,3}", RegexOptions.CultureInvariant)]
    private static partial Regex VersionInName();

    [GeneratedRegex(@"[0-9]+(\.[0-9]+){2,3}|\{[0-9A-F-]{36}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionOrId();

    private static Change Make(string what, string path, string? before, string? after, TaskChange key, string? cantPutBack = null) => new()
    {
        Area = "tasks",
        Item = path,
        What = what,
        Before = before,
        After = after,
        CantPutBack = cantPutBack,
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
        // Windows Update turns these on while it has work left.
        @"\\Microsoft\\Windows\\UpdateOrchestrator\\Schedule (Wake To )?Work",
        // The tips Windows shows, each with tasks of its own.
        @"\\SoftLanding\\S-1-[0-9-]+\\.+",
        // JumpBag's own safety timers (boot trial, dead-man backstop, Defender pause restore).
        @"\\JumpBag\\.+",
    ];

    private static readonly Regex Noise = new(string.Join('|', NoisePatterns.Select(p => $"^(?:{p})$")),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsNoise(string path) => Noise.IsMatch(path);

    /// <summary>Tasks Windows registers for a single run and deletes itself (the registry's region update).</summary>
    private static bool OneRun(string path) => path.StartsWith(@"\Microsoft\Windows\Registry\rgnupdt-", StringComparison.OrdinalIgnoreCase);

    private static string OnOff(SavedTask task) => task.Enabled ? "on" : "off";

    private static bool IsWindows(string path) => path.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase);

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Whether a task the checkpoint doesn't have really wasn't there then. Compare leaves the others out already;
    /// rollback asks again, because deleting a task on a wrong guess is the worst it can do.
    /// </summary>
    internal static bool WasNotThere(CheckpointInfo info, TaskSnapshot? old, bool elevated, string path) =>
        old is not null && old.Knows(path) && (info.Elevated || !elevated);

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        var old = CheckpointStore.ReadGzip<TaskSnapshot>(Path.Combine(folder, FileName));
        foreach (var change in changes)
        {
            var task = (TaskChange)change.Key!;
            if (task.Old is null && !WasNotThere(info, old, Elevation.IsElevated(), task.Path))
            {
                log.Record(change, false, "the checkpoint can't tell whether this task was there, so it wasn't deleted");
                continue;
            }

            if (task.Old is null)
            {
                var (deleted, error) = ScheduledTasks.Delete(task.Path);
                log.Record(change, deleted, deleted ? "deleted" : $"Task Scheduler couldn't delete it: {error}");
            }
            else if (task.New is null || (!IsWindows(task.Path) && !task.OnlyOnOff && task.New.Xml != task.Old.Xml))
            {
                // Task Scheduler takes the saved definition as it is, with the account and logon type it names.
                var (logonType, user) = Principal(task.Old.Xml);
                var (registered, error) = ScheduledTasks.Register(task.Path, task.Old.Xml, logonType, user);
                if (!registered)
                {
                    log.Record(change, false, $"Task Scheduler couldn't re-create it from the saved definition: {error}");
                    continue;
                }

                var result = task.Old.Enabled ? null : Schtasks(["/change", "/tn", task.Path, "/disable"]);
                log.Record(change, result is null or { Succeeded: true }, result is null or { Succeeded: true }
                    ? "re-created from the saved definition"
                    : $"re-created from the saved definition, but schtasks couldn't turn it off: {Failure(result)}");
            }
            else
            {
                var result = Schtasks(["/change", "/tn", task.Path, task.Old.Enabled ? "/enable" : "/disable"]);
                log.Record(change, result is { Succeeded: true }, result is { Succeeded: true } ? (task.Old.Enabled ? "turned on" : "turned off") : $"schtasks failed: {Failure(result)}");
            }
        }
    }

    private static ProcessResult? Schtasks(string[] arguments) =>
        ProcessRunner.Run(RegistryArea.System32("schtasks.exe"), arguments, TimeSpan.FromSeconds(60));

    private static string Failure(ProcessResult? result) => result is null ? "it couldn't be started" : (result.Error + " " + result.Output).Trim();

    /// <summary>
    /// The logon type (TASK_LOGON_*) and account a saved task definition names, for registering it again. A task with no
    /// principal runs as whoever registers it, signed in.
    /// </summary>
    internal static (int LogonType, string? User) Principal(string xml)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement? principal;
        try
        {
            principal = XDocument.Parse(xml).Descendants(ns + "Principal").FirstOrDefault();
        }
        catch (System.Xml.XmlException)
        {
            principal = null; // Task Scheduler refuses it, and says why
        }

        if (principal?.Element(ns + "GroupId")?.Value.Trim() is { Length: > 0 } group)
            return (4, group);
        var user = principal?.Element(ns + "UserId")?.Value.Trim() is { Length: > 0 } id ? id : null;
        var logonType = principal?.Element(ns + "LogonType")?.Value.Trim() switch
        {
            "Password" => 1,
            "S4U" => 2,
            "InteractiveToken" => 3,
            "Group" => 4,
            "ServiceAccount" => 5,
            "InteractiveTokenOrPassword" => 6,
            // Windows writes no logon type for the service accounts.
            _ => user is not null && ServiceAccounts.Contains(user) ? 5 : 3,
        };
        return (logonType, user);
    }

    private static readonly HashSet<string> ServiceAccounts = new(StringComparer.OrdinalIgnoreCase)
    {
        "S-1-5-18", "S-1-5-19", "S-1-5-20", "SYSTEM", @"NT AUTHORITY\SYSTEM", "LOCAL SERVICE", @"NT AUTHORITY\LOCAL SERVICE", "NETWORK SERVICE", @"NT AUTHORITY\NETWORK SERVICE",
    };

    // ---- reading -------------------------------------------------------------------------------------------

    /// <summary>Every task, or those under the paths given. On a thread of its own, so a Task Scheduler that never answers doesn't hold up the rest.</summary>
    internal static TaskSnapshot Read(IReadOnlyCollection<string> only, List<string> notes)
    {
        var all = new TaskSnapshot();
        string? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                dynamic service = Com.Create("Schedule.Service") ?? throw new InvalidOperationException("it isn't registered");
                service.Connect();
                Walk((object)service.GetFolder(Root), all);
            }
            catch (Exception ex)
            {
                failed = EngineException.Describe(ex);
            }
        });
        // Not a single-threaded apartment (STA): .NET shares what it knows about a COM type with the whole process, and
        // drops it when an STA thread ends. That broke another reading of the tasks at the same moment.
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromMinutes(3)))
            failed = "it didn't answer within 3 minutes";

        if (failed is not null)
        {
            notes.Add($"tasks: Task Scheduler couldn't be read ({failed}), so tasks are left out.");
            return new TaskSnapshot { Unreadable = [Root] };
        }

        if (only.Count == 0)
            return all;
        var wanted = only.Select(Normalize).ToList();
        return new TaskSnapshot
        {
            Tasks = all.Tasks.Where(t => wanted.Any(w => Under(t.Path, w))).ToList(),
            Unreadable = all.Unreadable.Where(f => wanted.Any(w => Under(f, w) || Under(w, f))).ToList(),
            UnreadableTasks = all.UnreadableTasks.Where(t => wanted.Any(w => Under(t, w))).ToList(),
        };
    }

    /// <summary>
    /// A task whose name can be read and nothing else is listed as such. Anything worse makes its folder unreadable, and
    /// in the root folder the whole reading fails: then nothing is known about any task.
    /// </summary>
    internal static void Walk(object folderObject, TaskSnapshot snapshot)
    {
        dynamic folder = folderObject;
        string path = folder.Path;
        try
        {
            dynamic registered = folder.GetTasks(1); // hidden ones too
            int count = registered.Count;
            for (var i = 1; i <= count; i++)
            {
                string? name = null;
                try
                {
                    dynamic task = registered[i];
                    name = (string)task.Path;
                    snapshot.Tasks.Add(new SavedTask(name, (bool)task.Enabled, (string)task.Xml));
                }
                catch (Exception) when (name is not null)
                {
                    snapshot.UnreadableTasks.Add(name);
                }
            }

            dynamic subfolders = folder.GetFolders(0);
            int folders = subfolders.Count;
            for (var i = 1; i <= folders; i++)
                Walk((object)subfolders[i], snapshot);
        }
        catch (Exception) when (path != Root)
        {
            snapshot.Unreadable.Add(path);
        }
    }
}
