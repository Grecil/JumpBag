using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace JumpBag.Core.Peripherals;

/// <summary>
/// Changes a display's refresh rate or HDR state for the engine's set_display. Only modes the display itself
/// reports are used, and each change is tested with Windows before it is applied.
/// </summary>
public static class DisplayWriter
{
    /// <summary>The display a name refers to: its get_displays name or its source (\\.\DISPLAY1).</summary>
    internal static DisplayCollector.PathInfo Find(string display)
    {
        var paths = DisplayCollector.ActivePaths();
        var bySource = paths.Where(p => string.Equals(p.Source, display, StringComparison.OrdinalIgnoreCase)).ToList();
        if (bySource.Count == 1)
            return bySource[0];

        var byName = paths.Where(p => string.Equals(DisplayName(p), display, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count switch
        {
            1 => byName[0],
            0 => throw new InvalidOperationException($"No active display is named '{display}'. Use the name or source get_displays shows."),
            _ => throw new InvalidOperationException($"Several displays are named '{display}'; use the source instead ({string.Join(", ", byName.Select(p => p.Source))})."),
        };
    }

    /// <summary>
    /// Refuses to change a display while a full-screen app or game holds a temporary mode: a change now would be
    /// made on top of the game's mode, and saving it would make the game's resolution the display's setting.
    /// </summary>
    private static void EnsureNotTemporary(DisplayCollector.PathInfo path)
    {
        if (DisplayCollector.IsTemporary(DisplayCollector.Modes(path.Source).Current, DisplayCollector.SavedMode(path.Source), out var saved))
            throw new InvalidOperationException($"A full-screen app or game is using a temporary mode on {DisplayName(path)} (its own setting is {saved!.Width}x{saved.Height}). Close it, then try again.");
    }

    internal static string DisplayName(DisplayCollector.PathInfo path) =>
        string.IsNullOrWhiteSpace(path.Name) ? (path.Internal ? "Built-in display" : "Display") : path.Name;

    /// <summary>What set_display saves and restores: the refresh rate and HDR state.</summary>
    public static JsonObject State(string display)
    {
        DisplayCollector.PathInfo path;
        try
        {
            path = Find(display);
        }
        catch (InvalidOperationException)
        {
            return new JsonObject { ["exists"] = false };
        }

        var current = DisplayCollector.Modes(path.Source).Current;
        return new JsonObject
        {
            ["exists"] = true,
            ["refreshHz"] = current?.Hz,
            ["hdr"] = path.HdrOn switch { true => "on", false => "off", null => null },
        };
    }

    private const int DisplayFrequencyField = 0x400000; // DM_DISPLAYFREQUENCY
    private const int UpdateRegistry = 0x1;             // CDS_UPDATEREGISTRY
    private const int TestOnly = 0x2;                   // CDS_TEST

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, ref DisplayCollector.DevMode devMode, IntPtr window, int flags, IntPtr parameter);

    public static void SetRefreshRate(string display, int hz)
    {
        var path = Find(display);
        EnsureNotTemporary(path);
        var (current, all) = DisplayCollector.Modes(path.Source);
        if (current is null)
            throw new InvalidOperationException($"The current mode of {DisplayName(path)} can't be read.");

        var supported = all.Where(m => m.Width == current.Width && m.Height == current.Height).Select(m => m.Hz).Distinct().Order().ToList();
        if (!supported.Contains(hz))
            throw new InvalidOperationException($"{DisplayName(path)} doesn't offer {hz} Hz at {current.Width}x{current.Height}; it offers {string.Join(", ", supported)} Hz.");

        var mode = new DisplayCollector.DevMode { Size = (short)Marshal.SizeOf<DisplayCollector.DevMode>() };
        if (!DisplayCollector.EnumDisplaySettings(path.Source, -1, ref mode))
            throw new InvalidOperationException($"The current mode of {DisplayName(path)} can't be read.");
        mode.DisplayFrequency = hz;
        mode.Fields = DisplayFrequencyField;

        var test = ChangeDisplaySettingsEx(path.Source, ref mode, IntPtr.Zero, TestOnly, IntPtr.Zero);
        if (test != 0)
            throw new InvalidOperationException($"Windows rejected {hz} Hz on {DisplayName(path)} when testing it ({ResultName(test)}).");

        var result = ChangeDisplaySettingsEx(path.Source, ref mode, IntPtr.Zero, UpdateRegistry, IntPtr.Zero);
        if (result != 0)
            throw new InvalidOperationException($"Setting {hz} Hz on {DisplayName(path)} failed ({ResultName(result)}).");
    }

    private static string ResultName(int code) => code switch
    {
        1 => "a restart is needed",
        -1 => "the driver failed",
        -2 => "the mode isn't supported",
        -3 => "the settings couldn't be saved",
        -4 => "invalid flags",
        -5 => "invalid parameter",
        _ => $"code {code}",
    };

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(IntPtr packet);

    /// <summary>Turns HDR (advanced colour) on or off, as Settings, Display, HDR does.</summary>
    public static void SetHdr(string display, bool on)
    {
        var path = Find(display);
        EnsureNotTemporary(path);
        if (path.HdrSupported != true)
            throw new InvalidOperationException($"{DisplayName(path)} doesn't support HDR.");

        const int size = 24; // header (type, size, adapter, id) + the enable flag
        var packet = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(packet, 0, 10); // DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE
            Marshal.WriteInt32(packet, 4, size);
            Marshal.WriteInt64(packet, 8, path.TargetAdapter);
            Marshal.WriteInt32(packet, 16, path.TargetId);
            Marshal.WriteInt32(packet, 20, on ? 1 : 0);
            var result = DisplayConfigSetDeviceInfo(packet);
            if (result != 0)
                throw new InvalidOperationException($"Turning HDR {(on ? "on" : "off")} on {DisplayName(path)} failed (error {result}).");
        }
        finally
        {
            Marshal.FreeHGlobal(packet);
        }
    }

    /// <summary>Puts back what State saved.</summary>
    public static void Restore(string display, JsonNode saved)
    {
        if (saved["exists"]?.GetValue<bool>() != true)
            return;
        var now = State(display);
        if (saved["hdr"]?.GetValue<string>() is { } hdr && now["hdr"]?.GetValue<string>() != hdr)
            SetHdr(display, hdr == "on");
        if (saved["refreshHz"]?.GetValue<int>() is { } hz && now["refreshHz"]?.GetValue<int>() != hz)
            SetRefreshRate(display, hz);
    }

    // ----- the person confirms -----

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxTimeoutW")]
    private static extern int MessageBoxTimeout(IntPtr window, string text, string caption, uint type, short language, int milliseconds);

    /// <summary>
    /// Asks the person at the screen to keep the new display settings, like Windows' own prompt. Only "Yes" keeps
    /// them; "No", no answer within the time, or no desktop to show the question on, reverts.
    /// </summary>
    public static (bool Kept, string Detail) AskToKeep(int seconds = 15)
    {
        // On top of every window so it's seen, but not forced into the foreground: a person typing elsewhere
        // (in a chat, say) mustn't answer it by pressing Y without seeing it. No is the default button.
        const uint yesNo = 0x4, question = 0x20, defaultNo = 0x100, topmost = 0x40000;
        var answer = MessageBoxTimeout(IntPtr.Zero,
            $"Keep these display settings?\n\nIf you don't choose Yes within {seconds} seconds, the previous settings come back.",
            "JumpBag: display change", yesNo | question | defaultNo | topmost, 0, seconds * 1000);
        return answer switch
        {
            6 => (true, "the person chose to keep the new settings"),
            7 => (false, "the person chose No"),
            32000 => (false, $"no answer within {seconds} seconds"),
            _ => (false, "the question couldn't be shown on a desktop"),
        };
    }
}
