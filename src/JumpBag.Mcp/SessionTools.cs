using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using JumpBag.Core;
using ModelContextProtocol.Server;

/// <summary>
/// The session and exec, for clients without a shell of their own (Claude Desktop). Each tool runs jumpbag.exe, so
/// the rules are the CLI's: one UAC prompt opens the session, hazards need approved = true after the person agreed,
/// and every command is journaled. These are the only tools that change anything.
/// </summary>
[McpServerToolType]
public static class SessionTools
{
    [McpServerTool(Name = "start_session", Title = "Start an administrator session (one UAC prompt)", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Opens a JumpBag session: Windows shows the user one UAC prompt, and after they accept, exec runs commands with administrator rights until the session ends (2 hours by default, at most 12). Tell the user a UAC prompt is coming before you call this; never try to answer it. The session takes a checkpoint first, so diff and rollback can show and put back what its commands change. Only this client and the commands it runs can use the session.")]
    public static string StartSession([Description("How long the session lasts, in minutes. Default 120.")] int minutes = 120) =>
        Cli(["session", "start", "--for", $"{Math.Clamp(minutes, 1, 720)}m"], TimeSpan.FromMinutes(4));

    [McpServerTool(Name = "session_status", Title = "Administrator session status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Whether a JumpBag session is open, until when, and its checkpoint. Changes nothing.")]
    public static string SessionStatus() => Cli(["session", "status"], TimeSpan.FromSeconds(20));

    [McpServerTool(Name = "end_session", Title = "End the administrator session", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Ends the JumpBag session early: exec stops having administrator rights.")]
    public static string EndSession() => Cli(["session", "end"], TimeSpan.FromSeconds(20));

    [McpServerTool(Name = "exec", Title = "Run a command with administrator rights", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Runs one program with administrator rights through the session (start_session first, unless this client runs elevated) and returns its output and exit code. For PowerShell use program powershell.exe with arguments [\"-NoProfile\", \"-Command\", \"<script>\"]. A command JumpBag recognises as a hazard (boot configuration, turning off Defender or the firewall, wiping disks, Windows' own files) is refused with what can go wrong and the way back: tell the user, and only after they agree call it again with approved = true. No input can be typed in; a command that waits for input gets end-of-input. Prefer a JumpBag action when one fits: those are undone with jumpbag undo, while what exec changes is put back with diff and rollback against a checkpoint. Every command is journaled.")]
    public static string Exec(
        [Description("The program, such as powershell.exe, reg.exe or sc.exe.")] string program,
        [Description("Its arguments, one per item.")] string[]? arguments = null,
        [Description("The folder to run it in. Default: the user's profile.")] string? directory = null,
        [Description("The user agreed to this command's hazards.")] bool approved = false,
        [Description("Stop it after this many seconds. Default 600.")] int timeoutSeconds = 600)
    {
        var command = new List<string> { "exec", "--timeout", Math.Clamp(timeoutSeconds, 1, 86400).ToString(System.Globalization.CultureInfo.InvariantCulture), "--cwd", directory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        if (approved)
            command.Add("--yes");
        command.Add("--");
        command.Add(program);
        command.AddRange(arguments ?? []);
        return Cli(command, TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 86400) + 30));
    }

    /// <summary>The CLI beside this server, or the installed one (JUMPBAG_CLI overrides both).</summary>
    private static string? FindCli()
    {
        if (Environment.GetEnvironmentVariable("JUMPBAG_CLI") is { Length: > 0 } custom && File.Exists(custom))
            return custom;
        var beside = Path.Combine(AppContext.BaseDirectory, "jumpbag.exe");
        if (File.Exists(beside))
            return beside;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "cli", "jumpbag.exe");
        return File.Exists(installed) ? installed : null;
    }

    private const int MaxOutput = 60_000;

    private static string Cli(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        if (FindCli() is not { } cli)
            return "jumpbag.exe wasn't found (install JumpBag with skill\\install.ps1, or set JUMPBAG_CLI). Nothing was run.";

        var start = new ProcessStartInfo(cli) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(timeout))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
            {
                // it exited just now
            }

            lock (output)
                output.AppendLine($"(stopped after {(int)timeout.TotalSeconds} s)");
        }

        ProcessRunner.DrainOutput(process, TimeSpan.FromSeconds(5));
        string text;
        lock (output)
            text = output.ToString();
        if (text.Length > MaxOutput)
            text = text[..(MaxOutput / 2)] + $"\n... {text.Length - MaxOutput:N0} characters left out ...\n" + text[^(MaxOutput / 2)..];
        var exit = process.HasExited ? $"(exit code {process.ExitCode})" : "(exit code unknown: it was still running)";
        return $"{text.TrimEnd()}\n{exit}";
    }
}
