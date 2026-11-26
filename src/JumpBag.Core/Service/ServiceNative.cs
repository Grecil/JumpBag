using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace JumpBag.Core.Service;

/// <summary>
/// Windows calls the JumpBag service and jumpbag.exe use around the pipe: who is on the other end, and the
/// approval dialog. The dialog is WTSSendMessage: Windows itself draws it on the caller's desktop, as
/// SYSTEM, so programs running as the user (the model's terminal included) can't press its buttons.
/// </summary>
public static class ServiceNative
{
    /// <summary>Shows a Yes/No dialog in a session and waits for the answer. No is the default button.</summary>
    public static Approval Ask(int sessionId, string title, string text, int timeoutSeconds = 120)
    {
        const int MB_YESNO = 0x4, MB_ICONWARNING = 0x30, MB_DEFBUTTON2 = 0x100, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
        const int IDYES = 6, IDNO = 7, IDTIMEOUT = 32000;

        if (!WTSSendMessage(IntPtr.Zero, sessionId, title, title.Length * 2, text, text.Length * 2,
                MB_YESNO | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SETFOREGROUND | MB_TOPMOST, timeoutSeconds, out var response, bWait: true))
        {
            return Approval.Failed;
        }

        return response switch
        {
            IDYES => Approval.Yes,
            IDNO => Approval.No,
            IDTIMEOUT => Approval.TimedOut,
            _ => Approval.No,
        };
    }

    /// <summary>The session and administrator status of the process on the other end of a server pipe.</summary>
    public static ServiceCaller Caller(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        // Only the token is taken while acting as the caller. Anything more (.NET loading an assembly from
        // disk, say) would run with the caller's identification-only token, which can't open files.
        var token = IntPtr.Zero;
        var opened = false;
        pipe.RunAsClient(() => opened = OpenThreadToken(GetCurrentThread(), (int)TokenAccessLevels.Query, openAsSelf: true, out token));
        if (!opened)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            using var identity = new WindowsIdentity(token);
            return new ServiceCaller((int)session, IsAdministrator(identity));
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>
    /// Whether an account is an administrator. With UAC its normal token has the Administrators group
    /// switched off (a "limited" token linked to an elevated one), so that type counts as yes.
    /// </summary>
    public static bool IsAdministrator(WindowsIdentity identity)
    {
        const int TokenElevationType = 18, Full = 2, Limited = 3;
        var buffer = Marshal.AllocHGlobal(4);
        try
        {
            if (GetTokenInformation(identity.Token, TokenElevationType, buffer, 4, out _) && Marshal.ReadInt32(buffer) is Full or Limited)
                return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return new WindowsPrincipal(identity).IsInRole(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
    }

    /// <summary>
    /// The Windows session of the process serving a pipe; services run in session 0. Asked of the pipe
    /// itself: looking the server's process up instead needs access a normal account lacks to a SYSTEM process.
    /// </summary>
    public static int ServerSession(NamedPipeClientStream pipe) =>
        GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session) ? (int)session : -1;

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WTSSendMessageW")]
    private static extern bool WTSSendMessage(IntPtr hServer, int sessionId, string pTitle, int titleLength, string pMessage, int messageLength, int style, int timeout, out int pResponse, bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint sessionId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenThreadToken(IntPtr thread, int access, bool openAsSelf, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);
}
