using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Agent.Core.Appearance;

/// <summary>
/// Where the bar and tiling tools keep their configuration, and the edits a theme makes to it. Only
/// colours, gaps, borders, corners and fonts change; keybindings, workspaces, widgets and rules are
/// the user's and are never touched. Undo restores each file's text exactly.
/// </summary>
public static class RiceConfigs
{
    public const string BlockStart = "/* agent theme: start";
    public const string BlockEnd = "/* agent theme: end */";

    /// <summary>For tests: a home folder to use instead of the user's, ignoring the tools' environment variables.</summary>
    public static string? HomeOverride { get; set; }

    private static string Home => HomeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string? Env(string name) => HomeOverride is null && Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    /// <summary>GlazeWM: %USERPROFILE%\.glzr\glazewm\config.yaml, or GLAZEWM_CONFIG_PATH.</summary>
    public static string GlazeWm => Env("GLAZEWM_CONFIG_PATH") ?? Path.Combine(Home, ".glzr", "glazewm", "config.yaml");

    /// <summary>komorebi: komorebi.json in %USERPROFILE%, or KOMOREBI_CONFIG_HOME.</summary>
    public static string Komorebi => Path.Combine(Env("KOMOREBI_CONFIG_HOME") ?? Home, "komorebi.json");

    /// <summary>YASB: styles.css in %USERPROFILE%\.config\yasb, or YASB_CONFIG_HOME.</summary>
    public static string Yasb => Path.Combine(Env("YASB_CONFIG_HOME") ?? Path.Combine(Home, ".config", "yasb"), "styles.css");

    public static IEnumerable<string> All => [GlazeWm, Komorebi, Yasb];

    // ----- GlazeWM -----

    public static string ThemeGlazeWm(string yaml, ThemeFile theme)
    {
        var p = theme.Palette;
        yaml = SetYaml(yaml, ["window_effects", "focused_window", "border", "enabled"], "true");
        yaml = SetYaml(yaml, ["window_effects", "focused_window", "border", "color"], Quote(p.Accent));
        yaml = SetYaml(yaml, ["window_effects", "other_windows", "border", "color"], Quote(p.Muted ?? p.Surface ?? p.Background ?? p.Accent));
        if (theme.Spacing is { } spacing)
        {
            var gap = Quote($"{spacing.Gap}px");
            yaml = SetYaml(yaml, ["gaps", "inner_gap"], gap);
            // The top edge usually makes room for a bar, so it stays as the user set it.
            foreach (var side in new[] { "right", "bottom", "left" })
                yaml = SetYaml(yaml, ["gaps", "outer_gap", side], gap);
            if (spacing.Corners is { } corners)
            {
                foreach (var which in new[] { "focused_window", "other_windows" })
                {
                    yaml = SetYaml(yaml, ["window_effects", which, "corner_style", "enabled"], "true");
                    yaml = SetYaml(yaml, ["window_effects", which, "corner_style", "style"], Quote(corners));
                }
            }
        }

        return yaml;
    }

    private static string Quote(string value) => $"'{value}'";

    /// <summary>
    /// Replaces the value of one key in block-style YAML, found by its full path, keeping the line's
    /// indentation, any comment after it and every other line as it was. Throws when the key isn't there,
    /// so a config of an unexpected shape is refused rather than guessed at.
    /// </summary>
    public static string SetYaml(string text, IReadOnlyList<string> path, string value)
    {
        var lines = text.Split('\n');
        var stack = new List<(int Indent, string Key)>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var content = line.TrimStart(' ');
            if (content.Length == 0 || content.StartsWith('#'))
                continue;
            var indent = line.Length - content.Length;
            while (stack.Count > 0 && stack[^1].Indent >= indent)
                stack.RemoveAt(stack.Count - 1);
            if (content.StartsWith('-'))
                continue; // list items: the keys a theme sets are never inside lists

            var colon = content.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
                continue;
            var key = content[..colon].Trim().Trim('\'', '"');
            var rest = content[(colon + 1)..];

            if (stack.Count == path.Count - 1 && key == path[^1] && stack.Select(s => s.Key).SequenceEqual(path.Take(path.Count - 1)))
            {
                var comment = CommentOf(rest);
                lines[i] = new string(' ', indent) + key + ": " + value + (comment is null ? "" : " " + comment) + (lines[i].EndsWith('\r') ? "\r" : "");
                return string.Join('\n', lines);
            }

            var own = CommentOf(rest) is { } note ? rest[..rest.IndexOf(note, StringComparison.Ordinal)] : rest;
            if (own.Trim().Length == 0)
                stack.Add((indent, key)); // a key with nothing after it holds the keys below it
        }

        throw new ThemeException($"The config has no '{string.Join(".", path)}' setting where it was expected. It may be from another version; the theme leaves it alone rather than guess.");
    }

    /// <summary>The "# ..." comment after a value, outside quotes; null when there is none.</summary>
    private static string? CommentOf(string rest)
    {
        var quote = '\0';
        for (var i = 0; i < rest.Length; i++)
        {
            var c = rest[i];
            if (quote != '\0')
            {
                if (c == quote)
                    quote = '\0';
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (c == '#' && (i == 0 || char.IsWhiteSpace(rest[i - 1])))
            {
                return rest[i..];
            }
        }

        return null;
    }

    // ----- komorebi -----

    public static string ThemeKomorebi(string json, ThemeFile theme)
    {
        var options = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var config = JsonNode.Parse(json, documentOptions: options) as JsonObject
            ?? throw new ThemeException("komorebi.json isn't a JSON object.");
        if (config.ContainsKey("theme"))
            throw new ThemeException("komorebi.json uses a named \"theme\", which overrides border colours. Remove the \"theme\" entry to let this theme colour the borders, or leave tiling out of the theme.");

        var p = theme.Palette;
        var ansi = p.Ansi;
        config["border"] = true;
        config["border_colours"] = new JsonObject
        {
            ["single"] = p.Accent,
            ["stack"] = ansi?[2] ?? p.Accent,
            ["monocle"] = ansi?[5] ?? p.Accent,
            ["floating"] = ansi?[3] ?? p.Accent,
            ["unfocused"] = p.Muted ?? p.Surface ?? p.Background ?? p.Accent,
        };
        if (theme.Spacing is { } spacing)
        {
            config["default_workspace_padding"] = spacing.Gap;
            config["default_container_padding"] = spacing.Gap;
            if (spacing.Border is { } border)
                config["border_width"] = border;
        }

        return config.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    // ----- YASB -----

    /// <summary>
    /// Adds (or replaces) a marked block at the end of styles.css. Later rules win, so the user's own
    /// layout stays and only colours and the font change. YASB reloads the file when it changes.
    /// </summary>
    public static string ThemeYasb(string css, ThemeFile theme)
    {
        var p = theme.Palette;
        var block = new StringBuilder();
        block.AppendLine(CultureInfo.InvariantCulture, $"{BlockStart} \"{theme.Name}\" (written by theme.apply; undo removes it) */");
        if (theme.Font is { } font)
        {
            var px = (int)Math.Round(font.Size * 4 / 3);
            block.AppendLine(CultureInfo.InvariantCulture, $"* {{ font-family: '{font.Family}'; font-size: {px}px; }}");
        }

        block.AppendLine(CultureInfo.InvariantCulture, $".yasb-bar {{ background-color: {p.Background}; }}");
        block.AppendLine(CultureInfo.InvariantCulture, $".yasb-bar .label, .yasb-bar .icon {{ color: {p.Foreground}; }}");
        block.AppendLine(CultureInfo.InvariantCulture, $".yasb-bar .widget-container {{ background-color: {p.Surface ?? p.Background}; }}");
        block.AppendLine(CultureInfo.InvariantCulture, $".yasb-bar .active, .yasb-bar .active .label {{ color: {p.Accent}; }}");
        block.AppendLine(CultureInfo.InvariantCulture, $".context-menu, .tooltip {{ background-color: {p.Surface ?? p.Background}; color: {p.Foreground}; border: 1px solid {p.Muted ?? p.Accent}; }}");
        block.Append(BlockEnd);

        var without = RemoveBlock(css).TrimEnd();
        return (without.Length == 0 ? "" : without + Environment.NewLine + Environment.NewLine) + block + Environment.NewLine;
    }

    public static string RemoveBlock(string css)
    {
        var start = css.IndexOf(BlockStart, StringComparison.Ordinal);
        if (start < 0)
            return css;
        var end = css.IndexOf(BlockEnd, start, StringComparison.Ordinal);
        return end < 0 ? css : css[..start] + css[(end + BlockEnd.Length)..].TrimStart('\r', '\n');
    }

    /// <summary>True when the file shows the theme (for verify).</summary>
    public static bool Shows(string path, string text, ThemeFile theme) => Path.GetFileName(path) switch
    {
        "styles.css" => text.Contains($"{BlockStart} \"{theme.Name}\"", StringComparison.Ordinal),
        "komorebi.json" => JsonNode.Parse(text)?["border_colours"]?["single"]?.ToString() == theme.Palette.Accent,
        _ => text.Contains(Quote(theme.Palette.Accent), StringComparison.Ordinal),
    };
}
