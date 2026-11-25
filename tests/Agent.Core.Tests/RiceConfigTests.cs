using System.Text.Json.Nodes;
using Agent.Core.Appearance;
using Agent.Engine;

namespace Agent.Core.Tests;

/// <summary>Theming GlazeWM, komorebi and YASB configs: only colours, gaps, borders and fonts change, and undo restores each file exactly.</summary>
[Collection("theme writer")]
public sealed class RiceConfigTests : IDisposable
{
    // Shaped like GlazeWM v3's config (sections, nesting, quoting and comments), written for these tests.
    private const string GlazeWm = """
        general:
          # Commands to run when the WM starts.
          startup_commands: []

        gaps:
          scale_with_dpi: true
          inner_gap: '20px'
          outer_gap:
            top: '60px'
            right: '20px'
            bottom: '20px'
            left: '20px'

        window_effects:
          focused_window:
            border:
              enabled: true
              color: '#8dbcff' # Windows 11 only.
            corner_style:
              enabled: false
              style: 'square'
          other_windows:
            border:
              enabled: true
              color: '#a1a1a1'
            corner_style:
              enabled: false
              style: 'square'

        keybindings:
          - commands: ['focus --direction left']
            bindings: ['alt+h']
          - commands: ['wm-reload-config']
            bindings: ['alt+shift+r']
        """;

    private readonly string home = Path.Combine(Path.GetTempPath(), "agent-rice-tests", Guid.NewGuid().ToString("N"));

    public RiceConfigTests() => Directory.CreateDirectory(home);

    public void Dispose()
    {
        RiceConfigs.HomeOverride = null;
        ThemeWriter.TerminalOverride = null;
        ThemeWriter.Quiet = false;
        Directory.Delete(home, recursive: true);
    }

    private static ThemeFile Theme() => new()
    {
        Name = "Test",
        Palette = new ThemePalette
        {
            Background = "#101010",
            Surface = "#202020",
            Foreground = "#F0F0F0",
            Muted = "#555555",
            Accent = "#0078D4",
            Ansi = Enumerable.Range(0, 16).Select(i => $"#{i:X2}{i:X2}{i:X2}").ToList(),
        },
        Font = new ThemeFont { Family = "Segoe UI", Size = 9 },
        Spacing = new ThemeSpacing { Gap = 8, Corners = "rounded", Border = 4 },
        Tiling = true,
        Bar = true,
    };

    [Fact]
    public void ChangesOneYamlValueByItsPathAndNothingElse()
    {
        var yaml = GlazeWm.Replace("\n", "\r\n", StringComparison.Ordinal);

        var edited = RiceConfigs.SetYaml(yaml, ["window_effects", "focused_window", "border", "color"], "'#0078d4'");

        var changed = yaml.Split("\r\n").Zip(edited.Split("\r\n")).Where(pair => pair.First != pair.Second).ToList();
        var line = Assert.Single(changed);
        Assert.Equal("      color: '#0078d4' # Windows 11 only.", line.Second); // comment and CRLF kept
        Assert.Contains("      color: '#a1a1a1'", edited, StringComparison.Ordinal); // the same key elsewhere is untouched
    }

    [Fact]
    public void RefusesAConfigWithoutTheExpectedKey()
    {
        var ex = Assert.Throws<ThemeException>(() => RiceConfigs.SetYaml(GlazeWm, ["window_effects", "focused_window", "border", "width"], "'2px'"));

        Assert.Contains("window_effects.focused_window.border.width", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemesGlazeWmBordersGapsAndCornersButNotTheTopGap()
    {
        var edited = RiceConfigs.ThemeGlazeWm(GlazeWm, Theme());

        Assert.Contains("      color: '#0078D4' # Windows 11 only.", edited, StringComparison.Ordinal);
        Assert.Contains("      color: '#555555'", edited, StringComparison.Ordinal);
        Assert.Contains("  inner_gap: '8px'", edited, StringComparison.Ordinal);
        Assert.Contains("    top: '60px'", edited, StringComparison.Ordinal);
        Assert.Contains("    left: '8px'", edited, StringComparison.Ordinal);
        Assert.Contains("      style: 'rounded'", edited, StringComparison.Ordinal);
        Assert.Contains("bindings: ['alt+shift+r']", edited, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemesKomorebiBordersAndPadding()
    {
        var json = """{ "border": false, "border_colours": { "single": "#42a5f5" }, "default_workspace_padding": 10, "app_specific_configuration_path": "x.json" }""";

        var config = JsonNode.Parse(RiceConfigs.ThemeKomorebi(json, Theme()))!;

        Assert.Equal("#0078D4", config["border_colours"]!["single"]!.ToString());
        Assert.Equal("#555555", config["border_colours"]!["unfocused"]!.ToString());
        Assert.Equal(8, config["default_container_padding"]!.GetValue<int>());
        Assert.Equal(4, config["border_width"]!.GetValue<int>());
        Assert.Equal("x.json", config["app_specific_configuration_path"]!.ToString());
    }

    [Fact]
    public void RefusesAKomorebiConfigWithANamedTheme() =>
        Assert.Throws<ThemeException>(() => RiceConfigs.ThemeKomorebi("""{ "theme": { "palette": "Catppuccin", "name": "Mocha" } }""", Theme()));

    [Fact]
    public void AddsOneYasbBlockAndReplacesItOnTheNextTheme()
    {
        const string css = ".yasb-bar { padding: 0 4px; }\n";

        var once = RiceConfigs.ThemeYasb(css, Theme());
        var other = Theme();
        other.Name = "Other";
        var twice = RiceConfigs.ThemeYasb(once, other);

        Assert.StartsWith(".yasb-bar { padding: 0 4px; }", twice, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(twice, System.Text.RegularExpressions.Regex.Escape(RiceConfigs.BlockStart)));
        Assert.Contains("\"Other\"", twice, StringComparison.Ordinal);
        Assert.Contains("font-family: 'Segoe UI'; font-size: 12px;", twice, StringComparison.Ordinal);
        Assert.Equal(css.TrimEnd(), RiceConfigs.RemoveBlock(twice).TrimEnd());
    }

    [Fact]
    public void UndoPutsEveryConfigBackExactlyAndDeletesOnesTheThemeCreated()
    {
        RiceConfigs.HomeOverride = home;
        ThemeWriter.Quiet = true;
        ThemeWriter.TerminalOverride = Path.Combine(home, "terminal-settings.json"); // never the real Terminal file
        File.WriteAllText(ThemeWriter.TerminalOverride, "{}");
        var glaze = RiceConfigs.GlazeWm;
        Directory.CreateDirectory(Path.GetDirectoryName(glaze)!);
        File.WriteAllText(glaze, GlazeWm);
        Directory.CreateDirectory(Path.GetDirectoryName(RiceConfigs.Yasb)!); // YASB installed, no styles.css yet
        var saved = ThemeWriter.State();

        foreach (var (path, text) in ThemeWriter.ConfigEdits(Theme()))
            File.WriteAllText(path, text);
        Assert.True(File.Exists(RiceConfigs.Yasb));

        ThemeWriter.Restore(saved);

        Assert.Equal(GlazeWm, File.ReadAllText(glaze));
        Assert.False(File.Exists(RiceConfigs.Yasb));
        Assert.False(File.Exists(RiceConfigs.Komorebi));
    }

    [Fact]
    public void RefusesTilingWhenNoWindowManagerHasAConfig()
    {
        RiceConfigs.HomeOverride = home;

        var ex = Assert.Throws<ThemeException>(() => ThemeWriter.ConfigEdits(Theme()));

        Assert.Contains("No tiling window manager config", ex.Message, StringComparison.Ordinal);
    }
}
