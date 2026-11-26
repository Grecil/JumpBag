using System.Runtime.InteropServices;

namespace JumpBag.Core.Peripherals;

/// <summary>
/// Radio on/off as Quick Settings shows it, from the WinRT Windows.Devices.Radios API, called through plain
/// COM so the project needn't target the Windows SDK projection (about 25 MB per install).
/// </summary>
internal static class RadioState
{
    // IRadioStatics, IAsyncInfo, IAsyncOperation<IVectorView<Radio>>, IVectorView<Radio>, IRadio vtable slots
    // (after IInspectable's six: QueryInterface, AddRef, Release, GetIids, GetRuntimeClassName, GetTrustLevel).
    private const int GetRadiosAsyncSlot = 6;
    private const int AsyncStatusSlot = 7;
    private const int GetResultsSlot = 8;
    private const int GetAtSlot = 6;
    private const int SizeSlot = 7;
    private const int StateSlot = 9;
    private const int KindSlot = 11;

    private static readonly Guid RadioStatics = new("5FB6A12E-67CB-46AE-AAE9-65919F86EFF4");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-C000-000000000046");

    /// <summary>The Bluetooth radio's state: "on", "off", "disabled", or null when Windows reports no Bluetooth radio.</summary>
    public static string? Bluetooth(ICollection<string> notes)
    {
        try
        {
            foreach (var (kind, state) in Radios())
            {
                if (kind == 3) // RadioKind.Bluetooth
                    return state switch { 1 => "on", 2 => "off", 3 => "disabled", _ => "unknown" };
            }

            return null;
        }
        catch (Exception ex) when (ex is COMException or EntryPointNotFoundException or DllNotFoundException or InvalidOperationException or TimeoutException)
        {
            notes.Add("Whether Bluetooth is on couldn't be read.");
            return null;
        }
    }

    private static List<(int Kind, int State)> Radios()
    {
        var result = new List<(int, int)>();
        var name = "Windows.Devices.Radios.Radio";
        Check(WindowsCreateString(name, name.Length, out var hstring));
        IntPtr statics = IntPtr.Zero, operation = IntPtr.Zero, info = IntPtr.Zero, vector = IntPtr.Zero;
        try
        {
            var iid = RadioStatics;
            Check(RoGetActivationFactory(hstring, ref iid, out statics));
            Check(Call<GetPtr>(statics, GetRadiosAsyncSlot)(statics, out operation));

            var asyncIid = AsyncInfo;
            Check(Marshal.QueryInterface(operation, in asyncIid, out info));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            int status;
            while (true)
            {
                Check(Call<GetInt>(info, AsyncStatusSlot)(info, out status));
                if (status != 0) // 0 Started, 1 Completed, 2 Canceled, 3 Error
                    break;
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException();
                Thread.Sleep(20);
            }

            if (status != 1)
                throw new InvalidOperationException($"GetRadiosAsync ended with status {status}.");

            Check(Call<GetPtr>(operation, GetResultsSlot)(operation, out vector));
            Check(Call<GetInt>(vector, SizeSlot)(vector, out var size));
            for (var i = 0; i < size; i++)
            {
                Check(Call<GetAt>(vector, GetAtSlot)(vector, i, out var radio));
                try
                {
                    Check(Call<GetInt>(radio, StateSlot)(radio, out var state));
                    Check(Call<GetInt>(radio, KindSlot)(radio, out var kind));
                    result.Add((kind, state));
                }
                finally
                {
                    Marshal.Release(radio);
                }
            }
        }
        finally
        {
            foreach (var p in new[] { vector, info, operation, statics })
            {
                if (p != IntPtr.Zero)
                    Marshal.Release(p);
            }

            WindowsDeleteString(hstring);
        }

        return result;
    }

    private static T Call<T>(IntPtr instance, int slot)
        where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(instance);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, slot * IntPtr.Size));
    }

    private static void Check(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPtr(IntPtr self, out IntPtr result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt(IntPtr self, out int result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAt(IntPtr self, int index, out IntPtr result);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
}
