using System.Management.Automation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Agent.Core.Appearance;
using Microsoft.Win32;

namespace Agent.Engine;

/// <summary>
/// Applies a theme file and puts the previous look back exactly. The state is every registry value a theme
/// can touch (saved by name, so undo removes the ones that didn't exist), plus Windows Terminal's settings
/// file as it was. After writing, Windows is told the colours and wallpaper changed so they show at once.
/// </summary>
public static class ThemeWriter
{
    private const string Personalize = @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string Accent = @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent";
    private const string Dwm = @"HKCU:\Software\Microsoft\Windows\DWM";
    private const string Desktop = @"HKCU:\Control Panel\Desktop";
    private const string Colors = @"HKCU:\Control Panel\Colors";

    /// <summary>Every value a theme may write, in the order they are saved.</summary>
    internal static readonly (string Path, string Name)[] Values =
    [
        (Personalize, "AppsUseLightTheme"), (Personalize, "SystemUsesLightTheme"), (Personalize, "EnableTransparency"), (Personalize, "ColorPrevalence"),
        (Accent, "AccentColorMenu"), (Accent, "StartColorMenu"), (Accent, "AccentPalette"),
        (Dwm, "AccentColor"), (Dwm, "ColorizationColor"), (Dwm, "ColorizationAfterglow"), (Dwm, "ColorPrevalence"),
        (Desktop, "AutoColorization"), (Desktop, "Wallpaper"), (Desktop, "WallpaperStyle"), (Desktop, "TileWallpaper"),
        (Colors, "Background"),
    ];

    public static string? TerminalSettingsPath
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var package in new[] { "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe" })
            {
                var path = Path.Combine(local, "Packages", package, "LocalState", "settings.json");
                if (File.Exists(path))
                    return path;
            }

            return null;
        }
    }

    /// <summary>For tests: a settings file to use instead of Windows Terminal's.</summary>
    internal static string? TerminalOverride { get; set; }

    private static string? Terminal => TerminalOverride ?? TerminalSettingsPath;

    public static JsonObject State()
    {
        var values = new JsonArray();
        foreach (var (path, name) in Values)
            values.Add(new JsonObject { ["path"] = path, ["name"] = name, ["state"] = StepRunner.RegistryValueState(path, name) });

        // The bar and tiling tools' config files, as text, or null when a file doesn't exist (undo deletes it again).
        var configs = new JsonArray();
        foreach (var path in RiceConfigs.All)
            configs.Add(new JsonObject { ["path"] = path, ["text"] = File.Exists(path) ? File.ReadAllText(path) : null });

        var terminal = Terminal;
        return new JsonObject
        {
            ["values"] = values,
            ["terminal"] = terminal is null ? null : new JsonObject { ["path"] = terminal, ["text"] = File.ReadAllText(terminal) },
            ["configs"] = configs,
            ["background"] = BackgroundType(),
        };
    }

    /// <summary>The config files a theme changes and their new text. Throws, before anything is written, when one can't be themed.</summary>
    internal static List<(string Path, string Text)> ConfigEdits(ThemeFile theme)
    {
        var edits = new List<(string, string)>();
        if (theme.Tiling)
        {
            var glaze = RiceConfigs.GlazeWm;
            var komorebi = RiceConfigs.Komorebi;
            if (!File.Exists(glaze) && !File.Exists(komorebi))
                throw new ThemeException("No tiling window manager config was found (GlazeWM's .glzr\\glazewm\\config.yaml or komorebi.json). Install GlazeWM or komorebi and run it once so it writes its config, or leave tiling out of the theme.");
            if (File.Exists(glaze))
                edits.Add((glaze, RiceConfigs.ThemeGlazeWm(File.ReadAllText(glaze), theme)));
            if (File.Exists(komorebi))
                edits.Add((komorebi, RiceConfigs.ThemeKomorebi(File.ReadAllText(komorebi), theme)));
        }

        if (theme.Bar)
        {
            var yasb = RiceConfigs.Yasb;
            if (!Directory.Exists(Path.GetDirectoryName(yasb)))
                throw new ThemeException("YASB's config folder (.config\\yasb) wasn't found. Install YASB and run it once, or leave bar out of the theme.");
            edits.Add((yasb, RiceConfigs.ThemeYasb(File.Exists(yasb) ? File.ReadAllText(yasb) : "", theme)));
        }

        return edits;
    }

    /// <summary>Slideshow and Spotlight can't be captured as one picture, so a theme with a wallpaper refuses to replace them.</summary>
    internal static string BackgroundType()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers");
        return key?.GetValue("BackgroundType") switch
        {
            2 => "slideshow",
            3 => "spotlight",
            1 => "color",
            _ => "picture",
        };
    }

    /// <summary>Refuses what undo couldn't put back. Returns the theme for the caller.</summary>
    public static ThemeFile Check(ThemeFile theme)
    {
        if (theme.Wallpaper is not null)
        {
            var current = BackgroundType();
            if (current is "slideshow" or "spotlight")
                throw new ThemeException($"The desktop background is a {current}, which undo couldn't bring back. Remove the wallpaper from the theme, or switch the background to a picture first.");
            using var desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            if (desktop?.GetValue("Wallpaper") is string { Length: > 0 } picture && !File.Exists(picture))
                throw new ThemeException("The current wallpaper's picture file no longer exists, so undo couldn't show it again. Remove the wallpaper from the theme, or set a wallpaper from a file that exists first.");
        }

        if (theme.Terminal && Terminal is null)
            throw new ThemeException("Windows Terminal's settings file wasn't found (it's created the first time Terminal runs). Run Terminal once, or set terminal to false.");
        _ = ConfigEdits(theme); // refuses configs of an unexpected shape before anything changes
        return theme;
    }

    public static void Apply(ThemeFile theme)
    {
        Check(theme);
        if (theme.Mode is { } mode)
        {
            Write(Personalize, "AppsUseLightTheme", mode == "light" ? 1 : 0);
            Write(Personalize, "SystemUsesLightTheme", mode == "light" ? 1 : 0);
        }

        if (theme.Transparency is { } transparency)
            Write(Personalize, "EnableTransparency", transparency ? 1 : 0);
        if (theme.AccentOnTaskbar is { } taskbar)
            Write(Personalize, "ColorPrevalence", taskbar ? 1 : 0);
        if (theme.AccentOnTitleBars is { } titleBars)
            Write(Dwm, "ColorPrevalence", titleBars ? 1 : 0);

        WriteAccent(theme.Palette.Accent);

        if (theme.Wallpaper is { } wallpaper)
        {
            var (style, tile) = FitValues(wallpaper.Fit);
            Write(Desktop, "WallpaperStyle", style);
            Write(Desktop, "TileWallpaper", tile);
            if (wallpaper.Color is { } color)
            {
                var (r, g, b) = ThemeFile.Rgb(color);
                Write(Colors, "Background", $"{r} {g} {b}");
            }
        }

        if (theme.Terminal)
            WriteTerminal(theme, Terminal!);

        foreach (var (path, text) in ConfigEdits(theme))
            WriteAtomically(path, text);

        Refresh(theme.Wallpaper is null ? null : theme.Wallpaper.Image ?? "");
    }

    /// <summary>Puts every saved value and Terminal's settings file back, then shows the result.</summary>
    public static void Restore(JsonNode saved)
    {
        foreach (var entry in saved["values"]!.AsArray())
            RegistryWriter.Restore(new JsonObject { ["path"] = entry!["path"]!.ToString(), ["name"] = entry["name"]!.ToString() }, entry["state"]!);

        if (saved["terminal"] is JsonObject terminal)
            WriteAtomically(terminal["path"]!.ToString(), terminal["text"]!.ToString());

        foreach (var config in saved["configs"]?.AsArray() ?? [])
        {
            var path = config!["path"]!.ToString();
            if (config["text"] is { } text)
                WriteAtomically(path, text.ToString());
            else if (File.Exists(path))
                File.Delete(path); // the theme created it
        }

        using var desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
        Refresh(desktop?.GetValue("Wallpaper") as string ?? "");
    }

    /// <summary>Throws when something the theme sets doesn't read back as set.</summary>
    public static void Verify(ThemeFile theme)
    {
        void Expect(string path, string name, object expected)
        {
            var state = StepRunner.RegistryValueState(path, name);
            var actual = state["value"]?.ToString();
            if (actual != Convert.ToString(expected, System.Globalization.CultureInfo.InvariantCulture))
                throw new ThemeException($"{name} reads {actual ?? "(missing)"}, not {expected}.");
        }

        if (theme.Mode is { } mode)
            Expect(Personalize, "AppsUseLightTheme", mode == "light" ? 1 : 0);
        Expect(Accent, "AccentColorMenu", (long)(int)Abgr(theme.Palette.Accent));
        if (theme.Wallpaper?.Image is { } image)
            Expect(Desktop, "Wallpaper", image);
        if (theme.Terminal)
        {
            var settings = JsonNode.Parse(File.ReadAllText(Terminal!), documentOptions: Lenient);
            if (settings?["profiles"]?["defaults"]?["colorScheme"]?.ToString() != SchemeName(theme))
                throw new ThemeException("Windows Terminal's default profile doesn't use the theme's colour scheme.");
        }

        foreach (var (path, _) in ConfigEdits(theme))
        {
            if (!RiceConfigs.Shows(path, File.ReadAllText(path), theme))
                throw new ThemeException($"{Path.GetFileName(path)} doesn't show the theme.");
        }
    }

    internal static string SchemeName(ThemeFile theme) => $"Agent - {theme.Name}";

    /// <summary>Windows stores colours as 0xAABBGGRR.</summary>
    internal static uint Abgr(string hex)
    {
        var (r, g, b) = ThemeFile.Rgb(hex);
        return 0xFF000000u | ((uint)b << 16) | ((uint)g << 8) | r;
    }

    /// <summary>
    /// The seven shades Start, the taskbar and buttons use (lightest to darkest, the accent in the middle),
    /// then a contrasting colour, as RGBA bytes. Windows works these out in Settings; this mixes with white and black.
    /// </summary>
    internal static byte[] AccentPalette(string hex)
    {
        var (r, g, b) = ThemeFile.Rgb(hex);
        double[] mix = [0.6, 0.35, 0.15, 0, -0.15, -0.45, -0.7];
        var bytes = new List<byte>();
        foreach (var m in mix)
        {
            byte Shade(byte c) => (byte)Math.Round(m >= 0 ? c + ((255 - c) * m) : c * (1 + m));
            bytes.AddRange([Shade(r), Shade(g), Shade(b), 0]);
        }

        bytes.AddRange([(byte)(255 - r), (byte)(255 - g), (byte)(255 - b), 0]);
        return [.. bytes];
    }

    private static void WriteAccent(string hex)
    {
        var palette = AccentPalette(hex);
        var accent = Abgr(hex);
        var start = 0xFF000000u | ((uint)palette[18] << 16) | ((uint)palette[17] << 8) | palette[16]; // the next darker shade
        var (r, g, b) = ThemeFile.Rgb(hex);
        var colorization = 0xC4000000u | ((uint)r << 16) | ((uint)g << 8) | b; // ARGB, Windows' usual alpha

        Write(Accent, "AccentPalette", palette);
        Write(Accent, "AccentColorMenu", unchecked((int)accent));
        Write(Accent, "StartColorMenu", unchecked((int)start));
        Write(Dwm, "AccentColor", unchecked((int)accent));
        Write(Dwm, "ColorizationColor", unchecked((int)colorization));
        Write(Dwm, "ColorizationAfterglow", unchecked((int)colorization));
        Write(Desktop, "AutoColorization", 0); // "Pick an accent colour from my background" off, or Windows replaces it
    }

    internal static (int Style, int Tile) FitValues(string fit) => fit switch
    {
        "fit" => (6, 0),
        "stretch" => (2, 0),
        "center" => (0, 0),
        "tile" => (0, 1),
        "span" => (22, 0),
        _ => (10, 0), // fill
    };

    /// <summary>Adds (or replaces) the theme's colour scheme and points the default profile at it and the font.</summary>
    internal static void WriteTerminal(ThemeFile theme, string path)
    {
        var settings = JsonNode.Parse(File.ReadAllText(path), documentOptions: Lenient) as JsonObject
            ?? throw new ThemeException("Windows Terminal's settings file isn't a JSON object.");

        var p = theme.Palette;
        string[] names = ["black", "red", "green", "yellow", "blue", "purple", "cyan", "white"];
        var scheme = new JsonObject
        {
            ["name"] = SchemeName(theme),
            ["background"] = p.Background,
            ["foreground"] = p.Foreground,
            ["cursorColor"] = p.Accent,
            ["selectionBackground"] = p.Surface ?? p.Muted ?? p.Accent,
        };
        for (var i = 0; i < 16; i++)
        {
            var name = names[i % 8];
            scheme[i < 8 ? name : "bright" + char.ToUpperInvariant(name[0]) + name[1..]] = p.Ansi![i];
        }

        if (settings["schemes"] is not JsonArray schemes)
            settings["schemes"] = schemes = [];
        foreach (var old in schemes.Where(s => s?["name"]?.ToString() == SchemeName(theme)).ToList())
            schemes.Remove(old);
        schemes.Add(scheme);

        if (settings["profiles"] is not JsonObject profiles)
            settings["profiles"] = profiles = [];
        if (profiles["defaults"] is not JsonObject defaults)
            profiles["defaults"] = defaults = [];
        defaults["colorScheme"] = SchemeName(theme);
        if (theme.Font is { } font)
        {
            if (defaults["font"] is not JsonObject fontNode)
                defaults["font"] = fontNode = [];
            fontNode["face"] = font.Family;
            fontNode["size"] = font.Size;
        }

        WriteAtomically(path, settings.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Terminal's settings may hold comments and trailing commas. Comments aren't kept when a theme rewrites the file; undo restores it byte for byte.</summary>
    private static readonly System.Text.Json.JsonDocumentOptions Lenient = new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Terminal watches its settings file; a whole-file replace means it never reads half a write.</summary>
    private static void WriteAtomically(string path, string text)
    {
        var temp = path + ".agent-tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private static void Write(string path, string name, object value)
    {
        var (hive, subkey) = StepRunner.ParseRegistryPath(path);
        if (Agent.Core.Safety.ProtectedRegistry.Check(path, name) is { } refused)
            throw new EngineException(refused);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.CreateSubKey(subkey, writable: true);
        switch (value)
        {
            case byte[] bytes:
                key.SetValue(name, bytes, RegistryValueKind.Binary);
                break;
            case int number:
                key.SetValue(name, number, RegistryValueKind.DWord);
                break;
            default:
                key.SetValue(name, value.ToString()!, RegistryValueKind.String);
                break;
        }
    }

    // ----- telling Windows -----

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(int action, int param, string? value, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr wParam, string lParam, int flags, int timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern bool SetSysColors(int count, int[] elements, int[] colors);

    /// <summary>For tests: don't touch the live desktop.</summary>
    internal static bool Quiet { get; set; }

    /// <summary>
    /// A running GlazeWM re-reads its config through its own command line (cli\glazewm.exe next to the
    /// running program: "command wm-reload-config"). YASB watches its stylesheet; komorebi needs a restart.
    /// </summary>
    private static void ReloadGlazeWm()
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("glazewm"))
        {
            using (process)
            {
                string? cli;
                try
                {
                    cli = Path.Combine(Path.GetDirectoryName(process.MainModule?.FileName) ?? "", "cli", "glazewm.exe");
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    continue;
                }

                if (!File.Exists(cli))
                    continue;
                using var reload = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(cli, ["command", "wm-reload-config"])
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                reload?.WaitForExit(10_000);
                return;
            }
        }
    }

    /// <summary>Sets the wallpaper (null leaves it, "" means a solid colour) and tells apps the colours changed.</summary>
    private static void Refresh(string? wallpaper)
    {
        if (Quiet)
            return;
        const int SetDeskWallpaper = 0x0014, UpdateIniFile = 0x01, SendChange = 0x02;
        if (wallpaper is not null)
        {
            if (wallpaper.Length == 0)
            {
                using var colors = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
                if (colors?.GetValue("Background") is string rgb && rgb.Split(' ') is [var r, var g, var b])
                    SetSysColors(1, [1], [int.Parse(r) | (int.Parse(g) << 8) | (int.Parse(b) << 16)]); // COLOR_DESKTOP
            }

            if (!SystemParametersInfo(SetDeskWallpaper, 0, wallpaper, UpdateIniFile | SendChange))
                throw new ThemeException($"Windows didn't accept the wallpaper (error {Marshal.GetLastWin32Error()}).");
        }

        ReloadGlazeWm();

        const int SettingChange = 0x001A, AbortIfHung = 0x0002;
        var broadcast = new IntPtr(0xFFFF);
        foreach (var area in new[] { "ImmersiveColorSet", "WindowsThemeElement" })
            SendMessageTimeout(broadcast, SettingChange, IntPtr.Zero, area, AbortIfHung, 1000, out _);
    }
}

/// <summary>Get-DesktopTheme: the state a theme can change, for capture.</summary>
[Cmdlet(VerbsCommon.Get, "DesktopTheme")]
public sealed class GetDesktopThemeCommand : PSCmdlet
{
    protected override void ProcessRecord() => WriteObject(ScriptHost.ToPowerShell(ThemeWriter.State()));
}

/// <summary>Set-DesktopTheme: checks, applies or verifies a theme file found by name or path.</summary>
[Cmdlet(VerbsCommon.Set, "DesktopTheme")]
public sealed class SetDesktopThemeCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Theme { get; set; } = "";

    /// <summary>The pack's folder of built-in themes.</summary>
    [Parameter]
    public string? BuiltIn { get; set; }

    [Parameter]
    [ValidateSet("Check", "Apply", "Verify")]
    public string Operation { get; set; } = "Apply";

    protected override void ProcessRecord()
    {
        var theme = ThemeFile.Load(ThemeFile.Resolve(Theme, BuiltIn));
        switch (Operation)
        {
            case "Check":
                ThemeWriter.Check(theme);
                break;
            case "Verify":
                ThemeWriter.Verify(theme);
                break;
            default:
                ThemeWriter.Apply(theme);
                break;
        }

        WriteObject(true);
    }
}

/// <summary>Restore-DesktopTheme: puts back the state Get-DesktopTheme saved.</summary>
[Cmdlet(VerbsData.Restore, "DesktopTheme")]
public sealed class RestoreDesktopThemeCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public object Saved { get; set; } = null!;

    protected override void ProcessRecord() => ThemeWriter.Restore(ScriptHost.ToJson(Saved) ?? throw new ThemeException("Nothing was saved."));
}
