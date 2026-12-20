using System.Globalization;
using JumpBag.Core;
using JumpBag.Core.Insight;
using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;
using JumpBag.Engine.Recipes;

/// <summary>
/// jumpbag recipe export | show | drift | apply: a machine's settings as code. export writes the journal's settings
/// and commands into a recipe folder (share it as a git repository); show prints every step and command; drift says
/// what on this PC no longer matches; apply runs what isn't in place, after a checkpoint.
/// </summary>
internal static class RecipeCommands
{
    /// <summary>Files show prints in full, since they run (or can be run) with the recipe.</summary>
    private static readonly HashSet<string> ScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".psm1", ".psd1", ".cmd", ".bat", ".py", ".sh", ".js", ".vbs", ".reg", ".txt", ".json", ".yaml", ".yml", ".ini", ".cfg", ".xml",
    };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args is not [var verb, ..] || verb is not ("export" or "show" or "drift" or "apply"))
        {
            stderr.WriteLine("Usage: jumpbag recipe export <folder> | show <recipe> | drift <recipe> | apply <recipe> [--yes]. A recipe is a folder with recipe.yaml, the file, or a git URL.");
            return 2;
        }

        var positional = new List<string>();
        string? since = null, title = null, packs = null, journalDir = null, checkpointsDir = null;
        bool yes = false, keepGoing = false, json = false, force = false, checkpoint = true, execs = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--since" when i + 1 < args.Length: since = args[++i]; break;
                case "--title" when i + 1 < args.Length: title = args[++i]; break;
                case "--packs" when i + 1 < args.Length: packs = args[++i]; break;
                case "--journal" when i + 1 < args.Length: journalDir = args[++i]; break;
                case "--checkpoints" when i + 1 < args.Length: checkpointsDir = args[++i]; break;
                case "--yes": yes = true; break;
                case "--keep-going": keepGoing = true; break;
                case "--json": json = true; break;
                case "--force": force = true; break;
                case "--execs": execs = true; break;
                case "--no-checkpoint": checkpoint = false; break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        stderr.WriteLine($"Unknown option for recipe {verb}: {args[i]}");
                        return 2;
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count != 1)
        {
            stderr.WriteLine(verb == "export" ? "Name the folder to write the recipe to: jumpbag recipe export <folder>." : $"Name one recipe: jumpbag recipe {verb} <folder | recipe.yaml | git URL>.");
            return 2;
        }

        // A recipe can be someone else's: nothing in its text may hide a line or write over one. JSON escapes for itself.
        if (!json)
            stdout = new VisibleWriter(stdout);
        stderr = new VisibleWriter(stderr);

        packs ??= ActionCommands.DefaultPacksRoot();
        var journal = new Journal(journalDir ?? Journal.DefaultDirectory);

        // Pack cmdlets that keep state beside the journal (Start-BootTrial) find this one, not the default.
        if (journalDir is not null)
            Environment.SetEnvironmentVariable("JUMPBAG_JOURNAL", Path.GetFullPath(journalDir));
        var store = new CheckpointStore(checkpointsDir ?? CheckpointStore.DefaultDirectory);
        try
        {
            return verb switch
            {
                "export" => Export(positional[0], since, title, force, execs, packs, journal, store, stdout, stderr),
                "show" => Show(RecipeSource.Open(positional[0], fetch: true), packs, journal, stdout, stderr),
                "drift" => Drift(RecipeSource.Open(positional[0], fetch: false), packs, journal, json, stdout, stderr),
                _ => Apply(RecipeSource.Open(positional[0], fetch: false), packs, journal, store, yes, keepGoing, checkpoint, stdout, stderr),
            };
        }
        catch (Exception ex) when (ex is RecipeException or EngineException)
        {
            stderr.WriteLine(ex.Message);
            return 1;
        }
    }

    private static (ActionCatalog Catalog, TransactionEngine Engine, RecipeRunner Runner) Load(string folder, string packs, Journal journal, TextWriter stderr)
    {
        var catalog = ActionCatalog.Load(packs);
        foreach (var problem in catalog.Problems)
            stderr.WriteLine(problem);
        var engine = ActionCommands.EngineFor(catalog, journal, packs, stderr);
        return (catalog, engine, new RecipeRunner(catalog, journal, engine, folder));
    }

    // ----- export -----

    private static int Export(string folder, string? since, string? title, bool force, bool execs, string packs, Journal journal, CheckpointStore store, TextWriter stdout, TextWriter stderr)
    {
        folder = Path.GetFullPath(folder);
        var file = Path.Combine(folder, Recipe.FileName);
        if (File.Exists(file) && !force)
        {
            stderr.WriteLine($"{file} already exists. Pass --force to replace it (its scripts folder is kept, and files export copies replace theirs). Nothing was written.");
            return 1;
        }

        List<JournalEntry> entries;
        string range;
        if (since is null)
        {
            entries = journal.List(int.MaxValue);
            range = "the whole journal";
        }
        else if (store.Find(since) is { } from)
        {
            entries = journal.Since(from.Created);
            range = $"since checkpoint {from.Label} ({from.Created.LocalDateTime:yyyy-MM-dd HH:mm})";
        }
        else if (journal.Load(since) is { } start)
        {
            entries = journal.Since(start.Started.AddTicks(-1));
            range = $"since journal entry {start.Id}";
        }
        else
        {
            stderr.WriteLine($"No checkpoint or journal entry '{since}'. 'jumpbag checkpoint list' and 'jumpbag journal' list them. Nothing was written.");
            return 1;
        }

        // Whether each setting is in place now, so an earlier value a later run changed again is dropped. That runs the
        // packs' checks: elevated, only from packs no other account can change.
        if (ActionCommands.Elevated && ActionCommands.WhyNotElevated([("This copy of JumpBag", AppContext.BaseDirectory), ("The packs", packs)]) is { } why)
        {
            stderr.WriteLine(why);
            return 1;
        }

        var (catalog, _, runner) = Load(folder, packs, journal, stderr);
        var options = new ExportOptions(title ?? Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)), folder, execs, step => runner.Status(0, step).State switch
        {
            StepState.InPlace => true,
            StepState.Drifted => false,
            _ => null,
        });
        var result = RecipeExport.Export(entries, catalog, options);
        Directory.CreateDirectory(folder);
        foreach (var script in result.Scripts)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(script.To)!);
            File.Copy(script.From, script.To, overwrite: true);
        }

        File.WriteAllText(file, result.Recipe.ToYaml());

        stdout.WriteLine($"Wrote {file}: {result.Recipe.Steps.Count(s => !s.Commented)} step(s), {result.Recipe.Steps.Count(s => s.Commented)} commented out, from {range}.");
        foreach (var step in result.Recipe.Steps)
            stdout.WriteLine(step.Commented ? $"  #  {step.Describe()}  (commented out)" : $"  -  {step.Describe()}");
        foreach (var script in result.Scripts)
            stdout.WriteLine($"  copied {script.From} to {Path.GetRelativePath(folder, script.To)}");
        if (result.LeftOut.Count > 0)
        {
            stdout.WriteLine("Left out:");
            foreach (var left in result.LeftOut)
                stdout.WriteLine($"  {left.Entry.Id}  {(left.Entry.ActionId == JumpBag.Engine.Session.ExecRunner.ActionId ? "exec " + left.Entry.Title : left.Entry.ActionId)}: {left.Why}");
        }

        if (result.Recipe.Steps.Any(s => s.Commented))
            stdout.WriteLine("Commands exec ran are written commented out: export can't tell which changed something and which only looked. Uncomment the ones that changed something (--execs includes them all).");
        if (result.Recipe.Steps.Any(s => s.Action is null))
            stdout.WriteLine("A command without a check runs every time the recipe is applied: add check or check_ps to each that should run only once (see the comment above it).");
        stdout.WriteLine($"Read it over, then share it as a git repository: git -C \"{folder}\" init, add and commit, and push it. 'jumpbag recipe show' prints what it runs.");
        return 0;
    }

    // ----- show -----

    private static int Show(RecipeOrigin origin, string packs, Journal journal, TextWriter stdout, TextWriter stderr)
    {
        var (catalog, engine, runner) = Load(origin.Folder, packs, journal, stderr);
        var recipe = origin.Recipe;
        stdout.WriteLine($"Recipe: {recipe.Title}");
        stdout.WriteLine($"From: {origin.Describe}");
        if (!string.IsNullOrWhiteSpace(recipe.Description))
        {
            foreach (var line in recipe.Description.Trim().Split('\n'))
                stdout.WriteLine(line.TrimEnd('\r'));
        }

        stdout.WriteLine();

        for (var i = 0; i < recipe.Steps.Count; i++)
        {
            var step = recipe.Steps[i];
            stdout.WriteLine($"{i + 1}. {Kind(step)}");
            if (step.Action is { } id)
            {
                if (catalog.Find(id) is null)
                {
                    stdout.WriteLine($"   This JumpBag has no action '{id}'.");
                }
                else
                {
                    var plan = engine.Plan(id, step.Params);
                    stdout.WriteLine($"   {plan.Action.Manifest.Title}");
                    foreach (var line in plan.Steps)
                        stdout.WriteLine($"   {line}");
                    foreach (var problem in plan.Problems)
                        stdout.WriteLine($"   Can't run now: {problem}");
                }
            }
            else
            {
                var (program, arguments) = runner.Command(step);
                if (step.Ps is { } ps)
                {
                    stdout.WriteLine("   Runs this ($Recipe is the recipe's folder):");
                    foreach (var line in ps.TrimEnd().Split('\n'))
                        stdout.WriteLine($"   | {line.TrimEnd('\r')}");
                }
                else
                {
                    stdout.WriteLine($"   Runs: {string.Join(' ', new[] { program }.Concat(arguments).Select(RecipeStep.Quote))}");
                }

                stdout.WriteLine($"   In the recipe's folder; journaled like exec.{(Elevation.IsElevated() ? "" : " With administrator rights only from a session or an elevated terminal.")}");
                if (step.Check is { } check)
                    stdout.WriteLine($"   Skipped when this succeeds: {string.Join(' ', check.Select(runner.Expand).Select(RecipeStep.Quote))}");
                else if (step.CheckPs is { } checkPs)
                {
                    stdout.WriteLine("   Skipped when this script's last output is true:");
                    foreach (var line in checkPs.TrimEnd().Split('\n'))
                        stdout.WriteLine($"   | {line.TrimEnd('\r')}");
                }
                else
                {
                    stdout.WriteLine("   No check: it runs every time the recipe is applied.");
                }
            }

            foreach (var hazard in runner.Hazards(step))
                stdout.WriteLine($"   HAZARD: {hazard}");
            foreach (var hazard in runner.CheckHazards(step))
                stdout.WriteLine($"   HAZARD in its check: {hazard} A check should only look: drift won't run this one, and apply runs it only with --yes.");
        }

        // Everything else in the folder: what a step may run, printed so it's read before it runs.
        var others = Directory.EnumerateFiles(origin.Folder, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(origin.Folder, f).Split(Path.DirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase))
            .Where(f => !Path.GetFileName(f).Equals(Recipe.FileName, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var other in others)
        {
            var relative = Path.GetRelativePath(origin.Folder, other);
            var info = new FileInfo(other);
            stdout.WriteLine();
            if (ScriptExtensions.Contains(info.Extension) && info.Length <= 256 * 1024)
            {
                stdout.WriteLine($"--- {relative} ---");
                foreach (var line in File.ReadAllLines(other))
                    stdout.WriteLine($"| {line}");
            }
            else
            {
                stdout.WriteLine(string.Create(CultureInfo.InvariantCulture, $"--- {relative} ({info.Length:N0} bytes, not printed) ---"));
            }
        }

        stdout.WriteLine();
        stdout.WriteLine($"Nothing has been changed. 'jumpbag recipe drift {Source(origin)}' says which steps this PC already has; 'jumpbag recipe apply {Source(origin)} --yes' runs the rest, after the person agreed.");
        return 0;
    }

    /// <summary>
    /// Elevated (a session, or an elevated terminal), the recipe's checks and steps and the packs run with administrator
    /// rights: none may be changeable by another account. Null when that's fine, or when not elevated.
    /// </summary>
    private static string? WhyNotElevated(RecipeOrigin origin, string packs, Journal journal) =>
        ActionCommands.Elevated
            ? ActionCommands.WhyNotElevated([("The recipe", origin.Folder), ("This copy of JumpBag", AppContext.BaseDirectory), ("The packs", packs), ("The journal", journal.Directory)])
            : null;

    private static string Kind(RecipeStep step) =>
        step.Action is not null ? "action " + step.Describe() : step.Exec is not null ? "command" : "PowerShell script";

    private static string Source(RecipeOrigin origin) => RecipeStep.Quote(origin.Url ?? origin.Folder);

    // ----- drift -----

    private static int Drift(RecipeOrigin origin, string packs, Journal journal, bool json, TextWriter stdout, TextWriter stderr)
    {
        if (WhyNotElevated(origin, packs, journal) is { } why)
        {
            stderr.WriteLine(why);
            return 1;
        }

        var (catalog, _, runner) = Load(origin.Folder, packs, journal, stderr);
        var statuses = runner.Drift(origin.Recipe);
        if (json)
        {
            stdout.WriteLine(InsightJson.Serialize(new
            {
                recipe = origin.Recipe.Title,
                from = origin.Describe,
                steps = statuses.Select(s => new { number = s.Number, step = s.Step.Describe(), state = Word(s.State), detail = s.Detail }),
            }, redact: false));
        }
        else
        {
            stdout.WriteLine($"Recipe: {origin.Recipe.Title} ({origin.Describe})");
            foreach (var status in statuses)
                stdout.WriteLine($"{status.Number,3}. {Word(status.State),-10} {status.Step.Describe()}{(status.State == StepState.InPlace ? "" : $"  ({status.Detail})")}");
            var counts = statuses.GroupBy(s => s.State).ToDictionary(g => g.Key, g => g.Count());
            stdout.WriteLine($"{counts.GetValueOrDefault(StepState.InPlace)} in place, {counts.GetValueOrDefault(StepState.Drifted)} drifted, {counts.GetValueOrDefault(StepState.Unknown)} can't tell, {counts.GetValueOrDefault(StepState.Error)} can't run here.");
            if (!Elevation.IsElevated() && statuses.Any(s => s.Step.Action is { } id && catalog.Find(id)?.Manifest.Elevation == "required"))
                stdout.WriteLine("Checked without administrator rights: some machine settings can't be read this way. A session or an elevated terminal checks them all.");
        }

        return statuses.Any(s => s.State is StepState.Drifted or StepState.Error) ? 1 : 0;
    }

    private static string Word(StepState state) => state switch
    {
        StepState.InPlace => "in place",
        StepState.Drifted => "drifted",
        StepState.Unknown => "can't tell",
        _ => "can't run",
    };

    // ----- apply -----

    private static int Apply(RecipeOrigin origin, string packs, Journal journal, CheckpointStore store, bool yes, bool keepGoing, bool checkpoint, TextWriter stdout, TextWriter stderr)
    {
        // Even without --yes, the recipe's checks run (to tell what's in place): vet its files first.
        if (WhyNotElevated(origin, packs, journal) is { } why)
        {
            stderr.WriteLine(why);
            return 1;
        }

        var (_, _, runner) = Load(origin.Folder, packs, journal, stderr);
        var recipe = origin.Recipe;
        if (!yes)
        {
            stdout.WriteLine($"Recipe: {recipe.Title} ({origin.Describe})");
            var statuses = runner.Drift(recipe);
            foreach (var status in statuses)
            {
                var will = status.State switch
                {
                    StepState.InPlace => "skip     ",
                    StepState.Error => "can't run",
                    _ => "run      ",
                };
                stdout.WriteLine($"{status.Number,3}. {will} {status.Step.Describe()}{(status.State == StepState.InPlace ? "" : $"  ({status.Detail})")}");
                if (status.State == StepState.InPlace)
                    continue;
                foreach (var hazard in runner.Hazards(status.Step))
                    stdout.WriteLine($"       HAZARD: {hazard}");
                foreach (var hazard in runner.CheckHazards(status.Step))
                    stdout.WriteLine($"       HAZARD in its check: {hazard}");
            }

            stdout.WriteLine($"Nothing has been changed. Read the whole recipe first ('jumpbag recipe show {Source(origin)}'), tell the person what it changes and any hazard, and run this again with --yes after they agree.");
            return 0;
        }

        if (journal.SafetyStop is { } stop)
        {
            stderr.WriteLine($"A safety stop is active ({stop}): nothing runs until a person checks the system and runs 'jumpbag safety-stop clear'. Nothing was changed.");
            return 1;
        }

        // Before the checkpoint, which takes a while: an interrupted change would refuse the first action anyway.
        List<JournalEntry> interrupted;
        using (journal.AcquireLock())
            interrupted = journal.MarkInterrupted();
        if (interrupted.Count > 0)
        {
            stderr.WriteLine($"{interrupted.Count} earlier change(s) were interrupted ({string.Join(", ", interrupted.Select(e => $"{e.Id} {e.ActionId}"))}). The person checks each, then undoes it ('jumpbag undo <id>') or keeps it ('jumpbag journal resolve <id>'). Nothing was changed.");
            return 1;
        }

        string? taken = null;
        if (checkpoint)
        {
            var info = new TimeMachine(store, journal).Create(new CheckpointRequest($"before recipe {recipe.Title}"));
            taken = info.Id;
            stdout.WriteLine($"Checkpoint {info.Id} taken first.");
        }

        var reason = $"recipe '{recipe.Title}' from {origin.Describe}";
        var outcomes = runner.Apply(recipe, reason, keepGoing, stdout.WriteLine);
        var counts = outcomes.GroupBy(o => o.Result).ToDictionary(g => g.Key, g => g.Count());
        stdout.WriteLine();
        stdout.WriteLine(string.Join(", ", new[] { StepResults.Applied, StepResults.InPlace, StepResults.Skipped, StepResults.Failed, StepResults.NotRun }
            .Where(counts.ContainsKey).Select(r => $"{counts[r]} {r}")));
        // undo covers actions; a command's changes only a rollback to the checkpoint puts back.
        var applied = outcomes.Where(o => o.Result == StepResults.Applied).ToList();
        if (applied.FirstOrDefault(o => o.Step.Action is not null && o.Entry is not null) is { } firstAction)
            stdout.WriteLine($"'jumpbag undo --since {firstAction.Entry}' undoes the actions it ran.");
        // A command that failed may have changed things before it stopped (a failed action rolled itself back).
        var changedSomething = applied.Count > 0 || outcomes.Any(o => o.Result == StepResults.Failed && o.Step.Action is null && o.Entry is not null);
        if (changedSomething && taken is not null)
            stdout.WriteLine($"'jumpbag rollback {taken}' puts back everything it changed that the checkpoint covers, commands' changes included (a failed command's too).");

        // A skipped step isn't in place: the PC doesn't match the recipe yet, so apply hasn't succeeded.
        var skipped = outcomes.Where(o => o.Result == StepResults.Skipped).ToList();
        if (skipped.Count > 0)
        {
            stdout.WriteLine($"Not in place yet: step {string.Join(", ", skipped.Select(o => o.Number))}. Each action's own check refused it and changed nothing (why is above).");
            stdout.WriteLine(skipped.Any(o => o.Detail.Contains("trial restart", StringComparison.OrdinalIgnoreCase))
                ? "One boot change is tried per restart: restart, let Windows start, and apply again. Steps in place are skipped."
                : "If this PC should have it, fix the cause and apply again: steps in place are skipped. If it shouldn't (no such device here), take the step out of the recipe.");
        }

        return counts.ContainsKey(StepResults.Failed) || skipped.Count > 0 ? 1 : 0;
    }
}
