using System.Diagnostics;
using System.Text;

namespace JumpBag.Core;

/// <summary>What a finished (or stopped) process wrote and how it ended.</summary>
public sealed record ProcessResult(int ExitCode, string Output, string Error, bool TimedOut)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

/// <summary>
/// Runs a program with a deadline. Both output streams are read at the same time, so a program that fills one
/// while the other is being read can't deadlock, and the wait really is bounded: on timeout the whole process
/// tree is killed and a note says so. Reading a stream to the end before waiting would block until the program
/// exits and make any timeout dead code.
/// </summary>
public static class ProcessRunner
{
    /// <summary>
    /// Under the dotnet host (dotnet run, dotnet jumpbag.dll), the program the host was given, which a process this one
    /// starts again needs too; null for an app such as jumpbag.exe. Built from the folder rather than
    /// Assembly.Location, which a single-file release doesn't have (and whose use fails the release build).
    /// </summary>
    public static string? HostedDll(string exe) =>
        Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        && System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name is { } name
            ? Path.Combine(AppContext.BaseDirectory, name + ".dll")
            : null;

    /// <summary>Null when the program couldn't be started (a note says why).</summary>
    public static ProcessResult? Run(
        string file,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        List<string>? notes = null,
        Encoding? outputEncoding = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? workingDirectory = null)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // closed below, so a program that prompts gets end-of-input, not a hang
        };
        if (outputEncoding is not null)
            start.StandardOutputEncoding = outputEncoding;
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (variable, value) in environment)
                start.Environment[variable] = value;

        var name = Path.GetFileName(file);
        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            notes?.Add($"Couldn't run {name} ({ex.Message}).");
            return null;
        }

        if (process is null)
        {
            notes?.Add($"Couldn't run {name}.");
            return null;
        }

        using (process)
        {
            process.StandardInput.Close();
            var readOutput = StartReader(process.StandardOutput);
            var readError = StartReader(process.StandardError);
            var timedOut = !process.WaitForExit(timeout);
            if (timedOut)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
                {
                    // it exited just now
                }

                process.WaitForExit(5000);
                notes?.Add($"{name} didn't finish within {Describe(timeout)} and was stopped.");
            }

            // shortcut: output is cut off if a background child keeps the pipe open past 2 s; read line by line if a collector needs it
            var (output, error) = Drain(readOutput, readError, 2000);
            return new ProcessResult(timedOut ? -1 : process.ExitCode, output, error, timedOut);
        }
    }

    /// <summary>A program in System32, such as netsh.exe.</summary>
    public static ProcessResult? RunSystem(string program, IEnumerable<string> arguments, TimeSpan timeout, List<string>? notes = null, Encoding? outputEncoding = null) =>
        Run(Path.Combine(Environment.SystemDirectory, program), arguments, timeout, notes, outputEncoding);

    /// <summary>
    /// For a process read with BeginOutputReadLine and BeginErrorReadLine: waits for it to exit and its output to
    /// end, but no longer than grace. False when the output is still open then, because a program it started holds it.
    /// </summary>
    public static bool DrainOutput(Process process, TimeSpan grace)
    {
        using var cancel = new CancellationTokenSource(grace);
        try
        {
            process.WaitForExitAsync(cancel.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Drains a redirected stream on its own thread instead of ReadToEndAsync: on Windows, redirected pipes
    /// wrap synchronous streams, so async reads queue onto the ThreadPool and miss the 2 s cutoff when the pool is busy.
    /// </summary>
    private static Func<int, string> StartReader(StreamReader reader)
    {
        var text = "";
        var thread = new Thread(() =>
        {
            try
            {
                text = reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return ms => thread.Join(ms) ? text : "";
    }

    private static (string Output, string Error) Drain(Func<int, string> readOutput, Func<int, string> readError, int graceMs)
    {
        var deadline = Environment.TickCount64 + graceMs;
        int Remaining() => (int)Math.Max(0, deadline - Environment.TickCount64);
        return (readOutput(Remaining()), readError(Remaining()));
    }

    private static string Describe(TimeSpan timeout) =>
        timeout.TotalMinutes >= 1 ? $"{timeout.TotalMinutes:0} minutes" : $"{timeout.TotalSeconds:0} seconds";
}
