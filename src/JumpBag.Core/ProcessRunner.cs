using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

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
    private const string NoDefaultCurrentDirectoryVar = "NoDefaultCurrentDirectoryInExePath";
    private static bool addedNoDefaultCurrentDirectory;

    /// <summary>
    /// Stops Windows from searching the current directory for bare executable names in this process, without
    /// changing the value a caller already chose. Pair with <see cref="StripAddedCurrentDirectoryFlag"/> so
    /// child processes don't inherit a flag JumpBag added.
    /// </summary>
    public static void DisableCurrentDirectorySearch()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(NoDefaultCurrentDirectoryVar)))
        {
            Environment.SetEnvironmentVariable(NoDefaultCurrentDirectoryVar, "1");
            addedNoDefaultCurrentDirectory = true;
        }
    }

    /// <summary>Removes <c>NoDefaultCurrentDirectoryInExePath</c> from a child's environment only when JumpBag added it.</summary>
    public static void StripAddedCurrentDirectoryFlag(ProcessStartInfo start)
    {
        if (addedNoDefaultCurrentDirectory)
            start.Environment.Remove(NoDefaultCurrentDirectoryVar);
    }

    /// <summary>For tests: resets or sets whether JumpBag added <c>NoDefaultCurrentDirectoryInExePath</c>.</summary>
    internal static void SetCurrentDirectoryFlagForTest(bool added) => addedNoDefaultCurrentDirectory = added;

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
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        StripAddedCurrentDirectoryFlag(start);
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
            var readOutput = new PipeReader(process.StandardOutput);
            var readError = new PipeReader(process.StandardError);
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

            // Output already read is kept, though anything written by a background child after 2 s is dropped.
            var (output, error) = Drain(readOutput, readError, 2000);
            return new ProcessResult(timedOut ? -1 : process.ExitCode, output, error, timedOut);
        }
    }

    /// <summary>
    /// Starts a Windows PowerShell script whose output keeps every letter: in the OEM code page, a name such as Łukasz
    /// loses some. Constrained Language Mode doesn't allow it, and the script then runs without it.
    /// </summary>
    public const string PowerShellUtf8 = "try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }; ";

    /// <summary>A program in System32, such as netsh.exe.</summary>
    public static ProcessResult? RunSystem(string program, IEnumerable<string> arguments, TimeSpan timeout, List<string>? notes = null) =>
        Run(Path.Combine(Environment.SystemDirectory, program), arguments, timeout, notes);

    /// <summary>
    /// The text a program wrote. Newer programs write UTF-8, and Windows' own tools the PC's old OEM code page. .NET
    /// decodes with the code page of this process's console, which is another one when an agent starts JumpBag.
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        return System.Text.Unicode.Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : Oem.GetString(bytes);
    }

    private static readonly Encoding Oem = CodePagesEncodingProvider.Instance.GetEncoding((int)GetOEMCP()) ?? Encoding.UTF8;

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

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

    private static readonly AsyncLocal<StrongBox<int>?> scopedLiveReaders = new();

    /// <summary>For tests: counts the reader threads started inside the returned scope that are still running.</summary>
    internal static IDisposable TrackLiveReaders(out Func<int> count)
    {
        var box = new StrongBox<int>();
        var previous = scopedLiveReaders.Value;
        scopedLiveReaders.Value = box;
        count = () => Volatile.Read(ref box.Value);
        return new ReaderScope(previous);
    }

    private sealed class ReaderScope(StrongBox<int>? previous) : IDisposable
    {
        public void Dispose() => scopedLiveReaders.Value = previous;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);

    /// <summary>
    /// Drains a redirected stream on its own thread instead of ReadToEndAsync: on Windows, redirected pipes
    /// wrap synchronous streams, so async reads queue onto the ThreadPool and miss the 2 s cutoff when the pool
    /// is busy. On deadline expiry, CancelIoEx unblocks any pending synchronous pipe read so neither thread nor handle leaks.
    /// </summary>
    private sealed class PipeReader
    {
        private readonly Stream reader;
        private readonly SafeFileHandle? handle;
        private readonly StrongBox<int>? scope;
        private readonly Thread thread;
        private readonly MemoryStream bytes = new();
        private readonly object gate = new();
        private volatile bool stop;

        public PipeReader(StreamReader reader)
        {
            this.reader = reader.BaseStream;
            handle = (reader.BaseStream as FileStream)?.SafeFileHandle;
            scope = scopedLiveReaders.Value;
            thread = new Thread(ReadAll) { IsBackground = true };
            if (scope is not null)
                Interlocked.Increment(ref scope.Value);
            try
            {
                thread.Start();
            }
            catch
            {
                DecrementLive();
                throw;
            }
        }

        public string Wait(int ms)
        {
            if (thread.Join(ms))
                return Snapshot();

            stop = true;
            for (var attempt = 0; attempt < 50; attempt++)
            {
                if (handle is { IsInvalid: false, IsClosed: false })
                {
                    try
                    {
                        CancelIoEx(handle, IntPtr.Zero);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                if (thread.Join(10))
                    break;
            }

            return Snapshot();
        }

        private string Snapshot()
        {
            lock (gate)
                return Decode(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
        }

        private void ReadAll()
        {
            var buffer = new byte[4096];
            try
            {
                while (!stop)
                {
                    var read = reader.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;
                    lock (gate)
                        bytes.Write(buffer, 0, read);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
            finally
            {
                try
                {
                    reader.Dispose();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
                finally
                {
                    DecrementLive();
                }
            }
        }

        private void DecrementLive()
        {
            if (scope is not null)
                Interlocked.Decrement(ref scope.Value);
        }
    }

    private static (string Output, string Error) Drain(PipeReader output, PipeReader error, int graceMs)
    {
        var deadline = Environment.TickCount64 + graceMs;
        int Remaining() => (int)Math.Max(0, deadline - Environment.TickCount64);
        return (output.Wait(Remaining()), error.Wait(Remaining()));
    }

    private static string Describe(TimeSpan timeout) =>
        timeout.TotalMinutes >= 1 ? $"{timeout.TotalMinutes:0} minutes" : $"{timeout.TotalSeconds:0} seconds";
}
