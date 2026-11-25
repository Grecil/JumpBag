using Agent.Core.Safety;
using Agent.Engine;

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

        Journal journal;
        try
        {
            journal = new Journal(ResolveLocations(options, stderr));
        }
        catch (EngineException ex)
        {
            stderr.WriteLine(ex.Message);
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
    /// Picks the journal (and, through options.Packs, the packs) and, when this process is elevated,
    /// refuses anything a normal account could change: this program's own folder, the packs and the
    /// journal. Elevated runs default to the machine install (%ProgramFiles%\Agent) and the machine
    /// journal (%ProgramData%\Agent\journal). --allow-untrusted overrides it, for developing packs.
    /// </summary>
    private static string ResolveLocations(Options options, TextWriter stderr)
    {
        if (!Agent.Core.Insight.Elevation.IsElevated())
        {
            options.Packs ??= DefaultPacksRoot();
            return options.Journal ?? Journal.DefaultDirectory;
        }

        // Environment variables live in the user's own registry hive, so they can't choose locations here.
        options.Packs ??= TrustedLocations.MachinePacks;
        var journal = options.Journal ?? TrustedLocations.MachineJournal;
        if (options.Journal is null && !Directory.Exists(journal))
            TrustedLocations.CreateAdminOnly(journal);

        if (options.AllowUntrusted)
        {
            stderr.WriteLine("Warning: --allow-untrusted: running elevated with locations a normal account may be able to change.");
            return journal;
        }

        var checks = new[]
        {
            ("This copy of agent.exe", AppContext.BaseDirectory, $"Run the machine install instead: {Path.Combine(TrustedLocations.MachineCli, "agent.exe")} (install.ps1 -Machine)."),
            ("The packs folder", options.Packs, "Use the machine install's packs (install.ps1 -Machine), or pass --allow-untrusted while developing packs."),
            ("The journal", journal, "Use the machine journal (the default when elevated)."),
        };
        foreach (var (what, path, fix) in checks)
        {
            if (TrustedLocations.WhyNotAdminOnly(path) is { } why)
                throw new EngineException($"{what} isn't safe to use with administrator rights: {why} {fix}");
        }

        options.Trusted = true; // elevated, and everything it uses is admin-only: a SYSTEM backstop task may run it
        return journal;
    }

    /// <summary>The engine, with the dead-man's switch backstop armed for trusted elevated runs.</summary>
    private static TransactionEngine Engine(ActionCatalog catalog, Journal journal, Options options, TextWriter? stderr = null) =>
        new(catalog, journal, new EngineOptions
        {
            DeadmanBackstop = options.Trusted && Environment.ProcessPath is { } exe
                ? (entry, window) => DeadmanBackstop.Arm(entry.Id, window, exe, journal.Directory, options.Packs!, message => stderr?.WriteLine(message))
                : null,
        });

    private static ActionCatalog Catalog(Options options, TextWriter stderr)
    {
        var root = options.Packs ?? DefaultPacksRoot();
        var catalog = ActionCatalog.Load(root);
        foreach (var problem in catalog.Problems)
            stderr.WriteLine(problem);
        return catalog;
    }

    internal static string DefaultPacksRoot()
    {
        if (Environment.GetEnvironmentVariable("AGENT_PACKS") is { Length: > 0 } custom)
            return custom;

        // A "packs" folder in the current directory is only used inside this project's own checkout.
        // Anywhere else it could be someone else's packs, and passing validation is not the same as trust.
        var cwd = Environment.CurrentDirectory;
        if (File.Exists(Path.Combine(cwd, "Agent.slnx")) && Directory.Exists(Path.Combine(cwd, "packs")))
            return Path.Combine(cwd, "packs");

        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agent", "packs");
        var besideExe = Path.Combine(AppContext.BaseDirectory, "packs");
        return Directory.Exists(installed) || !Directory.Exists(besideExe) ? installed : besideExe;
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
        var plan = new TransactionEngine(catalog, journal).Plan(options.Target(), options.Parameters);
        stdout.WriteLine($"{plan.Action.Id}: {plan.Action.Manifest.Title}");
        foreach (var step in plan.Steps)
            stdout.WriteLine($"  {step}");

        if (plan.CanRun)
        {
            stdout.WriteLine("Nothing has been changed. Use 'agent run' with the same arguments to apply it.");
            return 0;
        }

        stdout.WriteLine("This action can't run yet:");
        foreach (var problem in plan.Problems)
            stdout.WriteLine($"  - {problem}");
        return 1;
    }

    private static int RunAction(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        var entry = Engine(catalog, journal, options, stdout).Run(options.Target(), options.Parameters, new RunRequest(options.Yes, "cli", options.Reason));
        PrintEntry(entry, stdout, detailed: true);
        if (entry.Outcome == Outcomes.Committed && !entry.Irreversible)
            stdout.WriteLine($"Undo with: agent undo {entry.Id}");
        return entry.Outcome == Outcomes.Committed ? 0 : 1;
    }

    private static int Undo(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        var entry = Engine(catalog, journal, options, stdout).Undo(options.Target(), new RunRequest(options.Yes, "cli", options.Reason));
        PrintEntry(entry, stdout, detailed: true);
        return entry.Outcome == Outcomes.Undone ? 0 : 1;
    }

    private static int ShowJournal(Journal journal, Options options, TextWriter stdout)
    {
        if (options.Positional is ["settle", var settleId])
        {
            // Run by the dead-man's switch backstop task (as SYSTEM) after agent.exe stopped mid-window.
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
            PrintEntry(engine.ResolveInterrupted(id), stdout, detailed: false);
            stdout.WriteLine("Marked as resolved: the state it left was kept.");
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
            stdout.WriteLine($"INTERRUPTED: {entry.Id} {entry.ActionId}. Undo it with 'agent undo {entry.Id}', or keep it with 'agent journal resolve {entry.Id}'.");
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

    private static void PrintEntry(JournalEntry entry, TextWriter stdout, bool detailed)
    {
        var what = entry.UndoOf is null ? entry.ActionId : $"undo of {entry.UndoOf} ({entry.ActionId})";
        var undone = entry.UndoneBy is null ? "" : $"  [undone by {entry.UndoneBy}]";
        stdout.WriteLine($"{entry.Id}  {entry.Outcome,-19} {what}{undone}");
        if (!detailed)
            return;

        if (entry.Parameters.Count > 0)
            stdout.WriteLine($"  parameters: {string.Join(", ", entry.Parameters.Select(p => $"{p.Key}={p.Value}"))}");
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
        public bool AllowUntrusted { get; private set; }
        public bool Trusted { get; set; }
        public string? Reason { get; private set; }
        public string? Packs { get; set; }
        public string? Journal { get; private set; }
        public int Last { get; private set; } = 20;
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
                    case "--allow-untrusted":
                        options.AllowUntrusted = true;
                        break;
                    case "--yes":
                        options.Yes = true;
                        break;
                    case "--reason" when i + 1 < args.Length:
                        options.Reason = args[++i];
                        break;
                    case "--packs" when i + 1 < args.Length:
                        options.Packs = args[++i];
                        break;
                    case "--journal" when i + 1 < args.Length:
                        options.Journal = args[++i];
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
