using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Agent.Core.Appearance;

public sealed record WallpaperInfo(string Kind, string? Picture, string? Fit, string? Color);

public sealed record TerminalInfo
{
    public bool SettingsFound { get; init; }
    public string? ColorScheme { get; init; }
    public string? Font { get; init; }
    public double? FontSize { get; init; }
    public List<string> Schemes { get; init; } = [];
}

public sealed record ThemeInfo(string Name, string Source, string? Description, List<string> Problems);

/// <summary>A ricing tool: whether it's installed and, while it runs, what it costs.</summary>
public sealed record RicingTool
{
    public string Name { get; init; } = "";
    public string What { get; init; } = "";
    public string WingetId { get; init; } = "";
    public bool Installed { get; init; }
    public bool Running { get; init; }

    /// <summary>Private memory of all its processes, in MB.</summary>
    public double? MemoryMb { get; init; }

    /// <summary>Share of the whole CPU over a short sample.</summary>
    public double? CpuPercent { get; init; }

    /// <summary>For tools a theme can colour (GlazeWM, komorebi, YASB): whether their config file exists yet.</summary>
    public bool? ConfigFound { get; init; }
}

public sealed record AppearanceReport
{
    public string AppsMode { get; init; } = "";
    public string WindowsMode { get; init; } = "";
    public string? Accent { get; init; }
    public bool AccentFromWallpaper { get; init; }
    public bool AccentOnTaskbar { get; init; }
    public bool AccentOnTitleBars { get; init; }
    public bool Transparency { get; init; }
    public WallpaperInfo Wallpaper { get; init; } = new("picture", null, null, null);
    public string? CursorScheme { get; init; }
    public TerminalInfo? Terminal { get; init; }
    public List<ThemeInfo> Themes { get; init; } = [];
    public List<RicingTool> Tools { get; init; } = [];
    public double RicingMemoryMb { get; init; }
    public double RicingCpuPercent { get; init; }
    public List<string> Findings { get; init; } = [];
}

/// <summary>How Windows looks now, the themes ready to apply, and the ricing tools with their running cost. Read-only.</summary>
public static class AppearanceCollector
{
    private static readonly (string Name, string What, string Winget, string[] Processes, string Uninstall)[] Known =
    [
        ("Rainmeter", "desktop widgets (skins)", "Rainmeter.Rainmeter", ["Rainmeter"], "Rainmeter"),
        ("Windhawk", "mods for Windows' own UI (taskbar, Start, Explorer)", "RamenSoftware.Windhawk", ["windhawk"], "Windhawk"),
        ("GlazeWM", "tiling window manager", "glzr-io.glazewm", ["glazewm"], "GlazeWM"),
        ("komorebi", "tiling window manager", "LGUG2Z.komorebi", ["komorebi", "komorebi-bar"], "komorebi"),
        ("Zebar", "status bar", "glzr-io.zebar", ["zebar"], "Zebar"),
        ("YASB", "status bar", "AmN.yasb", ["yasb"], "yasb"),
        ("Flow Launcher", "app launcher", "Flow-Launcher.Flow-Launcher", ["Flow.Launcher"], "Flow Launcher"),
        ("TranslucentTB", "transparent taskbar", "CharlesMilette.TranslucentTB", ["TranslucentTB"], "TranslucentTB"),
        ("Lively Wallpaper", "animated wallpapers", "rocksdanister.LivelyWallpaper", ["Lively"], "Lively Wallpaper"),
        ("Nilesoft Shell", "right-click menu", "Nilesoft.Shell", [], "Nilesoft Shell"),
        ("PowerToys", "Microsoft's utilities (FancyZones, Run)", "Microsoft.PowerToys", ["PowerToys"], "PowerToys"),
    ];

    public static AppearanceReport Collect(string? builtInThemes = null, int cpuSampleMs = 500)
    {
        using var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        using var accent = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        using var dwm = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
        using var desktop = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
        using var cursors = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");

        var tools = Tools(cpuSampleMs);
        var report = new AppearanceReport
        {
            AppsMode = personalize?.GetValue("AppsUseLightTheme") is 0 ? "dark" : "light",
            WindowsMode = personalize?.GetValue("SystemUsesLightTheme") is 0 ? "dark" : "light",
            Accent = accent?.GetValue("AccentColorMenu") is int abgr ? Hex(abgr) : null,
            AccentFromWallpaper = desktop?.GetValue("AutoColorization") is "1" or 1,
            AccentOnTaskbar = personalize?.GetValue("ColorPrevalence") is 1,
            AccentOnTitleBars = dwm?.GetValue("ColorPrevalence") is 1,
            Transparency = personalize?.GetValue("EnableTransparency") is not 0,
            Wallpaper = Wallpaper(desktop),
            CursorScheme = cursors?.GetValue("") as string,
            Terminal = Terminal(),
            Themes = Themes(builtInThemes),
            Tools = tools,
            RicingMemoryMb = Math.Round(tools.Sum(t => t.MemoryMb ?? 0), 1),
            RicingCpuPercent = Math.Round(tools.Sum(t => t.CpuPercent ?? 0), 1),
        };
        return report with { Findings = Findings(report) };
    }

    /// <summary>0xAABBGGRR as #RRGGBB.</summary>
    internal static string Hex(int abgr)
    {
        var value = unchecked((uint)abgr);
        return $"#{value & 0xFF:X2}{(value >> 8) & 0xFF:X2}{(value >> 16) & 0xFF:X2}";
    }

    private static WallpaperInfo Wallpaper(RegistryKey? desktop)
    {
        using var wallpapers = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers");
        var kind = wallpapers?.GetValue("BackgroundType") switch { 1 => "color", 2 => "slideshow", 3 => "spotlight", _ => "picture" };
        var picture = desktop?.GetValue("Wallpaper") as string;
        if (kind == "picture" && string.IsNullOrEmpty(picture))
            kind = "color";
        using var colors = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
        var color = colors?.GetValue("Background") is string rgb && rgb.Split(' ') is [var r, var g, var b]
            && byte.TryParse(r, out var rr) && byte.TryParse(g, out var gg) && byte.TryParse(b, out var bb)
            ? $"#{rr:X2}{gg:X2}{bb:X2}"
            : null;
        var fit = (desktop?.GetValue("WallpaperStyle") as string, desktop?.GetValue("TileWallpaper") as string) switch
        {
            (_, "1") => "tile",
            ("6", _) => "fit",
            ("2", _) => "stretch",
            ("0", _) => "center",
            ("22", _) => "span",
            _ => "fill",
        };
        return new WallpaperInfo(kind, kind == "picture" ? picture : null, kind == "picture" ? fit : null, kind == "color" ? color : null);
    }

    private static TerminalInfo? Terminal()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var path = Path.Combine(local, "Packages", "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "LocalState", "settings.json");
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            return null;
        if (!File.Exists(path))
            return new TerminalInfo { SettingsFound = false };
        try
        {
            var settings = JsonNode.Parse(File.ReadAllText(path), documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var defaults = settings?["profiles"]?["defaults"];
            return new TerminalInfo
            {
                SettingsFound = true,
                ColorScheme = defaults?["colorScheme"]?.ToString(),
                Font = defaults?["font"]?["face"]?.ToString(),
                FontSize = defaults?["font"]?["size"]?.GetValue<double>(),
                Schemes = (settings?["schemes"] as JsonArray)?.Select(s => s?["name"]?.ToString()).OfType<string>().ToList() ?? [],
            };
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or IOException)
        {
            return new TerminalInfo { SettingsFound = true };
        }
    }

    public static List<ThemeInfo> Themes(string? builtInThemes)
    {
        var themes = new List<ThemeInfo>();
        foreach (var (folder, source) in new[] { (ThemeFile.UserFolder, "yours"), (builtInThemes, "built-in") })
        {
            if (folder is null || !Directory.Exists(folder))
                continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (themes.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    continue; // a theme of yours with the same name wins
                try
                {
                    var theme = ThemeFile.Load(file);
                    themes.Add(new ThemeInfo(name, source, theme.Description, []));
                }
                catch (ThemeException ex)
                {
                    themes.Add(new ThemeInfo(name, source, null, [ex.Message]));
                }
            }
        }

        return themes;
    }

    private static List<RicingTool> Tools(int sampleMs)
    {
        var installed = InstalledNames();
        var processes = Known.ToDictionary(k => k.Name, k => k.Processes.SelectMany(Process.GetProcessesByName).ToList());
        var cpuBefore = processes.ToDictionary(p => p.Key, p => p.Value.Sum(CpuMs));
        var anyRunning = processes.Values.Any(list => list.Count > 0);
        if (anyRunning && sampleMs > 0)
            Thread.Sleep(sampleMs);

        var tools = new List<RicingTool>();
        foreach (var (name, what, winget, _, uninstall) in Known)
        {
            var running = processes[name];
            var isInstalled = running.Count > 0 || installed.Any(n => n.StartsWith(uninstall, StringComparison.OrdinalIgnoreCase));
            double? memory = running.Count > 0 ? Math.Round(running.Sum(Memory) / 1048576.0, 1) : null;
            double? cpu = running.Count > 0 && sampleMs > 0
                ? Math.Round((running.Sum(CpuMs) - cpuBefore[name]) / sampleMs / Environment.ProcessorCount * 100, 1)
                : null;
            var config = name switch { "GlazeWM" => RiceConfigs.GlazeWm, "komorebi" => RiceConfigs.Komorebi, "YASB" => RiceConfigs.Yasb, _ => null };
            tools.Add(new RicingTool
            {
                Name = name, What = what, WingetId = winget, Installed = isInstalled, Running = running.Count > 0, MemoryMb = memory, CpuPercent = cpu,
                ConfigFound = config is null ? null : File.Exists(config),
            });
            foreach (var process in running)
                process.Dispose();
        }

        return tools;

        static double CpuMs(Process p)
        {
            try
            {
                p.Refresh();
                return p.TotalProcessorTime.TotalMilliseconds;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return 0;
            }
        }

        static long Memory(Process p)
        {
            try
            {
                return p.PrivateMemorySize64;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return 0;
            }
        }
    }

    private static List<string> InstalledNames()
    {
        var names = new List<string>();
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Registry64) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null)
                continue;
            foreach (var sub in uninstall.GetSubKeyNames())
            {
                using var key = uninstall.OpenSubKey(sub);
                if (key?.GetValue("DisplayName") is string name)
                    names.Add(name);
            }
        }

        return names;
    }

    internal static List<string> Findings(AppearanceReport report)
    {
        var findings = new List<string>();
        if (report.AccentFromWallpaper)
            findings.Add("The accent colour is picked from the wallpaper, so it changes with the wallpaper. Applying a theme turns that off.");
        if (report.AccentOnTaskbar && report.WindowsMode == "light")
            findings.Add("The accent on Start and the taskbar only shows in dark mode.");
        if (report.Wallpaper.Kind is "slideshow" or "spotlight")
            findings.Add($"The background is a {report.Wallpaper.Kind}; a theme with a wallpaper is refused until it is a picture or a colour, because undo couldn't bring the {report.Wallpaper.Kind} back.");
        foreach (var theme in report.Themes.Where(t => t.Problems.Count > 0))
            findings.Add($"The theme '{theme.Name}' can't be applied: {string.Join(" ", theme.Problems)}");
        var heavy = report.Tools.Where(t => t.MemoryMb > 300).Select(t => $"{t.Name} ({t.MemoryMb} MB)").ToList();
        if (heavy.Count > 0)
            findings.Add($"Heavy ricing tools running: {string.Join(", ", heavy)}.");
        return findings;
    }
}
