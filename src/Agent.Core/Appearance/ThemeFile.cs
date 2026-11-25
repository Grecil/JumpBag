using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Agent.Core.Appearance;

/// <summary>Colours shared by every part of a theme. Only accent is required; the rest feed the parts that use them.</summary>
public sealed class ThemePalette
{
    public string? Background { get; set; }
    public string? Surface { get; set; }
    public string? Foreground { get; set; }
    public string? Muted { get; set; }
    public string Accent { get; set; } = "";

    /// <summary>The 16 terminal colours: black, red, green, yellow, blue, purple, cyan, white, then their bright versions.</summary>
    public List<string>? Ansi { get; set; }
}

public sealed class ThemeFont
{
    public string Family { get; set; } = "";
    public double Size { get; set; } = 11;
}

/// <summary>A picture (with how it fits the screen) or a solid colour.</summary>
public sealed class ThemeWallpaper
{
    public string? Image { get; set; }
    public string? Color { get; set; }
    public string Fit { get; set; } = "fill";
}

/// <summary>Space between and around tiled windows, and window corners, shared by the tiling window managers.</summary>
public sealed class ThemeSpacing
{
    /// <summary>Pixels between tiled windows and at the screen edges.</summary>
    public int Gap { get; set; } = 8;

    /// <summary>square, rounded or small_rounded (GlazeWM; Windows 11).</summary>
    public string? Corners { get; set; }

    /// <summary>Border thickness in pixels (komorebi).</summary>
    public int? Border { get; set; }
}

/// <summary>
/// A theme: one palette and font applied across Windows and the ricing tools, as one change with one undo.
/// Parts left out aren't touched. This is the seed of the portable rice file.
/// </summary>
public sealed partial class ThemeFile
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>dark or light, for apps and Windows (Start, taskbar).</summary>
    public string? Mode { get; set; }

    public ThemePalette Palette { get; set; } = new();
    public ThemeFont? Font { get; set; }
    public bool? Transparency { get; set; }

    /// <summary>Accent colour on Start and the taskbar (Windows only allows it in dark mode).</summary>
    public bool? AccentOnTaskbar { get; set; }

    public bool? AccentOnTitleBars { get; set; }
    public ThemeWallpaper? Wallpaper { get; set; }

    /// <summary>Apply the palette and font to Windows Terminal's default profile. Needs palette.ansi, background and foreground.</summary>
    public bool Terminal { get; set; }

    public ThemeSpacing? Spacing { get; set; }

    /// <summary>Colour the window borders and set the gaps of GlazeWM and komorebi (whichever has a config file).</summary>
    public bool Tiling { get; set; }

    /// <summary>Colour and font for the YASB status bar.</summary>
    public bool Bar { get; set; }

    public static readonly IReadOnlyList<string> CornerStyles = ["square", "rounded", "small_rounded"];

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static readonly IReadOnlyList<string> Fits = ["fill", "fit", "stretch", "center", "tile", "span"];

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._()-]{0,47}$")]
    private static partial Regex NamePattern();

    /// <summary>Where the user's own themes live; the model writes new ones here.</summary>
    public static string UserFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agent", "themes");

    /// <summary>Finds a theme by name (the user's folder first, then the built-in ones) or by full path.</summary>
    public static string Resolve(string nameOrPath, string? builtIn)
    {
        var text = nameOrPath.Trim().Trim('"');
        if (Path.IsPathFullyQualified(text))
            return File.Exists(text) ? text : throw new ThemeException($"{text} doesn't exist.");
        if (!NamePattern().IsMatch(text))
            throw new ThemeException($"'{nameOrPath}' isn't a theme name. Give a name from get_appearance's themes or a full path to a .json file.");

        foreach (var folder in new[] { UserFolder, builtIn }.OfType<string>())
        {
            var path = Path.Combine(folder, text.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? text : text + ".json");
            if (File.Exists(path))
                return path;
        }

        throw new ThemeException($"There's no theme called '{text}'. get_appearance lists the themes; new ones go in {UserFolder}.");
    }

    public static ThemeFile Load(string path)
    {
        ThemeFile? theme;
        try
        {
            theme = JsonSerializer.Deserialize<ThemeFile>(File.ReadAllText(path), Json);
        }
        catch (JsonException ex)
        {
            throw new ThemeException($"{Path.GetFileName(path)} isn't a valid theme: {ex.Message}");
        }

        if (theme is null)
            throw new ThemeException($"{Path.GetFileName(path)} is empty.");
        var problems = theme.Problems();
        return problems.Count == 0 ? theme : throw new ThemeException($"{Path.GetFileName(path)}: {string.Join(" ", problems)}");
    }

    /// <summary>Everything wrong with the theme, in plain words; empty when it can be applied.</summary>
    public List<string> Problems()
    {
        var problems = new List<string>();
        void Color(string field, string? value, bool required = false)
        {
            if (value is null)
            {
                if (required)
                    problems.Add($"{field} is required.");
            }
            else if (!ColorPattern().IsMatch(value))
            {
                problems.Add($"{field} must be a colour like #2E3440 (got '{value}').");
            }
        }

        if (!NamePattern().IsMatch(Name))
            problems.Add("name must be 1-48 letters, digits, spaces or ._()-.");
        if (Mode is not null and not "dark" and not "light")
            problems.Add("mode is dark or light.");

        Color("palette.accent", Palette.Accent, required: true);
        Color("palette.background", Palette.Background);
        Color("palette.surface", Palette.Surface);
        Color("palette.foreground", Palette.Foreground);
        Color("palette.muted", Palette.Muted);
        if (Palette.Ansi is { } ansi)
        {
            if (ansi.Count != 16)
                problems.Add("palette.ansi has 16 colours: black, red, green, yellow, blue, purple, cyan, white, then the bright versions.");
            for (var i = 0; i < ansi.Count; i++)
                Color($"palette.ansi[{i}]", ansi[i]);
        }

        if (Font is { } font)
        {
            if (string.IsNullOrWhiteSpace(font.Family) || font.Family.Length > 64)
                problems.Add("font.family is a font name such as Cascadia Code.");
            else if (!FontInstalled(font.Family) && !(Terminal && TerminalBundles(font.Family)))
                problems.Add($"The font '{font.Family}' isn't installed. Install it first (winget, or the font's own site) or pick an installed one.");
            if (font.Size is < 6 or > 32)
                problems.Add("font.size is 6 to 32 points.");
        }

        if (AccentOnTaskbar == true && Mode == "light")
            problems.Add("accentOnTaskbar needs dark mode; Windows doesn't allow it in light mode.");

        if (Wallpaper is { } wallpaper)
        {
            if ((wallpaper.Image is null) == (wallpaper.Color is null))
                problems.Add("wallpaper has either image (a full path) or color.");
            if (wallpaper.Image is { } image)
            {
                if (!Path.IsPathFullyQualified(image) || !File.Exists(image))
                    problems.Add($"wallpaper.image must be a full path to a picture that exists ('{image}').");
                else if (Path.GetExtension(image).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".bmp"))
                    problems.Add("wallpaper.image is a .jpg, .png or .bmp picture.");
            }

            Color("wallpaper.color", wallpaper.Color);
            if (!Fits.Contains(wallpaper.Fit))
                problems.Add($"wallpaper.fit is one of {string.Join(", ", Fits)}.");
        }

        if (Terminal && (Palette.Ansi is null || Palette.Background is null || Palette.Foreground is null))
            problems.Add("terminal needs palette.ansi, palette.background and palette.foreground.");

        if (Spacing is { } spacing)
        {
            if (spacing.Gap is < 0 or > 64)
                problems.Add("spacing.gap is 0 to 64 pixels.");
            if (spacing.Corners is { } corners && !CornerStyles.Contains(corners))
                problems.Add($"spacing.corners is one of {string.Join(", ", CornerStyles)}.");
            if (spacing.Border is < 0 or > 32)
                problems.Add("spacing.border is 0 to 32 pixels.");
        }

        if (Bar)
        {
            if (Palette.Background is null || Palette.Foreground is null)
                problems.Add("bar needs palette.background and palette.foreground.");
            if (Font is { Family.Length: > 0 } barFont && !FontInstalled(barFont.Family))
                problems.Add($"bar needs the font '{barFont.Family}' installed for every app (Terminal's own copy of Cascadia isn't enough). Install it, or pick an installed font such as Segoe UI.");
        }
        return problems;
    }

    /// <summary>True when Windows has a font family of that name, for everyone or for this user.</summary>
    public static bool FontInstalled(string family)
    {
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var fonts = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
            if (fonts?.GetValueNames().Any(n => FontFamilyOf(n).Equals(family, StringComparison.OrdinalIgnoreCase)
                || n.StartsWith(family + " ", StringComparison.OrdinalIgnoreCase)) == true)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Windows Terminal carries Cascadia Code and Cascadia Mono inside its own package, so it can use them
    /// without a system install. Other apps can't, which matters once a theme's font reaches them.
    /// </summary>
    public static bool TerminalBundles(string family) =>
        family.Equals("Cascadia Code", StringComparison.OrdinalIgnoreCase) || family.Equals("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
            ? Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", "Microsoft.WindowsTerminal_8wekyb3d8bbwe"))
            : false;

    /// <summary>"Cascadia Code Regular (TrueType)" and "Segoe UI Bold" both belong to their family; the registry name is all there is.</summary>
    internal static string FontFamilyOf(string registryName)
    {
        var name = registryName;
        var paren = name.IndexOf(" (", StringComparison.Ordinal);
        if (paren > 0)
            name = name[..paren];
        return name.Trim();
    }

    /// <summary>"#0078D4" as red, green and blue.</summary>
    public static (byte R, byte G, byte B) Rgb(string hex) =>
        (byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
         byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
         byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
}

public sealed class ThemeException(string message) : Exception(message);
