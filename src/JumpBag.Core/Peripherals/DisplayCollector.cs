using System.Runtime.InteropServices;

namespace JumpBag.Core.Peripherals;

public sealed record DisplayInfo(
    string Name,
    string Source,
    string Connection,
    int Width,
    int Height,
    int RefreshHz,
    int? ScalePercent,
    int NativeWidth,
    int NativeHeight,
    List<int> RefreshRatesAtCurrentResolution,
    bool? HdrSupported,
    bool? HdrOn,
    int? BitsPerColor)
{
    /// <summary>Windows' own saved setting, when a full-screen app or game is using a different mode right now.</summary>
    public string? SavedMode { get; init; }

    /// <summary>True while a full-screen app or game holds a mode that isn't the display's saved setting.</summary>
    public bool TemporaryMode { get; init; }

    /// <summary>True when the display didn't name its native resolution, so it's the largest mode offered (a graphics driver can offer larger ones).</summary>
    public bool NativeIsAGuess { get; init; }
}

/// <summary>A display Windows can see on a connector but isn't showing anything on.</summary>
public sealed record InactiveDisplay(string Name, string Connection);

public sealed record DisplaysReport
{
    public List<DisplayInfo> Displays { get; init; } = [];

    /// <summary>Connected displays Windows isn't using ("Display 2 isn't active", a monitor that stays black).</summary>
    public List<InactiveDisplay> Inactive { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Active displays: mode, the refresh rates and resolutions they support, scaling and HDR. Read-only.</summary>
public static class DisplayCollector
{
    public static DisplaysReport Collect()
    {
        var notes = new List<string>();
        var displays = new List<DisplayInfo>();
        var inactive = new List<InactiveDisplay>();
        var logical = LogicalWidths();
        try
        {
            var active = ActivePaths();
            inactive = InactiveTargets(active.Select(p => (p.TargetAdapter, p.TargetId)).ToList());
            foreach (var path in active)
            {
                if (string.IsNullOrEmpty(path.Source))
                    continue;
                var modes = Modes(path.Source);
                var current = modes.Current;
                if (current is null)
                    continue;

                var preferred = PreferredMode(path.TargetAdapter, path.TargetId);
                var native = preferred ?? modes.All.OrderByDescending(m => m.Width * m.Height).FirstOrDefault() ?? current;
                if (native.Width > native.Height != current.Width > current.Height)
                    native = native with { Width = native.Height, Height = native.Width }; // turned on its side
                var rates = modes.All.Where(m => m.Width == current.Width && m.Height == current.Height).Select(m => m.Hz).Where(hz => hz > 1).Distinct().Order().ToList();
                int? scale = logical.TryGetValue(path.Source, out var width) && width > 0 ? (int)Math.Round(100.0 * current.Width / width / 25) * 25 : null;

                displays.Add(new DisplayInfo(
                    string.IsNullOrWhiteSpace(path.Name) ? (path.Internal ? "Built-in display" : "Display") : path.Name,
                    path.Source,
                    path.Connection,
                    current.Width,
                    current.Height,
                    current.Hz,
                    scale,
                    native.Width,
                    native.Height,
                    rates,
                    path.HdrSupported,
                    path.HdrOn,
                    path.BitsPerColor)
                {
                    SavedMode = IsTemporary(current, SavedMode(path.Source), out var saved) ? $"{saved!.Width}x{saved.Height} at {saved.Hz} Hz" : null,
                    TemporaryMode = IsTemporary(current, SavedMode(path.Source), out _),
                    NativeIsAGuess = preferred is null,
                });
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            notes.Add("Display configuration could not be read on this Windows version.");
        }

        return new DisplaysReport { Displays = displays, Inactive = inactive, Findings = Findings(displays, inactive), Notes = notes };
    }

    internal static List<string> Findings(List<DisplayInfo> displays, List<InactiveDisplay>? inactive = null)
    {
        var findings = new List<string>();
        foreach (var d in inactive ?? [])
        {
            // Windows sees it on the cable but shows nothing there: the projection mode or a per-display switch.
            findings.Add($"{d.Name} ({d.Connection}) is connected but Windows isn't using it. Press Windows+P and choose Extend or Duplicate, or in Settings, System, Display select it and choose \"Extend desktop to this display\". If it still stays black, check the monitor's input source.");
        }
        foreach (var d in displays)
        {
            if (d.TemporaryMode)
            {
                // A game or full-screen app chose this mode; judging it as the display's setting would be wrong.
                findings.Add($"A full-screen app or game is using {d.Width}x{d.Height} at {d.RefreshHz} Hz on {d.Name} right now; the display's own setting is {d.SavedMode}. It switches back when the app closes. Close it before changing display settings.");
                if (d.HdrSupported == true && d.HdrOn == false)
                    findings.Add($"{d.Name} supports HDR, and it's off. Turn it on in Settings, System, Display, HDR for HDR video and games (desktop colours can look washed out on some displays).");
                continue;
            }

            var best = d.RefreshRatesAtCurrentResolution.DefaultIfEmpty(d.RefreshHz).Max();
            if (best >= d.RefreshHz + 10)
                findings.Add($"{d.Name} runs at {d.RefreshHz} Hz but supports {best} Hz at this resolution. Motion looks smoother at {best} Hz: Settings, System, Display, Advanced display, Choose a refresh rate.");
            if (d.Width * d.Height < d.NativeWidth * d.NativeHeight)
                findings.Add(d.NativeIsAGuess
                    ? $"{d.Name} runs at {d.Width}x{d.Height}, and the largest it offers is {d.NativeWidth}x{d.NativeHeight}. It doesn't say which one is its native resolution: look that up for the model. Below it, the picture looks blurry."
                    : $"{d.Name} runs at {d.Width}x{d.Height}, below its native {d.NativeWidth}x{d.NativeHeight}, which looks blurry. Use the native resolution and adjust scaling instead.");
            if (d.HdrSupported == true && d.HdrOn == false)
                findings.Add($"{d.Name} supports HDR, and it's off. Turn it on in Settings, System, Display, HDR for HDR video and games (desktop colours can look washed out on some displays).");
        }

        return findings;
    }

    // ----- QueryDisplayConfig -----

    internal sealed record PathInfo(string Source, string Name, string Connection, bool Internal, bool? HdrSupported, bool? HdrOn, int? BitsPerColor, long TargetAdapter, int TargetId);

    private const int OnlyActivePaths = 2;
    private const int PathSize = 72;
    private const int ModeSize = 64;

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(int flags, out int paths, out int modes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(int flags, ref int paths, IntPtr pathArray, ref int modes, IntPtr modeArray, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(IntPtr packet);

    internal static List<PathInfo> ActivePaths()
    {
        var result = new List<PathInfo>();
        if (GetDisplayConfigBufferSizes(OnlyActivePaths, out var pathCount, out var modeCount) != 0)
            return result;

        var paths = Marshal.AllocHGlobal(pathCount * PathSize);
        var modes = Marshal.AllocHGlobal(modeCount * ModeSize);
        try
        {
            if (QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return result;

            for (var i = 0; i < pathCount; i++)
            {
                var path = paths + (i * PathSize);
                var sourceAdapter = Marshal.ReadInt64(path, 0);
                var sourceId = Marshal.ReadInt32(path, 8);
                var targetAdapter = Marshal.ReadInt64(path, 20);
                var targetId = Marshal.ReadInt32(path, 28);
                var technology = Marshal.ReadInt32(path, 36);

                var source = DeviceInfo(1, sourceAdapter, sourceId, 84, packet => Marshal.PtrToStringUni(packet + 20) ?? "");
                var name = DeviceInfo(2, targetAdapter, targetId, 420, packet => Marshal.PtrToStringUni(packet + 36) ?? "");
                var color = DeviceInfo(9, targetAdapter, targetId, 32, packet => (Value: Marshal.ReadInt32(packet, 20), Bits: Marshal.ReadInt32(packet, 28)));

                result.Add(new PathInfo(
                    source,
                    name,
                    Connection(technology),
                    technology is unchecked((int)0x80000000) or 11 or 13,
                    color.Value is var v && color != default ? (v & 1) != 0 : null,
                    color != default ? (color.Value & 2) != 0 : null,
                    color != default && color.Bits > 0 ? color.Bits : null,
                    targetAdapter,
                    targetId));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(paths);
            Marshal.FreeHGlobal(modes);
        }

        return result;
    }

    /// <summary>The mode the display itself asks for (from its EDID), which is its native resolution; null when it names none.</summary>
    private static Mode? PreferredMode(long adapter, int target)
    {
        var (width, height) = DeviceInfo(3, adapter, target, 80, packet => (Marshal.ReadInt32(packet, 20), Marshal.ReadInt32(packet, 24)));
        return width > 0 && height > 0 ? new Mode(width, height, 0) : null;
    }

    private const int AllPaths = 1;

    /// <summary>
    /// Displays that are connected (the adapter reports the target available) but in no active path: turned
    /// off in Windows' display settings, or left out by "PC screen only" / "Second screen only".
    /// </summary>
    internal static List<InactiveDisplay> InactiveTargets(IReadOnlyCollection<(long Adapter, int Id)> active)
    {
        var result = new List<InactiveDisplay>();
        if (GetDisplayConfigBufferSizes(AllPaths, out var pathCount, out var modeCount) != 0)
            return result;

        var paths = Marshal.AllocHGlobal(pathCount * PathSize);
        var modes = Marshal.AllocHGlobal(Math.Max(modeCount, 1) * ModeSize);
        try
        {
            if (QueryDisplayConfig(AllPaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return result;

            var seen = new HashSet<(long, int)>(active);
            for (var i = 0; i < pathCount; i++)
            {
                var path = paths + (i * PathSize);
                var targetAdapter = Marshal.ReadInt64(path, 20);
                var targetId = Marshal.ReadInt32(path, 28);
                var technology = Marshal.ReadInt32(path, 36);
                var available = Marshal.ReadInt32(path, 60) != 0;
                if (!available || !seen.Add((targetAdapter, targetId)))
                    continue; // all paths pair every source with every target: one entry per display

                var name = DeviceInfo(2, targetAdapter, targetId, 420, packet => Marshal.PtrToStringUni(packet + 36) ?? "");
                var connection = Connection(technology);
                result.Add(new InactiveDisplay(string.IsNullOrWhiteSpace(name) ? (connection == "built-in" ? "Built-in display" : "A display") : name, connection));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(paths);
            Marshal.FreeHGlobal(modes);
        }

        return result;
    }


    /// <summary>Calls DisplayConfigGetDeviceInfo with a header (type, size, adapter LUID, id) and reads the answer.</summary>
    internal static T DeviceInfo<T>(int type, long adapter, int id, int size, Func<IntPtr, T> read)
    {
        var packet = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++)
                Marshal.WriteByte(packet, i, 0);
            Marshal.WriteInt32(packet, 0, type);
            Marshal.WriteInt32(packet, 4, size);
            Marshal.WriteInt64(packet, 8, adapter);
            Marshal.WriteInt32(packet, 16, id);
            return DisplayConfigGetDeviceInfo(packet) == 0 ? read(packet) : default!;
        }
        finally
        {
            Marshal.FreeHGlobal(packet);
        }
    }

    internal static string Connection(int technology) => technology switch
    {
        unchecked((int)0x80000000) or 11 or 13 => "built-in",
        0 => "VGA",
        4 or 5 => "DVI or HDMI",
        10 => "DisplayPort",
        14 or 15 => "USB-C or wireless",
        _ => "other",
    };

    // ----- modes -----

    internal sealed record Mode(int Width, int Height, int Hz);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public int IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool EnumDisplaySettings(string device, int mode, ref DevMode devMode);

    /// <summary>The mode Windows has saved for the display (ENUM_REGISTRY_SETTINGS), which apps can't change temporarily.</summary>
    internal static Mode? SavedMode(string source)
    {
        var dev = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettings(source, -2, ref dev) && dev.PelsWidth > 0 ? new Mode(dev.PelsWidth, dev.PelsHeight, dev.DisplayFrequency) : null;
    }

    internal static bool IsTemporary(Mode? current, Mode? saved, out Mode? savedMode)
    {
        savedMode = saved;
        return current is not null && saved is not null
            && (current.Width != saved.Width || current.Height != saved.Height || (saved.Hz > 1 && current.Hz != saved.Hz));
    }

    internal static (Mode? Current, List<Mode> All) Modes(string source)
    {
        var dev = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
        Mode? current = EnumDisplaySettings(source, -1, ref dev) ? new Mode(dev.PelsWidth, dev.PelsHeight, dev.DisplayFrequency) : null; // ENUM_CURRENT_SETTINGS
        var all = new List<Mode>();
        for (var i = 0; ; i++)
        {
            dev = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
            if (!EnumDisplaySettings(source, i, ref dev))
                break;
            all.Add(new Mode(dev.PelsWidth, dev.PelsHeight, dev.DisplayFrequency));
        }

        return (current, all.Distinct().ToList());
    }

    // ----- scaling: the width a DPI-unaware process sees, per display -----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool MonitorEnum(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnum callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    /// <summary>This process isn't DPI-aware, so Windows reports each display's width divided by its scale.</summary>
    private static Dictionary<string, int> LogicalWidths()
    {
        var widths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfo(monitor, ref info))
                widths[info.Device] = info.Right - info.Left;
            return true;
        }, IntPtr.Zero);
        return widths;
    }
}
