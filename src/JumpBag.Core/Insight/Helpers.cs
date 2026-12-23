using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

// Everything in JumpBag.Core.Insight is read-only: it queries WMI, the registry, event logs,
// the file system and process lists, and never writes to any of them.

internal static class Wmi
{
    public const string Cimv2 = @"root\cimv2";
    public const string Storage = @"root\Microsoft\Windows\Storage";
    public const string Defender = @"root\Microsoft\Windows\Defender";
    public const string SecurityCenter = @"root\SecurityCenter2";
    public const string Wmi32 = @"root\wmi";
    public const string Tpm = @"root\cimv2\Security\MicrosoftTpm";

    public static List<ManagementBaseObject> Query(string scope, string wql, ICollection<string> notes, string what)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, wql);
            return searcher.Get().Cast<ManagementBaseObject>().ToList();
        }
        // The shadow copy classes don't say "access denied" to a normal user: their provider just fails to start.
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AccessDenied || ex.ErrorCode == ManagementStatus.InitializationFailure && !Elevation.IsElevated())
        {
            notes.Add($"{what}: needs administrator rights.");
        }
        catch (UnauthorizedAccessException)
        {
            notes.Add($"{what}: needs administrator rights.");
        }
        catch (ManagementException ex)
        {
            notes.Add($"{what}: not available on this PC ({ex.ErrorCode}).");
        }
        catch (COMException ex)
        {
            notes.Add($"{what}: not available on this PC (0x{ex.HResult:X8}).");
        }

        return [];
    }

    public static object? Value(ManagementBaseObject obj, string name)
    {
        try
        {
            return obj[name];
        }
        catch (ManagementException)
        {
            return null;
        }
    }

    public static string? Str(ManagementBaseObject obj, string name) =>
        Value(obj, name)?.ToString()?.Trim() is { Length: > 0 } text ? text : null;

    public static long? Long(ManagementBaseObject obj, string name)
    {
        try
        {
            return Value(obj, name) switch
            {
                null => null,
                string text => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
                IConvertible number => Convert.ToInt64(number, CultureInfo.InvariantCulture),
                _ => null,
            };
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    public static int? Int(ManagementBaseObject obj, string name) => Long(obj, name) is { } value ? (int)value : null;

    public static bool? Bool(ManagementBaseObject obj, string name) => Value(obj, name) is bool value ? value : null;

    public static DateTime? Date(ManagementBaseObject obj, string name)
    {
        if (Str(obj, name) is not { } text)
            return null;

        try
        {
            return ManagementDateTimeConverter.ToDateTime(text);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string Dmtf(DateTime time) => ManagementDateTimeConverter.ToDmtfDateTime(time);
}

internal static class Reg
{
    public static object? Get(RegistryHive hive, string path, string name, RegistryView view = RegistryView.Registry64)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(path, writable: false);
            return key?.GetValue(name);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    public static int? Int(RegistryHive hive, string path, string name) => Get(hive, path, name) is int value ? value : null;

    public static string? Str(RegistryHive hive, string path, string name) => Get(hive, path, name) as string;

    /// <summary>Opens a key read-only, or returns null if it is missing or not readable.</summary>
    public static RegistryKey? Open(RegistryHive hive, string path, RegistryView view = RegistryView.Registry64)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            return root.OpenSubKey(path, writable: false);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}

internal static class Bytes
{
    public static string Format(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }

    public static double Gb(long bytes) => Math.Round(bytes / 1024d / 1024 / 1024, 1);
}

internal static class Com
{
    /// <summary>Runs a COM call on a single-threaded apartment thread, which some shell objects require.</summary>
    public static T? RunSta<T>(Func<T?> work)
    {
        T? result = default;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(15));
        if (error is not null)
            throw new COMException(error.Message, error);
        return result;
    }

    public static object? Create(string progId) =>
        Type.GetTypeFromProgID(progId) is { } type ? Activator.CreateInstance(type) : null;
}

public static class Elevation
{
    private const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>True when this process runs with full administrator rights.</summary>
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>True when the user belongs to Administrators, even if this process is not elevated.</summary>
    public static bool UserIsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.Claims.Any(claim => claim.Value == AdministratorsSid);
    }

    public const string AdminHint = "Some details need administrator rights: start a session ('jumpbag session start', one UAC prompt) and run this again, or use an elevated terminal.";

    /// <summary>How to get administrator rights for a change.</summary>
    public const string HowTo = "Start a session first ('jumpbag session start', one UAC prompt), or use an elevated terminal.";

    /// <summary>
    /// The account signed in to this process's Windows session, as DOMAIN\user; null when it can't be read.
    /// On a standard account, "Run as administrator" asks for an administrator's password and the elevated
    /// process runs as that administrator, so this differs from the process's own account.
    /// </summary>
    public static string? SessionUser()
    {
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        var user = SessionText(session, WtsUserName);
        var domain = SessionText(session, WtsDomainName);
        return string.IsNullOrEmpty(user) ? null : string.IsNullOrEmpty(domain) ? user : $@"{domain}\{user}";
    }

    /// <summary>True when this process runs as someone other than the person signed in to its session.</summary>
    public static bool RunsAsAnotherAccount()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return SessionUser() is { } person && !string.Equals(person, identity.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>How the person is connected to this process's Windows session: 0 at the PC itself, 2 over Remote Desktop, -1 when it can't be read.</summary>
    public static int SessionProtocolType() =>
        SessionInfo(System.Diagnostics.Process.GetCurrentProcess().SessionId, WtsClientProtocolType, buffer => (int)(ushort)System.Runtime.InteropServices.Marshal.ReadInt16(buffer), -1);

    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;
    private const int WtsClientProtocolType = 16;

    private static string? SessionText(int session, int infoClass) =>
        SessionInfo<string?>(session, infoClass, System.Runtime.InteropServices.Marshal.PtrToStringUni, null);

    private static T SessionInfo<T>(int session, int infoClass, Func<IntPtr, T> read, T unknown)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, infoClass, out var buffer, out _))
            return unknown;
        try
        {
            return read(buffer);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [System.Runtime.InteropServices.DllImport("wtsapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

    [System.Runtime.InteropServices.DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}

/// <summary>Hardware addresses as people and Windows write them: AA-BB-CC-DD-EE-FF.</summary>
public static class HardwareAddress
{
    /// <summary>The address, or null when there is none (all zeros, or not 6 or 8 bytes).</summary>
    public static string? Format(System.Net.NetworkInformation.PhysicalAddress? address) => address is null ? null : Format(address.GetAddressBytes());

    public static string? Format(byte[]? bytes) =>
        bytes is { Length: 6 or 8 } && bytes.Any(b => b != 0)
            ? string.Join('-', bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)))
            : null;

    /// <summary>An address written without separators, as WMI gives it ("00005E005301").</summary>
    public static string? Parse(string? text) =>
        System.Net.NetworkInformation.PhysicalAddress.TryParse(text, out var address) ? Format(address) : null;

    /// <summary>A 48-bit address held in a number (Bluetooth APIs give it as a ulong).</summary>
    public static string? Format(ulong address) =>
        address == 0 ? null : Format(Enumerable.Range(0, 6).Select(i => (byte)(address >> (8 * (5 - i)))).ToArray());
}
