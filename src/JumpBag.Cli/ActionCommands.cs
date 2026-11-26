using JumpBag.Core.Safety;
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
    /// journal. Elevated runs default to the machine install (%ProgramFiles%\JumpBag) and the machine
    /// journal (%ProgramData%\JumpBag\journal). --allow-untrusted overrides it, for developing packs.
    /// </summary>
    private static string ResolveLocations(Options options, TextWriter stderr)
    {
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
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
            ("This copy of jumpbag.exe", AppContext.BaseDirectory, $"Run the machine install instead: {Path.Combine(TrustedLocations.MachineCli, "jumpbag.exe")} ({TrustedLocations.InstallHint})."),
            ("The packs folder", options.Packs, $"Use the machine install's packs ({TrustedLocations.InstallHint}), or pass --allow-untrusted while developing packs."),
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
    private static TransactionEngine Engine(ActionCatalog catalog, Journal journal, Options options, TextWriter? stderr = null, bool forPlan = false) =>
        new(catalog, journal, new EngineOptions
        {
            InService = InService,
            // Only plans count on the service; run and undo hand admin changes to it themselves (Forward).
            ServiceAvailable = forPlan && !InService && JumpBag.Core.Service.ActionServiceClient.IsInstalled(),
            DeadmanBackstop = options.Trusted && Environment.ProcessPath is { } exe
                ? (entry, window) => DeadmanBackstop.Arm(entry.Id, window, exe, journal.Directory, options.Packs!, message => stderr?.WriteLine(message))
                : null,
        });

    /// <summary>Started by the JumpBag service, which passes --yes only after a person approved at the desktop.</summary>
    private static bool InService => JumpBag.Core.Service.ActionServiceClient.InServiceSession();

    private static bool Elevated => JumpBag.Core.Insight.Elevation.IsElevated();

    private static string RequestedBy => InService ? "service" : "cli";

    /// <summary>
    /// Hands a change that needs administrator rights to the JumpBag service, which asks the person at the
    /// desktop and runs it. Null when the service isn't running.
    /// </summary>
    private static int? Forward(JumpBag.Core.Service.ServiceRequest request, TextWriter stdout)
    {
        if (!JumpBag.Core.Service.ActionServiceClient.IsInstalled())
            return null;

        stdout.WriteLine("Asking for approval in a Windows dialog on the desktop (the JumpBag service runs it once approved)...");
        stdout.Flush();
        var response = JumpBag.Core.Service.ActionServiceClient.Send(request) ?? NoAnswer;
        stdout.WriteLine(response.Output);
        return response.Exit;
    }

    private static readonly JumpBag.Core.Service.ServiceResponse NoAnswer = new(1,
        "The JumpBag service didn't answer (stopped, or busy with another change). Nothing was changed. Try again shortly, or check it with Get-Service JumpBag.");

    /// <summary>
    /// Approval for a Confirm-tier change jumpbag.exe runs itself. With the JumpBag service installed, it comes
    /// only from the service's dialog on the desktop and --yes counts for nothing; if the service doesn't
    /// answer, the change is refused. Without the service, --yes (given after the person agreed in chat)
    /// is all there is. In the service's own jumpbag.exe, --yes means the dialog said Yes.
    /// </summary>
    private static bool? Approve(JumpBag.Core.Service.ServiceRequest request, Options options, TextWriter stdout)
    {
        if (InService || !JumpBag.Core.Service.ActionServiceClient.IsInstalled())
            return options.Yes;

        stdout.WriteLine("Asking for approval in a Windows dialog on the desktop...");
        stdout.Flush();
        var response = JumpBag.Core.Service.ActionServiceClient.Send(request) ?? NoAnswer;
        if (response.Exit == 0)
            return true;

        stdout.WriteLine(response.Output);
        return null; // not approved: stop without running
    }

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
        if (Environment.GetEnvironmentVariable("JUMPBAG_PACKS") is { Length: > 0 } custom)
            return custom;

        // A "packs" folder in the current directory is only used inside this project's own checkout.
        // Anywhere else it could be someone else's packs, and passing validation is not the same as trust.
        var cwd = Environment.CurrentDirectory;
        if (File.Exists(Path.Combine(cwd, "JumpBag.slnx")) && Directory.Exists(Path.Combine(cwd, "packs")))
            return Path.Combine(cwd, "packs");

        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "packs");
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
        var plan = Engine(catalog, journal, options, forPlan: true).Plan(options.Target(), options.Parameters);
        stdout.WriteLine($"{plan.Action.Id}: {plan.Action.Manifest.Title}");
        foreach (var step in plan.Steps)
            stdout.WriteLine($"  {step}");
        foreach (var warning in plan.Warnings)
            stdout.WriteLine($"  Warning: {warning}");

        if (plan.CanRun)
        {
            if (journal.SafetyStop is { } stop)
                stdout.WriteLine($"A safety stop is active ({stop}); approving runs this anyway.");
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
        var id = options.Target();
        var manifest = catalog.Find(id)?.Manifest;

        // Administrator rights come from the JumpBag service, approved at the desktop, not from this terminal.
        if (manifest is { Elevation: "required", RunsAsUser: false } && !Elevated && !InService
            && Forward(new JumpBag.Core.Service.ServiceRequest("run", id, new Dictionary<string, string>(options.Parameters), options.Reason), stdout) is { } exit)
        {
            return exit;
        }

        var engine = Engine(catalog, journal, options, stdout);
        var approved = options.Yes;
        if (manifest?.Tier == "confirm" && engine.Plan(id, options.Parameters).CanRun)
        {
            var request = new JumpBag.Core.Service.ServiceRequest("approve", id, new Dictionary<string, string>(options.Parameters));
            if (Approve(request, options, stdout) is not { } yes)
                return 1;
            approved = yes;
        }

        var entry = engine.Run(id, options.Parameters, new RunRequest(approved, RequestedBy, options.Reason));
        PrintEntry(entry, stdout, detailed: true);
        if (entry.Outcome == Outcomes.Committed && !entry.Irreversible)
            stdout.WriteLine($"Undo with: jumpbag undo {entry.Id}");
        return entry.Outcome == Outcomes.Committed ? 0 : 1;
    }

    private static int Undo(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        if (options.Since is not null)
            return UndoSince(catalog, journal, options, stdout);

        var id = options.Target();
        var original = journal.Load(id);

        // Not in this account's journal: a change made with administrator rights, undone by the service.
        if (original is null && !Elevated && !InService
            && Forward(new JumpBag.Core.Service.ServiceRequest("undo", id), stdout) is { } exit)
        {
            return exit;
        }

        var approved = options.Yes;
        if (original is { Tier: "confirm" })
        {
            var request = new JumpBag.Core.Service.ServiceRequest("approve-undo", original.Id, new Dictionary<string, string> { ["action"] = original.ActionId });
            if (Approve(request, options, stdout) is not { } yes)
                return 1;
            approved = yes;
        }

        var entry = Engine(catalog, journal, options, stdout).Undo(id, new RunRequest(approved, RequestedBy, options.Reason));
        PrintEntry(entry, stdout, detailed: true);
        return entry.Outcome == Outcomes.Undone ? 0 : 1;
    }

    /// <summary>
    /// jumpbag undo --since &lt;entry&gt;: that change and every later one, in this account's journal and the
    /// service's, newest first, after one approval. Lists them (and the irreversible ones it leaves) first, and
    /// stops at the first that fails. --list only lists (the service uses it to build its dialog); --ids lists ids.
    /// </summary>
    private static int UndoSince(ActionCatalog catalog, Journal journal, Options options, TextWriter stdout)
    {
        var since = options.Since!;
        var machine = MachineJournal();

        // The range starts at the named change's start time, wherever it is; a time (from the service's own
        // listing of a range that starts with the user's change) works the same way.
        DateTimeOffset from;
        var startEntry = since.Contains('T', StringComparison.Ordinal) ? null : journal.Load(since) ?? machine?.Load(since);
        if (startEntry is not null)
            from = startEntry.Started;
        else if (since.Contains('T', StringComparison.Ordinal) && DateTimeOffset.TryParse(since, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var time))
            from = time;
        else
            return Fail(stdout, $"No change {since} in the journal. 'jumpbag journal' lists them.");

        var window = from.AddSeconds(-1);
        var plan = GroupUndo.Plan(since, journal.Since(window), machine?.Since(window));
        if (options.Only is { } only)
            plan = GroupUndo.Only(plan, only); // exactly these changes (a fixer's own), not everything since
        if (options.List)
        {
            // Nothing on this side of the range is an empty list, not a failure.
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

        var hasMachine = plan.ToUndo.Any(i => i.Side == JournalSide.Machine);

        // Check what would stop the group halfway before undoing any of it.
        if (Elevated && !InService && options.Journal is null && Directory.Exists(Journal.DefaultDirectory)
            && GroupUndo.Plan(from.ToString("o", System.Globalization.CultureInfo.InvariantCulture), new Journal(Journal.DefaultDirectory).Since(window), null) is { Error: null, ToUndo.Count: > 0 } own
            && (options.Only is null || own.ToUndo.Any(i => options.Only.Contains(i.Entry.Id))))
            return Fail(stdout, "Some changes in this range were made by your account and are in its own journal, which an elevated terminal doesn't use. Run jumpbag undo --since from a normal terminal: it undoes yours, and the JumpBag service the administrator ones. Nothing was changed.");
        if (hasMachine && !Elevated && !JumpBag.Core.Insight.Elevation.UserIsAdministrator())
            return Fail(stdout, "Some of these were made with administrator rights, and your account isn't an administrator, so the JumpBag service won't undo them. Ask an administrator to run this. Nothing was changed.");

        bool approved;
        var batchAsked = false;
        if (JumpBag.Core.Service.ActionServiceClient.IsInstalled() && !InService)
        {
            // One dialog for the whole group: the service lists its own changes from its journal; ours go as ids.
            var mine = plan.ToUndo.Where(i => i.Side == JournalSide.User)
                .Select((i, n) => (Key: $"u{n}", Value: $"{i.Entry.Id} {i.Entry.ActionId}"))
                .ToDictionary(p => p.Key, p => p.Value);
            if (options.Only is not null)
                mine["only"] = string.Join(',', options.Only);
            batchAsked = true;
            var target = startEntry is not null && machine?.Load(since) is not null
                ? since
                : from.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            stdout.WriteLine("Asking for approval in a Windows dialog on the desktop...");
            stdout.Flush();
            var response = JumpBag.Core.Service.ActionServiceClient.Send(new JumpBag.Core.Service.ServiceRequest("approve-undo-batch", target, mine)) ?? NoAnswer;
            if (response.Exit != 0)
                return Fail(stdout, response.Output);
            approved = true;
        }
        else if (hasMachine)
        {
            return Fail(stdout, "Some of these were made with administrator rights: undoing them needs the JumpBag service, or an elevated terminal with the machine install. Nothing was changed.");
        }
        else
        {
            approved = options.Yes;
            if (!approved && plan.ToUndo.Any(i => i.Entry.Tier == "confirm"))
                return Fail(stdout, "Some of these are Confirm-tier changes: undoing them needs approval (--yes, after the person agreed). Nothing was changed.");
        }

        var engine = Engine(catalog, journal, options, stdout);
        var result = GroupUndo.Run(plan, item =>
        {
            if (item.Side == JournalSide.Machine)
            {
                var response = JumpBag.Core.Service.ActionServiceClient.Send(
                    new JumpBag.Core.Service.ServiceRequest("undo", item.Entry.Id, new Dictionary<string, string> { ["batch"] = "1" })) ?? NoAnswer;
                return (response.Exit == 0, response.Output.Trim());
            }

            var undo = engine.Undo(item.Entry.Id, new RunRequest(approved, RequestedBy, options.Reason ?? $"undo --since {since}"));
            return (undo.Outcome == Outcomes.Undone, undo.Error ?? undo.Outcome);
        });

        // Whatever is left of the approval goes now, rather than lasting its 15 minutes after a failure.
        if (batchAsked)
            JumpBag.Core.Service.ActionServiceClient.Send(new JumpBag.Core.Service.ServiceRequest("undo-batch-clear"));

        foreach (var item in result.Undone)
            stdout.WriteLine($"undone  {GroupUndo.Line(item)}");
        if (result.FailedAt is { } failed)
        {
            stdout.WriteLine($"FAILED  {GroupUndo.Line(failed)}: {result.Failure}");
            var left = result.Left.Count == 0 ? "none" : string.Join(", ", result.Left.Select(i => i.Entry.Id));
            stdout.WriteLine($"Stopped there. {result.Undone.Count} undone; not undone: {left}. 'jumpbag journal' and 'jumpbag safety-stop' show the state.");
            return 1;
        }

        stdout.WriteLine($"All {result.Undone.Count} change(s) undone.");
        return 0;
    }

    /// <summary>The machine journal, read-only, for a terminal without administrator rights.</summary>
    private static Journal? MachineJournal() =>
        !Elevated && Directory.Exists(TrustedLocations.MachineJournal) ? new Journal(TrustedLocations.MachineJournal) : null;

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
            if (journal.Load(id) is null && !Elevated && !InService
                && Forward(new JumpBag.Core.Service.ServiceRequest("resolve", id), stdout) is { } exit)
            {
                return exit;
            }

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

        var machine = MachineJournal();
        if (options.Positional.Count > 0)
        {
            var entry = journal.Load(options.Positional[0]) ?? machine?.Load(options.Positional[0])
                ?? throw new EngineException($"No journal entry '{options.Positional[0]}'.");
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
            stdout.WriteLine($"INTERRUPTED: {entry.Id} {entry.ActionId}. Undo it with 'jumpbag undo {entry.Id}', or keep it with 'jumpbag journal resolve {entry.Id}'.");

        // Changes made with administrator rights (through the service, or an elevated terminal) are kept apart.
        if (machine?.List(options.Last) is { Count: > 0 } elevated)
        {
            stdout.WriteLine();
            stdout.WriteLine("Changes made with administrator rights:");
            foreach (var entry in elevated)
                PrintEntry(entry, stdout, detailed: false);
            foreach (var entry in elevated.Where(e => e.Outcome == Outcomes.Interrupted))
                stdout.WriteLine($"INTERRUPTED: {entry.Id} {entry.ActionId}. Undo it with 'jumpbag undo {entry.Id}', or keep it with 'jumpbag journal resolve {entry.Id}'.");
        }

        if (machine?.SafetyStop is { } machineStop)
            stdout.WriteLine($"SAFETY STOP active for changes with administrator rights: {machineStop}");
        return 0;
    }

    private static int SafetyStop(Journal journal, Options options, TextWriter stdout)
    {
        var machine = MachineJournal();
        if (options.Positional is ["clear"])
        {
            if (journal.SafetyStop is not null || machine?.SafetyStop is null)
            {
                journal.ClearSafetyStop();
                stdout.WriteLine("Safety stop cleared.");
            }

            // The machine journal's stop needs administrator rights to clear: the service asks at the desktop.
            if (machine?.SafetyStop is not null)
            {
                return Forward(new JumpBag.Core.Service.ServiceRequest("safety-stop-clear"), stdout)
                    ?? Fail(stdout, "The safety stop for changes with administrator rights can only be cleared from an elevated terminal, or through the JumpBag service.");
            }

            return 0;
        }

        stdout.WriteLine(journal.SafetyStop is { } stop ? $"Safety stop active: {stop}" : "No safety stop is active.");
        if (machine?.SafetyStop is { } machineStop)
            stdout.WriteLine($"Safety stop active for changes with administrator rights: {machineStop}");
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
        public string? Since { get; private set; }
        public bool List { get; private set; }
        public bool Ids { get; private set; }
        public HashSet<string>? Only { get; private set; }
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
                        options.Only = [.. args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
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
