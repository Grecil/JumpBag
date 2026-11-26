using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using JumpBag.Core.Safety;
using JumpBag.Core.Service;

namespace JumpBag.Service;

/// <summary>
/// The action half of the JumpBag service: takes changes that need administrator rights from jumpbag.exe
/// over a named pipe, asks the person at the caller's desktop to approve each one, then runs the
/// machine install's jumpbag.exe as SYSTEM. One change at a time; nothing runs while it waits.
/// </summary>
public sealed class ActionServer(ILogger<ActionServer> logger) : BackgroundService
{
    private const int Instances = 4;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The longest one change may run (DISM can take most of an hour); after it, it is stopped.</summary>
    private static readonly TimeSpan RunTimeout = TimeSpan.FromHours(2);
    private readonly SemaphoreSlim oneAtATime = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var dispatcher = new ActionDispatcher((session, title, text) => ServiceNative.Ask(session, title, text), RunCli);
        var listeners = Enumerable.Range(0, Instances).Select(_ => Listen(dispatcher, stoppingToken)).ToArray();
        await Task.WhenAll(listeners);
    }

    private async Task Listen(ActionDispatcher dispatcher, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = NamedPipeServerStreamAcl.Create(
                    ActionDispatcher.PipeName, PipeDirection.InOut, Instances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, Security());
                await pipe.WaitForConnectionAsync(stoppingToken);
                await Serve(pipe, dispatcher, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Action request failed: {Error}", ex.ToString());
                await Task.Delay(200, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task Serve(NamedPipeServerStream pipe, ActionDispatcher dispatcher, CancellationToken stoppingToken)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        // A caller gets a few seconds to send its request, so connecting and staying silent can't tie up
        // the pipe. Windows lets the service check who is asking only after it has read from the pipe.
        string? line;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            deadline.CancelAfter(ReadTimeout);
            try
            {
                line = await ReadLimited(reader, deadline.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }

        var caller = ServiceNative.Caller(pipe);
        ServiceResponse response;
        if (line is null || JsonSerializer.Deserialize<ServiceRequest>(line, ActionDispatcher.Json) is not { } request)
        {
            response = new ServiceResponse(1, "The request couldn't be read.");
        }
        else if (request.Verb == "ping")
        {
            response = dispatcher.Handle(request, caller);
        }
        else
        {
            await oneAtATime.WaitAsync(stoppingToken);
            try
            {
                logger.LogInformation("Request {Verb} {Target} from session {Session}.", request.Verb, request.Target, caller.SessionId);
                response = await Task.Run(() => dispatcher.Handle(request, caller), stoppingToken);
                logger.LogInformation("Request {Verb} {Target} finished with exit code {Exit}.", request.Verb, request.Target, response.Exit);
            }
            finally
            {
                oneAtATime.Release();
            }
        }

        await writer.WriteLineAsync(JsonSerializer.Serialize(response, ActionDispatcher.Json));
    }

    private static async Task<string?> ReadLimited(StreamReader reader, CancellationToken stoppingToken)
    {
        var buffer = new char[ActionDispatcher.MaxRequestBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(length, 1), stoppingToken);
            if (read == 0 || buffer[length] == '\n')
                break;
            length++;
        }

        return length == 0 || length == buffer.Length ? null : new string(buffer, 0, length).TrimEnd('\r');
    }

    /// <summary>
    /// Runs the machine install's jumpbag.exe as SYSTEM. It checks the trusted locations itself, but only a
    /// trusted jumpbag.exe can be relied on to do that, so its folder is checked here first.
    /// </summary>
    private static ServiceResponse RunCli(IReadOnlyList<string> arguments)
    {
        if (TrustedLocations.WhyNotAdminOnly(TrustedLocations.MachineCli) is { } why)
            return new ServiceResponse(1, $"The machine install of jumpbag.exe isn't safe to run: {why} Reinstall it: {TrustedLocations.InstallHint}.");

        var exe = Path.Combine(TrustedLocations.MachineCli, "jumpbag.exe");
        if (!File.Exists(exe))
            return new ServiceResponse(1, $"jumpbag.exe isn't installed for the service to use. To install it, {TrustedLocations.InstallHint}.");

        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = TrustedLocations.MachineCli,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        try
        {
            process.PriorityClass = ProcessPriorityClass.Normal; // the service itself runs below normal
        }
        catch (InvalidOperationException)
        {
            // It already finished.
        }

        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(RunTimeout))
        {
            // A hung tool (dism, pnputil) mustn't hold the service forever. The journal keeps the change
            // open, so the next 'jumpbag journal' reports it as interrupted, to undo or keep.
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            return new ServiceResponse(1, $"{(output.Result + error.Result).TrimEnd()}\nStopped after {RunTimeout.TotalHours:0} hours without finishing. Check 'jumpbag journal' for an interrupted change.");
        }

        process.WaitForExit(); // let the output readers finish
        var text = (output.Result + error.Result).TrimEnd();
        return new ServiceResponse(process.ExitCode, text);
    }

    /// <summary>SYSTEM and administrators own the pipe; signed-in people may connect, but not create another instance.</summary>
    private static PipeSecurity Security()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    public override void Dispose()
    {
        oneAtATime.Dispose();
        base.Dispose();
    }
}
