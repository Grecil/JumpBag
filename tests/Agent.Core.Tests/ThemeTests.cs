using System.Text.Json.Nodes;
using Agent.Core.Appearance;
using Agent.Engine;

namespace Agent.Core.Tests;

/// <summary>Theme files, the colours Windows stores, Windows Terminal's settings, and the theme pack's guards.</summary>
[Collection("theme writer")]
public sealed class ThemeTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-theme-tests", Guid.NewGuid().ToString("N"));

    public ThemeTests() => Directory.CreateDirectory(scratch);

    public void Dispose() => Directory.Delete(scratch, recursive: true);

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Agent.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    private static ThemeFile Valid() => new()
    {
        Name = "Test",
        Mode = "dark",
        Palette = new ThemePalette
        {
            Background = "#101010",
            Foreground = "#F0F0F0",
            Accent = "#0078D4",
            Ansi = Enumerable.Range(0, 16).Select(i => $"#{i:X2}{i:X2}{i:X2}").ToList(),
        },
        Terminal = true,
    };

    [Theory]
    [InlineData("ember")]
    [InlineData("fjord")]
    [InlineData("paper")]
    public void BuiltInThemesAreValid(string name) =>
        Assert.Empty(ThemeFile.Load(Path.Combine(Packs(), "theme", "themes", name + ".json")).Problems());

    [Fact]
    public void TheSkillsExampleThemeIsValid()
    {
        var skill = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Packs())!, "skill", "windows-ricing", "SKILL.md"));
        var json = System.Text.RegularExpressions.Regex.Match(skill, "(?s)```json\\r?\\n(.*?)```").Groups[1].Value;
        var path = Path.Combine(scratch, "dusk.json");
        File.WriteAllText(path, json);

        Assert.Equal("Dusk", ThemeFile.Load(path).Name);
    }

    [Fact]
    public void ExplainsWhatIsWrongWithATheme()
    {
        var theme = Valid();
        theme.Mode = "dim";
        theme.Palette.Accent = "blue";
        theme.Palette.Ansi = ["#000000"];
        theme.AccentOnTaskbar = true;
        theme.Wallpaper = new ThemeWallpaper { Image = @"C:\nope.jpg", Color = "#000000", Fit = "zoom" };

        var problems = string.Join("\n", theme.Problems());

        Assert.Contains("mode is dark or light", problems, StringComparison.Ordinal);
        Assert.Contains("palette.accent must be a colour", problems, StringComparison.Ordinal);
        Assert.Contains("palette.ansi has 16 colours", problems, StringComparison.Ordinal);
        Assert.Contains("either image", problems, StringComparison.Ordinal);
        Assert.Contains("wallpaper.fit", problems, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesTheAccentOnTheTaskbarInLightMode()
    {
        var theme = Valid();
        theme.Mode = "light";
        theme.AccentOnTaskbar = true;

        Assert.Contains(theme.Problems(), p => p.Contains("needs dark mode", StringComparison.Ordinal));
    }

    [Fact]
    public void RefusesUnknownFieldsSoTyposAreNotIgnored()
    {
        var path = Path.Combine(scratch, "typo.json");
        File.WriteAllText(path, """{ "name": "Typo", "palette": { "accent": "#000000" }, "acent": "#111111" }""");

        Assert.Throws<ThemeException>(() => ThemeFile.Load(path));
    }

    [Theory]
    [InlineData(@"..\..\Windows\win")]
    [InlineData("a/b")]
    public void RefusesThemeNamesThatAreReallyPaths(string name) =>
        Assert.Throws<ThemeException>(() => ThemeFile.Resolve(name, null));

    [Fact]
    public void StoresColoursTheWayWindowsDoes()
    {
        // Windows' own default blue: AccentColorMenu 0xFFD47800, shown as #0078D4.
        Assert.Equal(0xFFD47800u, ThemeWriter.Abgr("#0078D4"));
        Assert.Equal("#0078D4", AppearanceCollector.Hex(unchecked((int)0xFFD47800u)));

        var palette = ThemeWriter.AccentPalette("#0078D4");
        Assert.Equal(32, palette.Length);
        Assert.Equal(new byte[] { 0x00, 0x78, 0xD4, 0 }, palette[12..16]); // the accent sits in the middle
        Assert.True(palette[0] > palette[12] && palette[24] < palette[12] + 1); // lighter first, darker last
    }

    [Fact]
    public void AddsTheSchemeToWindowsTerminalOnceAndPointsTheDefaultsAtIt()
    {
        var path = Path.Combine(scratch, "settings.json");
        File.WriteAllText(path, """
            {
                // a comment
                "profiles": { "defaults": { }, "list": [] },
                "schemes": [ { "name": "Campbell" } ],
            }
            """);
        var theme = Valid();
        theme.Font = new ThemeFont { Family = "Consolas", Size = 12 };

        ThemeWriter.WriteTerminal(theme, path);
        ThemeWriter.WriteTerminal(theme, path);

        var settings = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(["Campbell", "Agent - Test"], settings["schemes"]!.AsArray().Select(s => s!["name"]!.ToString()));
        Assert.Equal("#0F0F0F", settings["schemes"]![1]!["brightWhite"]!.ToString());
        Assert.Equal("Agent - Test", settings["profiles"]!["defaults"]!["colorScheme"]!.ToString());
        Assert.Equal("Consolas", settings["profiles"]!["defaults"]!["font"]!["face"]!.ToString());
    }

    [Fact]
    public void RefusesAThemeThatDoesNotExistBeforeAnythingChanges()
    {
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());

        var run = engine.Run("theme.apply", new Dictionary<string, string> { ["theme"] = "no-such-theme" }, new RunRequest { Approved = true });

        Assert.Equal(Outcomes.PreconditionFailed, run.Outcome);
        Assert.True(run.Error!.Contains("no theme called", StringComparison.Ordinal), run.Error);
    }

    [Fact]
    public void ChecksABuiltInThemeInTheEnginesSession()
    {
        // Runs Set-DesktopTheme -Operation Check through the pack, which finds the themes via $PackFolder.
        using var session = new ScriptSession();
        var script = Path.Combine(Packs(), "theme", "actions", "theme.ps1");

        var result = session.Invoke(script, "CanApply", new Dictionary<string, object?> { ["Theme"] = "fjord" }, ["Join-Path", "Set-DesktopTheme"]);

        Assert.Equal(true, Assert.Single(result));
    }

    [Fact]
    public void ReportsThisPc()
    {
        var report = AppearanceCollector.Collect(Path.Combine(Packs(), "theme", "themes"), cpuSampleMs: 0);

        Assert.Matches("^#[0-9A-F]{6}$", report.Accent!);
        Assert.Contains(report.Themes, t => t.Name == "fjord" && t.Source == "built-in" && t.Problems.Count == 0);
        Assert.Contains(report.Tools, t => t.Name == "Rainmeter" && t.WingetId == "Rainmeter.Rainmeter");
    }
}
