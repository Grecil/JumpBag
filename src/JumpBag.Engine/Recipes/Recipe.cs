using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using JumpBag.Core;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace JumpBag.Engine.Recipes;

/// <summary>
/// A recipe: a machine's settings as code, in recipe.yaml. Each step is a JumpBag action with its parameters, a
/// command (exec) or a PowerShell script (ps). Commands and scripts may name the recipe's own folder as {recipe}, for
/// files kept beside recipe.yaml. A recipe is shared as a git repository.
/// </summary>
public sealed class Recipe
{
    public const string FileName = "recipe.yaml";

    /// <summary>The format version: 1.</summary>
    public int Format { get; set; } = 1;

    public string Title { get; set; } = "";

    public string? Description { get; set; }

    public List<RecipeStep> Steps { get; set; } = [];

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithDuplicateKeyChecking()
        .Build();

    /// <summary>Reads and checks a recipe.yaml. Throws <see cref="RecipeException"/> with what's wrong and where.</summary>
    public static Recipe Parse(string yaml, string source)
    {
        Recipe? recipe;
        try
        {
            recipe = Deserializer.Deserialize<Recipe>(yaml);
        }
        catch (YamlException ex)
        {
            var message = ex.InnerException?.Message ?? ex.Message;
            throw new RecipeException($"{source}, line {ex.Start.Line}: {message}");
        }

        if (recipe is null)
            throw new RecipeException($"{source} is empty.");
        recipe.Steps ??= [];
        if (recipe.Format != 1)
            throw new RecipeException($"{source} is recipe format {recipe.Format}; this JumpBag reads format 1. Update JumpBag.");

        var problems = new List<string>();
        for (var i = 0; i < recipe.Steps.Count; i++)
        {
            var step = recipe.Steps[i] ?? new RecipeStep();
            recipe.Steps[i] = step;
            step.Params ??= [];
            var kinds = new[] { step.Action is not null, step.Exec is not null, step.Ps is not null }.Count(k => k);
            if (kinds != 1)
                problems.Add($"step {i + 1}: give exactly one of action, exec or ps.");
            else if (step.Exec is { } exec && (exec.Count == 0 || string.IsNullOrWhiteSpace(exec[0]) || exec.Any(a => a is null)))
                problems.Add($"step {i + 1}: exec is a list: the program, then each argument.");
            else if (step.Ps is { } ps && string.IsNullOrWhiteSpace(ps))
                problems.Add($"step {i + 1}: ps is empty.");
            foreach (var name in step.Params.Where(p => p.Value is null).Select(p => p.Key))
                problems.Add($"step {i + 1}: {name} has no value. Write \"\" for an empty one.");
            if (step.Action is null && step.Params.Count > 0)
                problems.Add($"step {i + 1}: params go with an action; a command's arguments are part of exec.");
            if (step.Action is not null && (step.Check is not null || step.CheckPs is not null))
                problems.Add($"step {i + 1}: an action checks itself; check and check_ps are for exec and ps steps.");
            if (step.Check is not null && step.CheckPs is not null)
                problems.Add($"step {i + 1}: give check or check_ps, not both.");
            if (step.Check is { } check && (check.Count == 0 || string.IsNullOrWhiteSpace(check[0]) || check.Any(a => a is null)))
                problems.Add($"step {i + 1}: check is a list: the program, then each argument.");
            if (step.CheckPs is { } checkPs && string.IsNullOrWhiteSpace(checkPs))
                problems.Add($"step {i + 1}: check_ps is empty.");
        }

        if (problems.Count > 0)
            throw new RecipeException($"{source}: {string.Join(" ", problems)}");
        return recipe;
    }

    /// <summary>The recipe as YAML: one step per action or command, with a short header saying how to use it.</summary>
    public string ToYaml()
    {
        var yaml = new StringBuilder();
        yaml.AppendLine($"# JumpBag recipe. 'jumpbag recipe show <folder>' prints every step and command before anything runs;");
        yaml.AppendLine("# 'jumpbag recipe drift <folder>' lists what on a PC no longer matches; 'jumpbag recipe apply <folder>' runs it.");
        yaml.AppendLine("# Steps run in order. An exec or ps step runs every time unless it has a check (check: a command,");
        yaml.AppendLine("# check_ps: a script whose last output is true) when it's already done. This folder is {recipe} in exec");
        yaml.AppendLine("# and check, and $Recipe in scripts.");
        yaml.AppendLine("format: 1");
        yaml.AppendLine($"title: {Scalar(Title, 0)}");
        if (!string.IsNullOrWhiteSpace(Description))
            yaml.AppendLine($"description: {Scalar(Description, 2)}");
        yaml.AppendLine(Steps.Count == 0 ? "steps: []" : "steps:");
        foreach (var step in Steps)
        {
            if (step.Note is { } note)
            {
                foreach (var line in note.Split('\n'))
                    yaml.AppendLine($"  # {VisibleText.Line(line.TrimEnd())}");
            }

            var lines = new StringBuilder();
            if (step.Action is { } action)
            {
                lines.AppendLine($"- action: {Scalar(action, 4)}");
                if (step.Params.Count > 0)
                {
                    lines.AppendLine("  params:");
                    foreach (var (name, value) in step.Params.OrderBy(p => p.Key, StringComparer.Ordinal))
                        lines.AppendLine($"    {Key(name)}: {Scalar(value, 8)}");
                }
            }
            else if (step.Exec is { } exec)
            {
                lines.AppendLine($"- exec: {List(exec)}");
            }
            else if (step.Ps is { } ps)
            {
                lines.AppendLine($"- ps: {Scalar(ps, 6)}");
            }

            if (step.Check is { } check)
                lines.AppendLine($"  check: {List(check)}");
            if (step.CheckPs is { } checkPs)
                lines.AppendLine($"  check_ps: {Scalar(checkPs, 6)}");

            // A commented-out step is written whole, so taking out the #s makes it a step.
            var text = lines.ToString().ReplaceLineEndings("\n");
            foreach (var line in text[..^1].Split('\n'))
                yaml.AppendLine(step.Commented ? "  # " + line : "  " + line);
        }

        return yaml.ToString();
    }

    private static readonly HashSet<string> YamlWords = new(StringComparer.OrdinalIgnoreCase) { "true", "false", "null", "yes", "no", "on", "off", "y", "n", "~" };

    /// <summary>A word YAML reads back as the same string without quotes: an action id, a name.</summary>
    private static bool IsPlainWord(string value) =>
        Regex.IsMatch(value, "^[A-Za-z_][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant) && !YamlWords.Contains(value);

    private static readonly JsonSerializerOptions Quoting = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string List(IEnumerable<string> items) => "[" + string.Join(", ", items.Select(i => Scalar(i, 0))) + "]";

    private static string Key(string name) => IsPlainWord(name) ? name : Scalar(name, 0);

    /// <summary>
    /// A string as YAML: a literal block for a script (indented by <paramref name="indent"/>), single quotes for one
    /// line, and JSON-style double quotes for what a block can't hold exactly (a leading space, a carriage return,
    /// control characters) and for line breaks where a block can't stand (an indent of 0: a list item, a key).
    /// </summary>
    internal static string Scalar(string value, int indent)
    {
        if (IsPlainWord(value))
            return value;
        var plain = value.All(c => c is '\n' or '\t' || !(char.IsControl(c) || IsOtherBreak(c)));
        if (indent > 0 && value.Contains('\n', StringComparison.Ordinal) && plain && value[0] is not (' ' or '\n' or '\t'))
        {
            var body = value.TrimEnd('\n');
            var trailing = value.Length - body.Length;
            var chomp = trailing switch { 0 => "|-", 1 => "|", _ => "|+" };
            var pad = new string(' ', indent);
            var lines = body.Split('\n').Select(line => line.Length == 0 ? "" : pad + line);
            var block = $"{chomp}\n{string.Join("\n", lines)}";
            return trailing > 1 ? block + string.Concat(Enumerable.Repeat("\n", trailing - 1)) : block;
        }

        if (plain && !value.Contains('\n', StringComparison.Ordinal) && !value.Contains('\t', StringComparison.Ordinal))
            return "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        return string.Concat(JsonSerializer.Serialize(value, Quoting).Select(c => char.IsControl(c) || IsOtherBreak(c) ? $"\\u{(int)c:x4}" : c.ToString()));
    }

    /// <summary>What YAML reads as a line break or a file's start besides \r and \n, and drops or moves.</summary>
    private static bool IsOtherBreak(char c) => c is '\u0085' or '\u2028' or '\u2029' or '\uFEFF';

    /// <summary>Reads the recipe in a folder (its recipe.yaml) or a recipe file.</summary>
    public static (Recipe Recipe, string Folder) Load(string path)
    {
        var file = Directory.Exists(path) ? Path.Combine(path, FileName) : path;
        if (!File.Exists(file))
            throw new RecipeException(Directory.Exists(path) ? $"{path} has no {FileName}." : $"No recipe at {path}.");
        return (Parse(File.ReadAllText(file), file), Path.GetDirectoryName(Path.GetFullPath(file))!);
    }
}

/// <summary>One step: an action with its parameters, a command, or a PowerShell script.</summary>
public sealed class RecipeStep
{
    /// <summary>A JumpBag action id.</summary>
    public string? Action { get; set; }

    /// <summary>The action's parameters, as name=value would give them.</summary>
    public Dictionary<string, string> Params { get; set; } = [];

    /// <summary>A command: the program, then each argument.</summary>
    public List<string>? Exec { get; set; }

    /// <summary>A PowerShell script.</summary>
    public string? Ps { get; set; }

    /// <summary>For exec and ps: a command that succeeds when the step is already done.</summary>
    public List<string>? Check { get; set; }

    /// <summary>For exec and ps: a PowerShell script that succeeds when the step is already done.</summary>
    public string? CheckPs { get; set; }

    /// <summary>A comment written above the step by export; not read back.</summary>
    [YamlIgnore]
    public string? Note { get; set; }

    /// <summary>Written commented out by export (a command it can't tell changed anything); not read back.</summary>
    [YamlIgnore]
    public bool Commented { get; set; }

    /// <summary>The journal entry export made the step from; not written.</summary>
    [YamlIgnore]
    public JournalEntry? From { get; set; }

    /// <summary>One line naming the step, as show and the reports print it.</summary>
    public string Describe() =>
        Action is { } action
            ? action + (Params.Count > 0 ? " " + string.Join(" ", Params.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={Quote(p.Value)}")) : "")
            : Exec is { } exec
            ? "exec " + string.Join(' ', exec.Select(Quote))
            : "ps " + FirstLine(Ps ?? "");

    public static string Quote(string value) =>
        value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"') ? value : "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string FirstLine(string script)
    {
        var lines = script.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var first = lines.FirstOrDefault() ?? "";
        if (first.Length > 80)
            first = first[..77] + "...";
        return lines.Length > 1 ? string.Create(CultureInfo.InvariantCulture, $"{first} (+{lines.Length - 1} lines)") : first;
    }

    /// <summary>True when both steps do the same thing (the same action and parameters, or the same command).</summary>
    public bool SameAs(RecipeStep other) =>
        Action == other.Action
        && Params.Count == other.Params.Count && Params.All(p => other.Params.TryGetValue(p.Key, out var v) && v == p.Value)
        && (Exec ?? []).SequenceEqual(other.Exec ?? [])
        && Ps == other.Ps;
}

public sealed class RecipeException(string message) : Exception(message);
