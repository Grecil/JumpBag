using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using JumpBag.Core;
using JumpBag.Core.Insight;

namespace JumpBag.Engine;

/// <summary>
/// Registers, deletes and lists scheduled tasks through Task Scheduler's own service (Schedule.Service), which takes the
/// task's XML as text: no file lies in TEMP between writing and reading it. JumpBag's SYSTEM tasks (the dead-man's
/// switch backstop and the boot trial) share one definition here.
/// </summary>
public static class ScheduledTasks
{
    private const int CreateOrUpdate = 6; // TASK_CREATE_OR_UPDATE
    public const int ServiceAccount = 5; // TASK_LOGON_SERVICE_ACCOUNT

    /// <summary>A path as one argument: the backslashes before the closing quote are doubled, or they would escape the quote.</summary>
    public static string Quoted(string path) => $"\"{SecurityElement.Escape(path)}{path[path.TrimEnd('\\').Length..]}\"";

    /// <summary>A trigger's start or end, in local time as Task Scheduler writes it.</summary>
    public static string FormatBoundary(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// A task (Task Scheduler XML, version 1.2) that runs <paramref name="exe"/> as SYSTEM. With
    /// <paramref name="expires"/>, Task Scheduler deletes the task once every trigger is past its own EndBoundary, which
    /// <paramref name="triggersXml"/> must carry.
    /// </summary>
    public static string BuildSystemTaskXml(string description, string triggersXml, string exe, string arguments, bool expires = false) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>{SecurityElement.Escape(description)}</Description>
          </RegistrationInfo>
          <Triggers>
        {triggersXml}
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>S-1-5-18</UserId>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <StartWhenAvailable>true</StartWhenAvailable>
            <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>{(expires ? "\n    <DeleteExpiredTaskAfter>PT0S</DeleteExpiredTaskAfter>" : "")}
            <Enabled>true</Enabled>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(exe)}</Command>
              <Arguments>{arguments}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    /// <summary>
    /// Registers the task, or replaces the one at that path, making the folders it needs. <paramref name="user"/> null
    /// means the account the XML names.
    /// </summary>
    public static (bool Ok, string Error) Register(string taskPath, string xml, int logonType, string? user = null) => Run(service =>
    {
        var (folderPath, leaf) = Split(taskPath);
        dynamic folder;
        try
        {
            folder = service.GetFolder(folderPath);
        }
        catch (Exception ex) when (Missing(ex))
        {
            // CreateFolder makes every folder of the path that isn't there.
            folder = service.GetFolder("\\").CreateFolder(folderPath.TrimStart('\\'), null);
        }

        folder.RegisterTask(leaf, xml, CreateOrUpdate, user, null, logonType, null);
    });

    /// <summary>Deletes the task. One that isn't there, or whose folder isn't, is deleted already.</summary>
    public static (bool Ok, string Error) Delete(string taskPath) => Run(service =>
    {
        var (folderPath, leaf) = Split(taskPath);
        try
        {
            service.GetFolder(folderPath).DeleteTask(leaf, 0);
        }
        catch (Exception ex) when (Missing(ex))
        {
        }
    });

    /// <summary>The full paths of the tasks in the folder (hidden ones too): none when it isn't there, null when Task Scheduler couldn't be read.</summary>
    public static IReadOnlyList<string>? List(string folderPath)
    {
        var paths = new List<string>();
        var (ok, _) = Run(service =>
        {
            dynamic tasks;
            try
            {
                tasks = service.GetFolder(folderPath).GetTasks(1);
            }
            catch (Exception ex) when (Missing(ex))
            {
                return;
            }

            int count = tasks.Count;
            for (var i = 1; i <= count; i++)
                paths.Add((string)tasks[i].Path);
        });
        return ok ? paths : null;
    }

    /// <summary>
    /// True when the folder is there. An account without admin rights can see the folder even when it can't see the
    /// SYSTEM tasks in it. False when it isn't there, or when Task Scheduler couldn't be read.
    /// </summary>
    public static bool FolderExists(string folderPath)
    {
        var exists = false;
        Run(service =>
        {
            try
            {
                service.GetFolder(folderPath);
                exists = true;
            }
            catch (Exception ex) when (Missing(ex))
            {
            }
        });
        return exists;
    }

    private static (string Folder, string Leaf) Split(string taskPath)
    {
        var path = "\\" + taskPath.Trim('\\');
        var last = path.LastIndexOf('\\');
        return (last == 0 ? "\\" : path[..last], path[(last + 1)..]);
    }

    /// <summary>File or path not found: the task or its folder isn't there.</summary>
    private static bool Missing(Exception ex) =>
        ex is FileNotFoundException or DirectoryNotFoundException || (uint)ex.HResult is 0x80070002 or 0x80070003;

    /// <summary>
    /// Runs the work on a thread of its own, so a Task Scheduler that never answers doesn't hold up the caller. Not a
    /// single-threaded apartment, for the reason TasksArea.Read gives. After 30 seconds the caller gets a failure, but
    /// the call isn't stopped: the task can still be registered or deleted afterwards. A dead-man task that lands late
    /// expires a day after it was due. A boot-trial task that lands late finds nothing to settle and deletes itself.
    /// </summary>
    private static (bool Ok, string Error) Run(Action<dynamic> work)
    {
        string? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                dynamic service = Com.Create("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler isn't registered");
                service.Connect();
                work(service);
            }
            catch (Exception ex)
            {
                failed = EngineException.Describe(ex);
            }
        });
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)))
            return (false, "Task Scheduler didn't answer within 30 seconds");
        return failed is null ? (true, "") : (false, failed);
    }
}
