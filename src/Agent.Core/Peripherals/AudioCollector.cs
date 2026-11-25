using System.Runtime.InteropServices;

namespace Agent.Core.Peripherals;

/// <summary>A playback or recording device as Sound settings shows it. Defaults: "default" (most apps) and "communications" (calls).</summary>
public sealed record AudioDevice(string Name, string Direction, string State, bool Default, bool CommunicationsDefault)
{
    /// <summary>The shared-mode format Windows mixes to, such as "48000 Hz, 24-bit, 2 channels".</summary>
    public string? Format { get; init; }

    public int? SampleRate { get; init; }
    public int? Channels { get; init; }

    /// <summary>How it's connected: built-in, USB, HDMI or DisplayPort, Bluetooth stereo, Bluetooth hands-free, virtual.</summary>
    public string? Connection { get; init; }

    /// <summary>"Audio enhancements" turned off for this device (true), on (false), or not reported.</summary>
    public bool? EnhancementsOff { get; init; }
}

public sealed record AudioReport
{
    public List<AudioDevice> Playback { get; init; } = [];
    public List<AudioDevice> Recording { get; init; } = [];

    /// <summary>Privacy setting: "allowed", or "off for this user" / "off for the PC" (then no app can record).</summary>
    public string? MicrophoneAccess { get; init; }

    /// <summary>Apps recording from a microphone right now.</summary>
    public List<string> MicrophoneInUseBy { get; init; } = [];

    /// <summary>Accessibility "Mono audio": both ears get the same mix.</summary>
    public bool MonoAudio { get; init; }

    /// <summary>What Windows does to other sounds during a call: "mute", "reduce by 80%" (Windows' default), "reduce by 50%" or "do nothing".</summary>
    public string? CallDucking { get; init; }

    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Audio endpoints and the default devices, through the Windows audio endpoint API. Read-only.</summary>
public static class AudioCollector
{
    public static AudioReport Collect()
    {
        var notes = new List<string>();
        var playback = new List<AudioDevice>();
        var recording = new List<AudioDevice>();
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            try
            {
                playback = Devices(enumerator, Render);
                recording = Devices(enumerator, Capture);
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch (COMException ex)
        {
            notes.Add($"Audio devices could not be read (0x{ex.HResult:X8}); is the Windows Audio service running?");
        }

        var report = new AudioReport
        {
            Playback = playback,
            Recording = recording,
            MicrophoneAccess = MicrophoneAccess(),
            MicrophoneInUseBy = MicrophoneUsers(),
            MonoAudio = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Multimedia\Audio", "AccessibilityMonoMixState", 0) is 1,
            CallDucking = (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Multimedia\Audio", "UserDuckingPreference", null) as int?) switch
            {
                0 => "mute",
                2 => "reduce by 50%",
                3 => "do nothing",
                _ => "reduce by 80%",
            },
            Notes = notes,
        };
        return report with { Findings = Findings(report) };
    }

    /// <summary>The device-list findings, then format, Bluetooth, microphone and accessibility ones.</summary>
    internal static List<string> Findings(AudioReport r)
    {
        var findings = Findings(r.Playback, r.Recording);
        var playback = r.Playback.Where(d => d.State == "active").ToList();

        foreach (var device in playback.Where(d => (d.Default || d.CommunicationsDefault) && d.Connection == "Bluetooth hands-free"))
        {
            var stereo = playback.FirstOrDefault(d => d.Connection == "Bluetooth stereo");
            findings.Add($"{device.Name} is the {(device.Default ? "default" : "calls")} playback device, and it's the headset's hands-free mode: mono, muffled, phone-call quality. It switches to this whenever an app opens the headset's microphone. {(stereo is not null ? $"For music and games choose {stereo.Name} (its stereo mode) as the default, and use another microphone (the laptop's or a USB one) if sound must stay good during calls." : "Choose the headset's stereo device as the default for playback.")} Turning off \"Hands-free telephony\" in the headset's Services (Control Panel, Devices and Printers) keeps it in stereo, but its microphone then stops working.");
        }

        foreach (var device in playback.Where(d => d.Default && d.SampleRate is < 32000 && d.Connection != "Bluetooth hands-free"))
            findings.Add($"{device.Name} plays at {device.SampleRate} Hz, which sounds dull. Set 48000 Hz in Sound settings, the device's Properties, Output settings, Format.");

        if (r.MicrophoneAccess is { } access && access != "allowed")
            findings.Add($"Microphone access is {access} in privacy settings, so no app can record (calls hear nothing). Settings, Privacy & security, Microphone turns it back on.");
        if (r.MicrophoneInUseBy.Count > 0)
            findings.Add($"Recording from a microphone right now: {string.Join(", ", r.MicrophoneInUseBy)}. An app that holds the microphone can stop others from using it, and on a Bluetooth headset it forces hands-free mode.");
        if (r.MonoAudio)
            findings.Add("Mono audio is on (Settings, Accessibility, Audio): both ears get the same sound, so stereo music and positional game audio are lost.");
        if (r.CallDucking == "mute")
            findings.Add("Windows mutes all other sounds during calls (Sound control panel, Communications tab). \"Do nothing\" keeps music and games audible during voice chat.");
        return findings;
    }

    /// <summary>HKCU then HKLM CapabilityAccessManager consent for the microphone ("Deny" turns it off).</summary>
    private static string MicrophoneAccess()
    {
        const string Key = @"\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        if (Microsoft.Win32.Registry.GetValue("HKEY_LOCAL_MACHINE" + Key, "Value", null) as string == "Deny")
            return "off for the PC";
        return Microsoft.Win32.Registry.GetValue("HKEY_CURRENT_USER" + Key, "Value", null) as string == "Deny" ? "off for this user" : "allowed";
    }

    /// <summary>
    /// Apps using a microphone now: in CapabilityAccessManager's consent store, an app whose
    /// LastUsedTimeStart is set and LastUsedTimeStop is 0 is recording. Desktop apps sit under NonPackaged
    /// (their path with # for \); Store apps by package family name.
    /// </summary>
    private static List<string> MicrophoneUsers()
    {
        var users = new List<string>();
        using var store = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone");
        if (store is null)
            return users;

        void Check(Microsoft.Win32.RegistryKey parent, string subkey, bool desktop)
        {
            using var app = parent.OpenSubKey(subkey);
            if (app?.GetValue("LastUsedTimeStart") is long start && start > 0 && app.GetValue("LastUsedTimeStop") is long stop && stop == 0)
                users.Add(desktop ? Path.GetFileName(subkey.Replace('#', '\\')) : subkey.Split('_')[0]);
        }

        foreach (var name in store.GetSubKeyNames().Where(n => n != "NonPackaged"))
            Check(store, name, desktop: false);
        using (var desktopApps = store.OpenSubKey("NonPackaged"))
        {
            foreach (var name in desktopApps?.GetSubKeyNames() ?? [])
                Check(desktopApps!, name, desktop: true);
        }

        return users.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static List<string> Findings(List<AudioDevice> playback, List<AudioDevice> recording)
    {
        var findings = new List<string>();
        void Check(List<AudioDevice> devices, string kind)
        {
            var active = devices.Where(d => d.State == "active").ToList();
            if (active.Count == 0)
            {
                var disabled = devices.Where(d => d.State == "disabled").Select(d => d.Name).ToList();
                findings.Add($"No {kind} device is available{(disabled.Count > 0 ? $"; disabled: {string.Join(", ", disabled)} (turn it back on in Settings, System, Sound, All sound devices)" : ". Check that one is plugged in, and the audio driver (get_devices)")}.");
                return;
            }

            var main = active.FirstOrDefault(d => d.Default);
            var calls = active.FirstOrDefault(d => d.CommunicationsDefault);
            if (main is not null && calls is not null && main.Name != calls.Name)
                findings.Add($"{kind[0].ToString().ToUpperInvariant()}{kind[1..]}: most apps use {main.Name}, but calls (Teams, Zoom, Discord and the like) use {calls.Name}. That's a common reason a headset or microphone works in one app and not another.");
        }

        Check(playback, "playback");
        Check(recording, "recording");
        return findings;
    }

    // ----- MMDevice API -----

    private const int Render = 0;
    private const int Capture = 1;
    private const int AllStates = 0xF; // active, disabled, not present, unplugged

    private static List<AudioDevice> Devices(IMMDeviceEnumerator enumerator, int flow)
    {
        var defaultId = DefaultId(enumerator, flow, role: 0);       // eConsole: "default device" in Sound settings
        var callsId = DefaultId(enumerator, flow, role: 2);         // eCommunications
        var result = new List<AudioDevice>();
        Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(flow, AllStates, out var collection));
        try
        {
            collection.GetCount(out var count);
            for (var i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) != 0)
                    continue;
                try
                {
                    device.GetId(out var id);
                    device.GetState(out var state);
                    if (state == 4) // not present: drivers for hardware that's gone
                        continue;
                    var details = Details(device);
                    result.Add(new AudioDevice(FriendlyName(device) ?? "Unknown device", flow == Render ? "playback" : "recording", StateName(state), id == defaultId, id == callsId)
                    {
                        Format = details.Format,
                        SampleRate = details.Rate,
                        Channels = details.Channels,
                        Connection = details.Connection,
                        EnhancementsOff = details.EnhancementsOff,
                    });
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(collection);
        }

        return result.OrderByDescending(d => d.State == "active").ThenByDescending(d => d.Default).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal sealed record RawEndpoint(string Id, string Name, int State);

    /// <summary>Every endpoint of one flow with its id, for AudioWriter. Ids aren't reported to the model.</summary>
    internal static List<RawEndpoint> Endpoints(int flow)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        var result = new List<RawEndpoint>();
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(flow, AllStates, out var collection));
            try
            {
                collection.GetCount(out var count);
                for (var i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var device) != 0)
                        continue;
                    try
                    {
                        device.GetId(out var id);
                        device.GetState(out var state);
                        result.Add(new RawEndpoint(id, FriendlyName(device) ?? "", state));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }

        return result;
    }

    internal static string? DefaultEndpointId(int flow, int role)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            return DefaultId(enumerator, flow, role);
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int flow, int role)
    {
        if (enumerator.GetDefaultAudioEndpoint(flow, role, out var device) != 0)
            return null;
        try
        {
            device.GetId(out var id);
            return id;
        }
        finally
        {
            Marshal.ReleaseComObject(device);
        }
    }

    internal static string StateName(int state) => state switch
    {
        1 => "active",
        2 => "disabled",
        4 => "not present",
        8 => "unplugged",
        _ => $"state {state}",
    };

    private static readonly PropertyKey FriendlyNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    private static readonly PropertyKey EnumeratorKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);
    private static readonly PropertyKey FormFactorKey = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);
    private static readonly PropertyKey DisableSysFxKey = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 5);
    private static readonly PropertyKey DeviceFormatKey = new(new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), 0);

    private sealed record EndpointDetails(string? Format, int? Rate, int? Channels, string? Connection, bool? EnhancementsOff);

    /// <summary>The endpoint's mix format (a WAVEFORMATEX blob), bus, form factor and enhancements switch.</summary>
    private static EndpointDetails Details(IMMDevice device)
    {
        if (device.OpenPropertyStore(0, out var store) != 0)
            return new EndpointDetails(null, null, null, null, null);
        try
        {
            string? format = null;
            int? rate = null, channels = null;
            if (Read(store, DeviceFormatKey) is byte[] { Length: >= 16 } wave)
            {
                channels = BitConverter.ToUInt16(wave, 2);
                rate = (int)BitConverter.ToUInt32(wave, 4);
                var bits = BitConverter.ToUInt16(wave, 14);
                if (BitConverter.ToUInt16(wave, 0) == 0xFFFE && wave.Length >= 20 && BitConverter.ToUInt16(wave, 18) is > 0 and var valid)
                    bits = valid; // WAVE_FORMAT_EXTENSIBLE: the meaningful bits
                format = $"{rate} Hz, {bits}-bit, {channels} channel{(channels == 1 ? "" : "s")}";
            }

            var bus = Read(store, EnumeratorKey) as string;
            var formFactor = Read(store, FormFactorKey) as uint?;
            var connection = (bus?.ToUpperInvariant(), formFactor) switch
            {
                ("BTHHFENUM", _) => "Bluetooth hands-free",
                ("BTHENUM", _) or ("BTHLEDEVICE", _) => "Bluetooth stereo",
                ("USB", _) => "USB",
                (_, 9) => "HDMI or DisplayPort",
                ("ROOT", _) or ("SWD", _) => "virtual",
                (null, _) => null,
                _ => "built-in",
            };
            return new EndpointDetails(format, rate, channels, connection, Read(store, DisableSysFxKey) is uint off ? off == 1 : null);
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    /// <summary>A property as a string (VT_LPWSTR), number (VT_UI4) or bytes (VT_BLOB); null when absent.</summary>
    private static object? Read(IPropertyStore store, PropertyKey key)
    {
        var k = key;
        if (store.GetValue(ref k, out var value) != 0)
            return null;
        try
        {
            return value.Type switch
            {
                31 => Marshal.PtrToStringUni(value.Pointer),
                19 => (uint)value.Pointer.ToInt64(),
                65 when value.Padding != IntPtr.Zero => Blob(value),
                _ => null,
            };
        }
        finally
        {
            PropVariantClear(ref value);
        }

        static byte[] Blob(PropVariant v)
        {
            // BLOB: a 4-byte size where the pointer field starts, then the data pointer in the next field.
            var size = (int)(v.Pointer.ToInt64() & 0xFFFFFFFF);
            var bytes = new byte[size];
            Marshal.Copy(v.Padding, bytes, 0, size);
            return bytes;
        }
    }

    private static string? FriendlyName(IMMDevice device)
    {
        if (device.OpenPropertyStore(0, out var store) != 0) // STGM_READ
            return null;
        try
        {
            var key = FriendlyNameKey;
            var value = new PropVariant();
            if (store.GetValue(ref key, out value) != 0)
                return null;
            try
            {
                return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null; // VT_LPWSTR
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid format, int id)
    {
        public Guid Format = format;
        public int Id = id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer;
        public IntPtr Padding;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }
}
