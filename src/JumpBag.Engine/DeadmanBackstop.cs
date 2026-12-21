using System.Security;

namespace JumpBag.Engine;

/// <summary>
/// A one-off scheduled task, running as SYSTEM, that finishes a dead-man check if jumpbag.exe dies during the
/// window: "jumpbag journal settle &lt;id&gt;" a minute after the window ends, and again two minutes after boot in
/// case the PC restarted. The engine deletes it once it has decided itself; settle deletes it after running.
/// Only an elevated run arms it, and that run doesn't start when another account could change this copy of JumpBag,
/// its packs or its journal (ActionCommands.WhyNotRunElevated). A program that already runs as the user could still
/// change them: accepted risk 6 in docs/SAFETY.md.
/// </summary>
public static class DeadmanBackstop
{
    public const string Folder = @"\JumpBag";

    public static string TaskName(string entryId) => $@"{Folder}\deadman-{entryId}";

    /// <summary>
    /// The task definition. It expires a day after it was due, and Task Scheduler then deletes it: a task left by a
    /// jumpbag.exe that couldn't delete it doesn't stay for good.
    /// </summary>
    internal static string TaskXml(string entryId, DateTime runAt, string exe, string journal, string packs, string? dll = null)
    {
        var end = runAt.AddDays(1);
        var expires = $"<EndBoundary>{ScheduledTasks.FormatBoundary(end)}</EndBoundary>";
        return ScheduledTasks.BuildSystemTaskXml(
            $"JumpBag dead-man's switch for change {entryId}: if jumpbag.exe stopped before finishing its check, this finishes it and reverts the change when the check fails.",
            $"""
                <TimeTrigger>
                  <StartBoundary>{ScheduledTasks.FormatBoundary(runAt)}</StartBoundary>
                  {expires}
                  <Enabled>true</Enabled>
                </TimeTrigger>
                <BootTrigger>
                  <Delay>PT2M</Delay>
                  {expires}
                  <Enabled>true</Enabled>
                </BootTrigger>
            """,
            exe,
            $"{(dll is null ? "" : $"\"{SecurityElement.Escape(dll)}\" ")}journal settle {SecurityElement.Escape(entryId)} --journal {ScheduledTasks.Quoted(journal)} --packs {ScheduledTasks.Quoted(packs)}",
            end);
    }

    /// <summary>Registers the task; disposing the result deletes it. Null when it couldn't be registered.</summary>
    public static IDisposable? Arm(string entryId, TimeSpan window, string exe, string journal, string packs, Action<string>? warn = null, string? dll = null)
    {
        var xml = TaskXml(entryId, DateTime.Now + window + TimeSpan.FromMinutes(1), exe, journal, packs, dll);
        var (ok, error) = ScheduledTasks.Register(TaskName(entryId), xml, ScheduledTasks.ServiceAccount);
        if (!ok)
        {
            warn?.Invoke($"The dead-man's switch backstop task couldn't be registered ({error}); if jumpbag.exe stops during the window, the change stays until undone.");
            return null;
        }

        return new Disarm(entryId);
    }

    public static void Remove(string entryId) => ScheduledTasks.Delete(TaskName(entryId));

    private sealed class Disarm(string entryId) : IDisposable
    {
        public void Dispose() => Remove(entryId);
    }
}
