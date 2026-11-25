using System.Diagnostics;
using System.Globalization;
using System.Security;

namespace Agent.Engine;

/// <summary>
/// A one-off scheduled task, running as SYSTEM, that finishes a dead-man check if agent.exe dies during the
/// window: "agent journal settle &lt;id&gt;" a minute after the window ends, and again two minutes after boot in
/// case the PC restarted. The engine deletes it once it has decided itself; settle deletes it after running.
/// Only armed for an agent.exe in an admin-only location, because a SYSTEM task must never run a program a
/// normal account could change.
/// </summary>
public static class DeadmanBackstop
{
    public const string Folder = @"\Agent";

    public static string TaskName(string entryId) => $@"{Folder}\deadman-{entryId}";

    /// <summary>The task definition (Task Scheduler XML, version 1.2).</summary>
    internal static string TaskXml(string entryId, DateTime runAt, string exe, string journal, string packs) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>Agent dead-man's switch for change {SecurityElement.Escape(entryId)}: if agent.exe stopped before finishing its check, this finishes it and reverts the change when the check fails.</Description>
          </RegistrationInfo>
          <Triggers>
            <TimeTrigger>
              <StartBoundary>{runAt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)}</StartBoundary>
              <Enabled>true</Enabled>
            </TimeTrigger>
            <BootTrigger>
              <Delay>PT2M</Delay>
              <Enabled>true</Enabled>
            </BootTrigger>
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
            <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>
            <Enabled>true</Enabled>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(exe)}</Command>
              <Arguments>journal settle {SecurityElement.Escape(entryId)} --journal "{SecurityElement.Escape(journal)}" --packs "{SecurityElement.Escape(packs)}"</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    /// <summary>Registers the task; disposing the result deletes it. Null when it couldn't be registered.</summary>
    public static IDisposable? Arm(string entryId, TimeSpan window, string exe, string journal, string packs, Action<string>? warn = null)
    {
        var xmlPath = Path.Combine(Path.GetTempPath(), $"agent-deadman-{entryId}.xml");
        try
        {
            File.WriteAllText(xmlPath, TaskXml(entryId, DateTime.Now + window + TimeSpan.FromMinutes(1), exe, journal, packs), System.Text.Encoding.Unicode);
            if (Schtasks("/Create", "/TN", TaskName(entryId), "/XML", xmlPath, "/F") != 0)
            {
                warn?.Invoke("The dead-man's switch backstop task couldn't be registered; if agent.exe stops during the window, the change stays until undone.");
                return null;
            }

            return new Disarm(entryId);
        }
        finally
        {
            File.Delete(xmlPath);
        }
    }

    public static void Remove(string entryId) => Schtasks("/Delete", "/TN", TaskName(entryId), "/F");

    private sealed class Disarm(string entryId) : IDisposable
    {
        public void Dispose() => Remove(entryId);
    }

    private static int Schtasks(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
