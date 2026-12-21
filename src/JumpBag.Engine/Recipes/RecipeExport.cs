using System.Text.Json;
using JumpBag.Core.Safety;
using JumpBag.Engine.Checkpoints;
using JumpBag.Engine.Session;

namespace JumpBag.Engine.Recipes;

/// <summary>A change export left out of the recipe, and why.</summary>
public sealed record LeftOut(JournalEntry Entry, string Why);

/// <summary>A file a command ran (powershell -File) copied beside the recipe, so the recipe carries it.</summary>
public sealed record CopiedScript(string From, string To);

public sealed record ExportResult(Recipe Recipe, List<LeftOut> LeftOut, List<CopiedScript> Scripts);

/// <summary>How to export.</summary>
/// <param name="Folder">The recipe's folder, where scripts commands ran (powershell -File) are copied.</param>
/// <param name="IncludeCommands">
/// Commands as steps. Without it they're written commented out: an exec may only have looked (whoami, a query), and
/// export can't tell, so a person (or the agent) uncomments the ones that changed something.
/// </param>
/// <param name="InPlace">Whether an action step is in place on this PC now (null: can't tell), to drop superseded ones.</param>
public sealed record ExportOptions(string Title, string? Folder = null, bool IncludeCommands = false, Func<RecipeStep, bool?>? InPlace = null);

/// <summary>
/// Turns the journal into a recipe: each setting a JumpBag action made and that's still in place (not undone), and
/// each command exec ran that finished without an error, oldest first. One-off actions (cleanups, repairs) and
/// temporary ones (pauses) are left out, as are changes that were undone, and an earlier value of a setting a later
/// run of the same action changed again (same setting key) that's no longer in place.
/// </summary>
public static class RecipeExport
{
    private static readonly string[] PowerShells = ["powershell", "powershell.exe", "pwsh", "pwsh.exe"];

    /// <summary>The prefix exec --ps puts before a script; a command with exactly this prefix becomes a ps step.</summary>
    private static readonly string[] PsPrefix = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"];

    public static ExportResult Export(IEnumerable<JournalEntry> entries, ActionCatalog catalog, ExportOptions options)
    {
        var steps = new List<RecipeStep>();
        var leftOut = new List<LeftOut>();
        var scripts = new List<CopiedScript>();

        foreach (var entry in entries.OrderBy(e => e.Started))
        {
            if (entry.UndoOf is not null)
                continue; // an undo: what it undid is already marked undone
            if (entry.ActionId == ExecRunner.ActionId)
            {
                if (ExecStep(entry, leftOut, scripts, options) is { } exec)
                    Add(steps, exec);
                continue;
            }

            if (entry.Outcome != Outcomes.Committed)
                continue; // refused, failed or rolled back: nothing changed
            if (entry.UndoneBy is not null)
            {
                leftOut.Add(new(entry, $"undone by {entry.UndoneBy}"));
                continue;
            }
            if (entry.ActionId == TimeMachine.RollbackActionId)
            {
                leftOut.Add(new(entry, "a rollback to a checkpoint, not a setting"));
                continue;
            }

            var known = catalog.Find(entry.ActionId);
            var kind = known?.Manifest.RecipeKind ?? (entry.Irreversible ? "one-off" : "setting");
            if (kind != "setting")
            {
                leftOut.Add(new(entry, kind == "temporary" ? "temporary: it ends by itself or is meant to be undone" : "one-off: a job done once, not a setting"));
                continue;
            }

            Add(steps, new RecipeStep
            {
                Action = entry.ActionId,
                Params = entry.Parameters.ToDictionary(StringComparer.Ordinal),
                From = entry,
                Note = known is null ? $"This JumpBag has no action '{entry.ActionId}' now (its pack may have been removed): apply reports it until that pack is back." : null,
            });
        }

        // An earlier value of a setting a later run of the same action changed again: not in place now, so it's
        // gone, and keeping it would make apply set it and set it back every time.
        if (options.InPlace is { } inPlace)
        {
            var kept = new List<RecipeStep>();
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                var later = step.Action is { } id
                    && steps.Skip(i + 1).Any(s => s.Action == id && SameSetting(step, s, catalog.Find(id)?.Manifest.SettingKey));
                var present = step.Action is not null ? inPlace(step) : null;
                if (later && step.From is { } from && present == false)
                {
                    leftOut.Add(new(from, $"superseded: a later {step.Action} changed it again, and this value isn't in place now"));
                }
                else if (present == false)
                {
                    const string notInPlace = "This setting isn't in place on this PC now (for example a boot change before its restart, or a change rolled back or changed back since): uncomment it to include it in the recipe.";
                    step.Commented = true;
                    step.Note = step.Note is null ? notInPlace : step.Note + "\n" + notInPlace;
                    kept.Add(step);
                }
                else
                {
                    kept.Add(step);
                }
            }

            steps = kept;
        }

        return new ExportResult(new Recipe { Title = options.Title, Steps = steps }, leftOut.OrderBy(l => l.Entry.Started).ToList(), scripts);
    }

    /// <summary>
    /// Whether two runs of an action changed the same setting: they agree on the action's setting key (Windows names,
    /// so case doesn't matter, and a registry key spelled HKCU\, HKCU:\ or HKEY_CURRENT_USER\ is one key), or on every
    /// parameter when it has none.
    /// </summary>
    private static bool SameSetting(RecipeStep a, RecipeStep b, List<string>? key) =>
        key is null
            ? a.Params.Count == b.Params.Count && a.Params.All(p => b.Params.TryGetValue(p.Key, out var v) && v == p.Value)
            : key.All(k => string.Equals(KeyValue(a, k), KeyValue(b, k), StringComparison.OrdinalIgnoreCase));

    private static string? KeyValue(RecipeStep step, string name) =>
        step.Params.GetValueOrDefault(name) is { } value ? RegistryPaths.Normalize(value) ?? value : null;

    /// <summary>A later step doing the same thing replaces an earlier one, so each runs once, where it last ran.</summary>
    private static void Add(List<RecipeStep> steps, RecipeStep step)
    {
        steps.RemoveAll(s => s.SameAs(step));
        steps.Add(step);
    }

    private static RecipeStep? ExecStep(JournalEntry entry, List<LeftOut> leftOut, List<CopiedScript> scripts, ExportOptions options)
    {
        if (CommandStep(entry, leftOut, scripts, options.Folder) is not { } step)
            return null;

        // A recipe runs its commands in its own folder and can't name another one.
        if (entry.RequestedBy != "recipe" && entry.Parameters.GetValueOrDefault("directory") is { Length: > 0 } directory)
        {
            var where = $"It ran in {directory}, and a recipe runs it in the recipe's folder: give files there by their full path.";
            step.Note = step.Note is null ? where : step.Note + "\n" + where;
        }

        step.From = entry;
        step.Commented = !options.IncludeCommands;
        var check = "Add check: [program, args] (or check_ps) that succeeds when it's already done; without one, apply runs it every time.";
        var why = options.IncludeCommands
            ? check
            : $"exec ran this on {entry.Started.LocalDateTime:yyyy-MM-dd HH:mm}. Export can't tell whether it changed anything or only looked:\nif it changed something, take out the #s to make it a step.\n{check}";
        step.Note = step.Note is null ? why : step.Note + "\n" + why;
        return step;
    }

    private static RecipeStep? CommandStep(JournalEntry entry, List<LeftOut> leftOut, List<CopiedScript> scripts, string? folder)
    {
        if (entry.Outcome != Outcomes.Committed)
        {
            leftOut.Add(new(entry, entry.Outcome == Outcomes.Failed ? "the command failed" : $"the command ended {entry.Outcome}"));
            return null;
        }

        var argv = Argv(entry);
        if (argv.Count == 0)
        {
            leftOut.Add(new(entry, "the journal doesn't say what it ran"));
            return null;
        }

        if (Path.GetFileNameWithoutExtension(argv[0]).Equals("jumpbag", StringComparison.OrdinalIgnoreCase))
        {
            leftOut.Add(new(entry, "a JumpBag command: the changes it made are in the journal themselves"));
            return null;
        }

        // A step another recipe ran: its folder goes back to {recipe} (and the $Recipe line apply adds comes off), and
        // the note says where the files it may use are.
        string? fromRecipe = null;
        if (entry.RequestedBy == "recipe" && entry.Parameters.GetValueOrDefault("directory") is { Length: > 0 } recipeFolder)
        {
            fromRecipe = $"A recipe ran this from {recipeFolder}: copy any files it uses from there into this recipe's folder.";
            var prelude = RecipeRunner.RecipeVariable(recipeFolder);
            if (argv[^1].StartsWith(prelude, StringComparison.Ordinal))
                argv[^1] = argv[^1][prelude.Length..];
            for (var i = 1; i < argv.Count; i++)
                argv[i] = argv[i].Replace(recipeFolder, "{recipe}", StringComparison.OrdinalIgnoreCase);
        }

        var isPowerShell = PowerShells.Contains(Path.GetFileName(argv[0]), StringComparer.OrdinalIgnoreCase);
        if (isPowerShell && argv.Count == PsPrefix.Length + 2 && argv.Skip(1).Take(PsPrefix.Length).SequenceEqual(PsPrefix, StringComparer.OrdinalIgnoreCase))
            return new RecipeStep { Ps = argv[^1], Note = fromRecipe };

        // powershell -File script.ps1: the recipe carries a copy of the script, run from its own folder.
        var fileAt = isPowerShell ? argv.FindIndex(a => a.Equals("-File", StringComparison.OrdinalIgnoreCase) || a.Equals("-f", StringComparison.OrdinalIgnoreCase)) : -1;
        if (fileAt > 0 && fileAt + 1 < argv.Count && folder is not null)
        {
            var directory = entry.Parameters.GetValueOrDefault("directory") ?? Environment.CurrentDirectory;
            var script = Path.IsPathRooted(argv[fileAt + 1]) ? argv[fileAt + 1] : Path.Combine(directory, argv[fileAt + 1]);
            if (File.Exists(script))
            {
                var name = UniqueName(scripts, Path.GetFileName(script));
                scripts.Add(new CopiedScript(script, Path.Combine(folder, "scripts", name)));
                argv[fileAt + 1] = "{recipe}\\scripts\\" + name;
                return new RecipeStep { Exec = argv, Note = $"{Path.GetFileName(script)} is copied into scripts\\ as it is now, which may differ from when it ran." };
            }
        }

        return new RecipeStep { Exec = argv, Note = fromRecipe };
    }

    private static string UniqueName(List<CopiedScript> scripts, string name)
    {
        var taken = scripts.Select(s => Path.GetFileName(s.To)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        for (var i = 2; taken.Contains(candidate); i++)
            candidate = $"{Path.GetFileNameWithoutExtension(name)}-{i}{Path.GetExtension(name)}";
        return candidate;
    }

    /// <summary>
    /// The program and arguments an exec ran: saved exactly (argv) since recipes came, and split back out of the
    /// command line it showed for entries from before.
    /// </summary>
    internal static List<string> Argv(JournalEntry entry)
    {
        if (entry.Parameters.GetValueOrDefault("argv") is { } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<List<string>>(json) is { Count: > 0 } saved)
                    return saved;
            }
            catch (JsonException)
            {
            }
        }

        return entry.Parameters.GetValueOrDefault("command") is { } command ? SplitCommandLine(command) : [];
    }

    /// <summary>Splits a command line as exec wrote it: words, or double-quoted text with \" for a quote.</summary>
    internal static List<string> SplitCommandLine(string commandLine)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var inWord = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (quoted && c == '\\' && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
            {
                current.Append('"');
                i++;
            }
            else if (c == '"')
            {
                quoted = !quoted;
                inWord = true;
            }
            else if (!quoted && char.IsWhiteSpace(c))
            {
                if (inWord)
                    words.Add(current.ToString());
                current.Clear();
                inWord = false;
            }
            else
            {
                current.Append(c);
                inWord = true;
            }
        }

        if (inWord)
            words.Add(current.ToString());
        return words;
    }
}
