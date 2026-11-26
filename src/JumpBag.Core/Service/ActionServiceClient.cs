using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace JumpBag.Core.Service;

/// <summary>jumpbag.exe's side of the pipe to the JumpBag service.</summary>
public static class ActionServiceClient
{
    /// <summary>
    /// Sends one request and waits for the answer (which may take as long as the change and its approval).
    /// Null when nothing answered: the service isn't running or is busy, or whatever answers isn't a
    /// service (session 0); a program the user runs could otherwise create the pipe first and pose as it.
    /// </summary>
    public static ServiceResponse? Send(ServiceRequest request, int connectMs = 5000)
    {
        // Identification lets the service read who is asking, but not act as them.
        using var pipe = new NamedPipeClientStream(".", ActionDispatcher.PipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect(connectMs);
            if (ServiceNative.ServerSession(pipe) != 0)
                return null;

            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            writer.WriteLine(JsonSerializer.Serialize(request, ActionDispatcher.Json));
            var line = reader.ReadLine();
            return line is null ? null : JsonSerializer.Deserialize<ServiceResponse>(line, ActionDispatcher.Json);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the JumpBag service is registered. Once it is, approvals come only from its dialog: if it
    /// doesn't answer, jumpbag.exe refuses rather than falling back to --yes, so tying up the pipe can't
    /// switch approval back to the model's terminal.
    /// </summary>
    public static bool IsInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Watcher.WatcherScan.ServiceName}");
        return key is not null;
    }

    /// <summary>The service's processes run in session 0; a terminal never does.</summary>
    public static bool InServiceSession()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.SessionId == 0;
    }
}
