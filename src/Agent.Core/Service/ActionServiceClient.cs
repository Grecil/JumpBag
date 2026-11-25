using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Agent.Core.Service;

/// <summary>agent.exe's side of the pipe to the agent service.</summary>
public static class ActionServiceClient
{
    /// <summary>
    /// Sends one request and waits for the answer (which may take as long as the change and its approval).
    /// Null when the service isn't running, or when whatever answers isn't a service (session 0):
    /// a program the user runs could otherwise create the pipe first and pose as it.
    /// </summary>
    public static ServiceResponse? Send(ServiceRequest request, int connectMs = 500)
    {
        // Identification lets the service read who is asking, but not act as them.
        using var pipe = new NamedPipeClientStream(".", ActionDispatcher.PipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect(connectMs);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (ServiceNative.ServerSession(pipe) != 0)
            return null;

        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        writer.WriteLine(JsonSerializer.Serialize(request, ActionDispatcher.Json));
        var line = reader.ReadLine();
        return line is null ? null : JsonSerializer.Deserialize<ServiceResponse>(line, ActionDispatcher.Json);
    }

    public static bool IsRunning() => Send(new ServiceRequest("ping"))?.Exit == 0;

    /// <summary>The service's processes run in session 0; a terminal never does.</summary>
    public static bool InServiceSession()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.SessionId == 0;
    }
}
