using JumpBag.Engine;

/// <summary>CLI commands that list, plan, run and undo actions, and read the journal.</summary>
internal static class ActionCommands
{
    public static int Run(string command, string[] args, TextWriter stdout, TextWriter stderr)
    {
        var options = Options.Parse(args);
        if (options.Error is { } error)
        {
            stderr.WriteLine(error);
            return 2;
        }

        options.Packs ??= DefaultPacksRoot();
        var journal = new Journal(options.Journal ?? Journal.DefaultDirectory);

        // Pack cmdlets that keep state beside the journal (Start-BootTrial) find this one, not the default.
        if (options.Journal is { } custom)
            Environment.SetEnvironmentVariable("JUMPBAG_JOURNAL", custom);

        // Settling runs pack code too (a rollback); typed by hand it's checked like run. The backstop task runs it as
        // SYSTEM, where you (its owner) count as another account: the run that armed it was checked.
        var settlingByHand = command == "journal" && options.Positional is ["settle", _] && !System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem;
        if ((command is "run" or "undo" || settlingByHand) && Elevated && WhyNotRunElevated(options.Packs, journal.Directory) is { } why)
        {
            stderr.WriteLine(why);
            return 1;
        }

        try
        {
            return command switch
            {
                "actions" => ListActions(Catalog(options, stderr), stdout),
                "plan" => Plan(Catalog(options, stderr), journal, options, stdout),
                "run" => RunAction(Catalog(options, stderr), journal, options, stdout),
                "undo" => Undo(Catalog(options, stderr), journal, options, stdout),
                "journal" => ShowJournal(journal, options, stdout),
                "safety-stop" => SafetyStop(journal, options, stdout),
                _ => 2,
            };
        }
        catch (EngineException ex)
        {
            stderr.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// The engine. Elevated runs arm the dead-man's switch backstop: a one-off SYSTEM task that finishes the check
    /// if this process dies during the window (registering it needs administrator rights).
    /// </summary>
    private static TransactionEngine Engine(ActionCatalog catalog, Journal journal, Options options, TextWriter? stderr = null) =>
        EngineFor(catalog, journal, options.Packs!, stderr);

    internal static TransactionEngine EngineFor(ActionCatalog catalog, Journal journal, string packs, TextWriter? stderr = null) =>
        new(catalog, journal, new EngineOptions
        {
            DeadmanBackstop = Elevated && Environment.ProcessPath is { } exe
                ? (entry, window) => DeadmanBackstop.Arm(entry.Id, window, exe, journal.Directory, packs, message => stderr?.WriteLine(message), HostedDll(exe))
                : null,
        });

    private static string? HostedDll(string exe) => JumpBag.Core.ProcessRunner.HostedDll(exe);

    /// <summary>
    /// Why this elevated run would hand administrator rights to another account, or null: its program, packs or
    /// journal can be changed by an account other than you, Administrators or SYSTEM. Programs running as you are
    /// accepted risk 6; another account isn't. Checked for run, undo and journal settle typed by hand; the dead-man's
    /// switch task's own settle (as SYSTEM) isn't: the elevated run that armed it already was.
    /// </summary>
    private static string? WhyNotRunElevated(string packs, string journal) =>
        WhyNotElevated([("This copy of JumpBag", AppContext.BaseDirectory), ("The packs", packs), ("The journal", journal)]);

    /// <summary>The first of these that another account could change, as a refusal; null when none.</summary>
    internal static string? WhyNotElevated((string What, string Path)[] items)
    {
        foreach (var (what, path) in items)
        {
            if (JumpBag.Core.Safety.OtherWriters.Check(path) is { } why)
                return $"{what} can be changed by another account, so it doesn't run with administrator rights: {why} Move it to a folder only you and administrators can change, or remove that account's access (icacls). Nothing was changed.";
        }

        return null;
    }

    internal static bool Elevated => JumpBag.Core.Insight.Elevation.IsElevated();

    private const string RequestedBy = "cli";

    private static ActionCatalog Catalog(Options options, TextWriter stderr)
    {
        var catalog = ActionCatalog.Load(options.Packs ?? DefaultPacksRoot());
        foreach (var problem in catalog.Problems)
            stderr.WriteLine(problem);
        return catalog;
    }

    internal static string DefaultPacksRoot()
    {
        if (Environment.GetEnvironmentVariable("JUMPBAG_PACKS") is { Length: > 0 } custom)
            return Path.GetFullPath(custom);

        return JumpBag.Core.Setup.InstallLayout.PacksRoot(AppContext.BaseDirectory, Environment.CurrentDirectory, JumpBag.Core.Setup.InstallLayout.Current);
    }

    private static int ListActions(ActionCatalog catalog, TextWriter stdout)
    {
        foreach (var action in catalog.Actions.OrderBy(a => a.Id, StringComparer.Ordinal))
            stdout.WriteLine($"{action.Id,-40} {action.Manifest.Tier,-10} {action.Manifest.Title}");
        if (catalog.Actions.Count == 0)
            stdout.WriteLine("No actions found.");
        return 0;
    }

    private static int Plan(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        var plan = Engine(catalog, journal, options).Plan(options.Target(), options.Parameters);
        stdout.WriteLine($"{plan.Action.Id}: {plan.Action.Manifest.Title}");
        foreach (var step in plan.Steps)
            stdout.WriteLine($"  {step}");
        foreach (var warning in plan.Warnings)
            stdout.WriteLine($"  Warning: {warning}");
        foreach (var hazard in plan.Hazards)
            stdout.WriteLine($"  HAZARD: {hazard}");

        if (plan.CanRun)
        {
            if (journal.SafetyStop is { } stop)
                stdout.WriteLine($"A safety stop is active ({stop}): no change runs until a person checks the system and runs 'jumpbag safety-stop clear'.");
            if (plan.Hazards.Count > 0)
                stdout.WriteLine("Nothing has been changed. This is a hazard: tell the person what can go wrong and the way back, and run it with --yes only after they agree.");
            else if (plan.NeedsApproval)
                stdout.WriteLine("Nothing has been changed. This is a Confirm-tier action: run it with --yes after the person agrees.");
            else
                stdout.WriteLine("Nothing has been changed. Use 'jumpbag run' with the same arguments to apply it.");
            return 0;
        }

        stdout.WriteLine("This action can't run yet:");
        foreach (var problem in plan.Problems)
            stdout.WriteLine($"  - {problem}");
        return 1;
    }

    private static int RunAction(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        var entry = Engine(catalog, journal, options, stdout).Run(options.Target(), options.Parameters, new RunRequest(options.Yes, RequestedBy, options.Reason));
        PrintEntry(entry, stdout, detailed: true);
        if (entry.Outcome == Outcomes.Committed && !entry.Irreversible)
            stdout.WriteLine($"Undo with: jumpbag undo {entry.Id}");
        return entry.Outcome == Outcomes.Committed ? 0 : 1;
    }

    private static int Undo(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        if (options.Since is not null)
            return UndoSince(catalog, journal, options, stdout);

        var entry = Engine(catalog, journal, options, stdout).Undo(options.Target(), new RunRequest(options.Yes, RequestedBy, options.Reason));
        PrintEntry(entry, stdout, detailed: true);
        return entry.Outcome == Outcomes.Undone ? 0 : 1;
    }

    /// <summary>
    /// jumpbag undo --since &lt;entry&gt;: that change and every later one, newest first, after one approval. Lists
    /// them (and the irreversible ones it leaves) first, and stops at the first that fails. --list only lists; --ids
    /// lists ids; --only narrows it to exactly those changes.
    /// </summary>
    private static int UndoSince(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        var since = options.Since!;
        if (journal.Load(since) is not { } startEntry)
            return Fail(stdout, $"No change {since} in the journal. 'jumpbag journal' lists them.");

        var window = startEntry.Started.AddSeconds(-1);
        var plan = GroupUndo.Plan(since, journal.Since(window));
        if (options.Only is { } only)
            plan = GroupUndo.Only(plan, only); // exactly these changes (a fixer's own), not everything since
        if (options.List)
        {
            foreach (var item in plan.ToUndo)
                stdout.WriteLine(options.Ids ? item.Entry.Id : "  " + GroupUndo.Line(item));
            return 0;
        }

        if (plan.Error is { } error)
            return Fail(stdout, error);

        stdout.WriteLine($"Undo {plan.ToUndo.Count} change(s), newest first:");
        foreach (var item in plan.ToUndo)
            stdout.WriteLine("  " + GroupUndo.Line(item));
        if (plan.Irreversible.Count > 0)
        {
            stdout.WriteLine("These can't be undone and stay as they are:");
            foreach (var item in plan.Irreversible)
                stdout.WriteLine("  " + GroupUndo.Line(item));
        }

        if (plan.ToUndo.Count == 0)
            return Fail(stdout, "Nothing in that range can be undone.");

        // Checked before undoing any of them, so the group doesn't stop halfway on the first one that needs admin rights,
        // and before the comparison, which can need them to read what such a change touched.
        if (!Elevated && plan.ToUndo.FirstOrDefault(i => catalog.Find(i.Entry.ActionId)?.Manifest.Elevation == "required") is { } admin)
            return Fail(stdout, $"{admin.Entry.Id} ({admin.Entry.ActionId}) was made with administrator rights, so undoing this group needs them too. {JumpBag.Core.Insight.Elevation.HowTo} Nothing was changed.");

        // Compared before the Confirm-tier check, so the person sees what else changed before anyone passes --yes.
        var engine = Engine(catalog, journal, options, stdout);
        if (!options.Yes && engine.GroupDifferences(plan.ToUndo.Select(i => i.Entry).ToList()) is { Count: > 0 } differences)
        {
            foreach (var (entry, details) in differences)
                stdout.WriteLine($"Something else changed what {entry.Id} ({entry.ActionId}) touched after it ran: {details}.");
            var onlyArg = options.OnlyText is { } typed ? $" --only {(typed.Any(char.IsWhiteSpace) ? $"\"{typed}\"" : typed)}" : "";
            return Fail(stdout, $"Run 'jumpbag undo --since {since}{onlyArg} --yes' to put back the saved states anyway (each undo's journal entry saves what it replaces). Nothing was changed.");
        }

        if (!options.Yes && plan.ToUndo.Any(i => i.Entry.Tier == "confirm"))
            return Fail(stdout, "Some of these are Confirm-tier changes: undoing them needs approval (--yes, after the person agreed). Nothing was changed.");

        var hazards = new Dictionary<string, List<string>>();
        var replaced = new Dictionary<string, List<string>>();
        var result = GroupUndo.Run(plan, item =>
        {
            try
            {
                var undo = engine.Undo(item.Entry.Id, new RunRequest(options.Yes, RequestedBy, options.Reason ?? $"undo --since {since}"));
                hazards[item.Entry.Id] = undo.Steps.Where(s => s.Phase == "hazard").Select(s => $"{s.Name}: {s.Detail}").ToList();
                replaced[item.Entry.Id] = undo.Steps.Where(s => s.Phase == "replaced").Select(s => $"{s.Name}: {s.Detail}").ToList();
                return (undo.Outcome == Outcomes.Undone, undo.Error ?? undo.Outcome);
            }
            catch (EngineException ex)
            {
                return (false, ex.Message);
            }
        });

        foreach (var item in result.Undone)
        {
            stdout.WriteLine($"undone  {GroupUndo.Line(item)}");
            PrintHazards(item.Entry.Id);
            foreach (var line in replaced.GetValueOrDefault(item.Entry.Id) ?? [])
                stdout.WriteLine($"        replaced {line}");
        }
        if (result.FailedAt is { } failed)
        {
            stdout.WriteLine($"FAILED  {GroupUndo.Line(failed)}: {result.Failure}");
            PrintHazards(failed.Entry.Id);
            var left = result.Left.Count == 0 ? "none" : string.Join(", ", result.Left.Select(i => i.Entry.Id));
            stdout.WriteLine($"Stopped there. {result.Undone.Count} undone; not undone: {left}. 'jumpbag journal' and 'jumpbag safety-stop' show the state.");
            return 1;
        }

        stdout.WriteLine($"All {result.Undone.Count} change(s) undone.");
        if (journal.SafetyStop is { } stop)
            stdout.WriteLine($"The safety stop is still active ({stop}). Once the person has checked the PC, 'jumpbag safety-stop clear' lifts it.");
        return 0;

        void PrintHazards(string id)
        {
            foreach (var line in hazards.GetValueOrDefault(id) ?? [])
                stdout.WriteLine($"        hazard {line}");
        }
    }

    private static int ShowJournal(Journal journal, Options options, TextWriter stdout)
    {
        if (options.Positional is ["settle", var settleId])
        {
            // Run by the dead-man's switch backstop task (as SYSTEM) after jumpbag.exe stopped mid-window.
            var engine = new TransactionEngine(ActionCatalog.Load(options.Packs ?? DefaultPacksRoot()), journal);
            var settled = engine.Settle(settleId);
            if (settled is null)
            {
                stdout.WriteLine("The change is still in progress; its own process will decide.");
                return 0;
            }

            DeadmanBackstop.Remove(settleId);
            PrintEntry(settled, stdout, detailed: false);
            return 0;
        }

        if (options.Positional is ["resolve", var id])
        {
            var engine = new TransactionEngine(ActionCatalog.Load(options.Packs ?? DefaultPacksRoot()), journal);
            var resolved = engine.ResolveInterrupted(id);
            PrintEntry(resolved, stdout, detailed: false);
            stdout.WriteLine(resolved.Damaged ? $"Marked as resolved. {resolved.Error}" : "Marked as resolved: the state it left was kept.");
            return 0;
        }

        // Listing also notices changes a crashed run left unfinished (unless a change is running right now).
        List<JournalEntry> interrupted = [];
        try
        {
            interrupted = new TransactionEngine(ActionCatalog.Load(options.Packs ?? DefaultPacksRoot()), journal).CheckInterrupted();
        }
        catch (EngineException)
        {
            stdout.WriteLine("A change is running right now.");
        }

        if (options.Positional.Count > 0)
        {
            var entry = journal.Load(options.Positional[0]) ?? throw new EngineException($"No journal entry '{options.Positional[0]}'.");
            PrintEntry(entry, stdout, detailed: true);
            return 0;
        }

        var entries = journal.List(options.Last);
        if (entries.Count == 0)
            stdout.WriteLine("The journal is empty.");
        foreach (var entry in entries)
            PrintEntry(entry, stdout, detailed: false);
        if (journal.SafetyStop is { } stop)
            stdout.WriteLine($"SAFETY STOP active: {stop}");
        foreach (var entry in interrupted)
            stdout.WriteLine($"INTERRUPTED: {entry.Id} {entry.ActionId}. {Journal.HowToSettle(entry)}");
        return 0;
    }

    private static int SafetyStop(Journal journal, Options options, TextWriter stdout)
    {
        if (options.Positional is ["clear"])
        {
            journal.ClearSafetyStop();
            stdout.WriteLine("Safety stop cleared.");
            return 0;
        }

        stdout.WriteLine(journal.SafetyStop is { } stop ? $"Safety stop active: {stop}" : "No safety stop is active.");
        return 0;
    }

    private static int Fail(TextWriter stdout, string message)
    {
        stdout.WriteLine(message);
        return 1;
    }

    private static void PrintEntry(JournalEntry entry, TextWriter stdout, bool detailed)
    {
        var what = entry.UndoOf is null ? entry.ActionId : $"undo of {entry.UndoOf} ({entry.ActionId})";
        var undone = entry.UndoneBy is null ? "" : $"  [undone by {entry.UndoneBy}]";
        stdout.WriteLine($"{entry.Id}  {entry.Outcome,-19} {what}{undone}");
        if (!detailed)
            return;

        // An exec's argv repeats its command, split exactly, for recipes; command is the one to read.
        var shown = entry.Parameters.Where(p => !(entry.ActionId == JumpBag.Engine.Session.ExecRunner.ActionId && p.Key == "argv")).ToList();
        if (shown.Count > 0)
            stdout.WriteLine($"  parameters: {string.Join(", ", shown.Select(p => $"{p.Key}={p.Value}"))}");
        foreach (var step in entry.Steps)
        {
            // A skipped restore point is information, not a failure of the change.
            var mark = step.Ok ? "ok  " : step.Phase == "restore-point" ? "note" : "FAIL";
            stdout.WriteLine($"  {mark} {step.Phase,-15} {step.Name}: {step.Detail}");
        }
        if (entry.Error is { } error)
            stdout.WriteLine($"  {error}");
    }

    private sealed class Options
    {
        public List<string> Positional { get; } = [];
        public Dictionary<string, string> Parameters { get; } = new(StringComparer.Ordinal);
        public bool Yes { get; private set; }
        public string? Reason { get; private set; }
        public string? Packs { get; set; }
        public string? Journal { get; private set; }
        public int Last { get; private set; } = 20;
        public string? Since { get; private set; }
        public bool List { get; private set; }
        public bool Ids { get; private set; }
        public HashSet<string>? Only { get; private set; }

        /// <summary>--only as it was typed, for the command undo --since suggests.</summary>
        public string? OnlyText { get; private set; }
        public string? Error { get; private set; }

        public string Target() => Positional.Count > 0 ? Positional[0] : throw new EngineException("Name the action or journal entry.");

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                switch (arg)
                {
                    case "--yes":
                        options.Yes = true;
                        break;
                    case "--reason" when i + 1 < args.Length:
                        options.Reason = args[++i];
                        break;
                    case "--packs" when i + 1 < args.Length:
                        options.Packs = Path.GetFullPath(args[++i]);
                        break;
                    case "--journal" when i + 1 < args.Length:
                        options.Journal = Path.GetFullPath(args[++i]);
                        break;
                    case "--since" when i + 1 < args.Length:
                        options.Since = args[++i];
                        break;
                    case "--list":
                        options.List = true;
                        break;
                    case "--ids":
                        options.Ids = true;
                        break;
                    case "--only" when i + 1 < args.Length:
                        options.OnlyText = args[++i];
                        options.Only = [.. options.OnlyText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
                        break;
                    case "--last" when i + 1 < args.Length && int.TryParse(args[i + 1], out var last):
                        options.Last = last;
                        i++;
                        break;
                    default:
                        if (arg.StartsWith("--", StringComparison.Ordinal))
                        {
                            options.Error = $"Unknown option: {arg}";
                        }
                        else if (arg.IndexOf('=') is > 0 and var eq && options.Positional.Count > 0)
                        {
                            options.Parameters[arg[..eq]] = arg[(eq + 1)..];
                        }
                        else
                        {
                            options.Positional.Add(arg);
                        }

                        break;
                }
            }

            return options;
        }
    }
}
