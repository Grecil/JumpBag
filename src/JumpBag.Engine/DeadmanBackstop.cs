using System.Diagnostics;
using System.Globalization;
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

    /// <summary>The task definition (Task Scheduler XML, version 1.2).</summary>
    internal static string TaskXml(string entryId, DateTime runAt, string exe, string journal, string packs, string? dll = null) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>JumpBag dead-man's switch for change {SecurityElement.Escape(entryId)}: if jumpbag.exe stopped before finishing its check, this finishes it and reverts the change when the check fails.</Description>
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
              <Arguments>{(dll is null ? "" : $"\"{SecurityElement.Escape(dll)}\" ")}journal settle {SecurityElement.Escape(entryId)} --journal {Quoted(journal)} --packs {Quoted(packs)}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    /// <summary>A path as one argument: the backslashes before the closing quote are doubled, or they would escape the quote.</summary>
    private static string Quoted(string path) => $"\"{SecurityElement.Escape(path)}{path[path.TrimEnd('\\').Length..]}\"";

    /// <summary>Registers the task; disposing the result deletes it. Null when it couldn't be registered.</summary>
    public static IDisposable? Arm(string entryId, TimeSpan window, string exe, string journal, string packs, Action<string>? warn = null, string? dll = null)
    {
        var xmlPath = Path.Combine(Path.GetTempPath(), $"agent-deadman-{entryId}.xml");
        try
        {
            File.WriteAllText(xmlPath, TaskXml(entryId, DateTime.Now + window + TimeSpan.FromMinutes(1), exe, journal, packs, dll), System.Text.Encoding.Unicode);
            if (Schtasks("/Create", "/TN", TaskName(entryId), "/XML", xmlPath, "/F") != 0)
            {
                warn?.Invoke("The dead-man's switch backstop task couldn't be registered; if jumpbag.exe stops during the window, the change stays until undone.");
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

    /// <summary>
    /// The entries whose backstop task is still registered: a change in its window, or one whose jumpbag.exe
    /// stopped and that the task will still finish. Null when the task list couldn't be read.
    /// </summary>
    public static IReadOnlyList<string>? Pending()
    {
        var result = JumpBag.Core.ProcessRunner.RunSystem("schtasks.exe", ["/Query", "/FO", "CSV", "/NH"], TimeSpan.FromSeconds(30));
        if (result is not { ExitCode: 0 })
            return null;
        var prefix = Folder + @"\deadman-";
        return [.. result.Output.Split('\n')
            .Select(line => line.Split(',')[0].Trim().Trim('"'))
            .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(name => name[prefix.Length..])
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private sealed class Disarm(string entryId) : IDisposable
    {
        public void Dispose() => Remove(entryId);
    }

    /// <summary>schtasks' exit code; -1 when it couldn't run or was stopped after 30 seconds, which callers treat as failure.</summary>
    private static int Schtasks(params string[] arguments) =>
        JumpBag.Core.ProcessRunner.RunSystem("schtasks.exe", arguments, TimeSpan.FromSeconds(30))?.ExitCode ?? -1;
}
