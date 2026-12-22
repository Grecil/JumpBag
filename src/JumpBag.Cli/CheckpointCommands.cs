using System.Globalization;
using JumpBag.Core.Insight;
using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;

/// <summary>jumpbag checkpoint, capture, diff and rollback: the net for changes made outside JumpBag's actions.</summary>
internal static class CheckpointCommands
{
    public static int Run(string command, string[] args, TextWriter stdout, TextWriter stderr)
    {
        var positional = new List<string>();
        var areas = new List<string>();
        var registry = new List<string>();
        var files = new List<string>();
        string? name = null, journalDir = null, checkpointsDir = null;
        bool yes = false, json = false, restorePoint = true;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--area" when i + 1 < args.Length: areas.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--registry" when i + 1 < args.Length: registry.Add(args[++i]); break;
                case "--file" when i + 1 < args.Length: files.Add(args[++i]); break;
                case "--name" when i + 1 < args.Length: name = args[++i]; break;
                case "--journal" when i + 1 < args.Length: journalDir = args[++i]; break;
                case "--checkpoints" when i + 1 < args.Length: checkpointsDir = args[++i]; break;
                case "--yes": yes = true; break;
                case "--json": json = true; break;
                case "--no-restore-point": restorePoint = false; break;
                default:
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        stderr.WriteLine($"Unknown option for {command}: {args[i]}");
                        return 2;
                    }

                    positional.Add(args[i]);
                    break;
            }
        }

        var known = command == "checkpoint" ? TimeMachine.AreaNames : TimeMachine.ChangeAreas;
        if (areas.FirstOrDefault(a => !known.Contains(a)) is { } unknown)
        {
            stderr.WriteLine($"Unknown area '{unknown}'. Areas: {string.Join(", ", known)}.");
            return 2;
        }

        // 'list' and 'delete' are subcommands, never checkpoint names: 'checkpoint delete' without an id is a mistake.
        if (command == "checkpoint" && positional is ["list" or "delete", ..] && positional is not (["list"] or ["delete", _]))
        {
            stderr.WriteLine("Usage: jumpbag checkpoint list | jumpbag checkpoint delete <id>. Nothing was changed.");
            return 2;
        }

        if (command == "capture" && (areas.Count > 0 || registry.Count > 0 || files.Count > 0 || !restorePoint))
        {
            stderr.WriteLine("capture takes only what to save (a registry key, service:<name>, task:<path>, a file or folder) and --name. Nothing was changed.");
            return 2;
        }

        var store = new CheckpointStore(checkpointsDir ?? CheckpointStore.DefaultDirectory);
        var journal = new Journal(journalDir ?? Journal.DefaultDirectory);
        var machine = new TimeMachine(store, journal);
        var reference = positional.Count > 0 ? string.Join(' ', positional) : name; // a name can have spaces

        // Saving one deletes the oldest, and delete deletes what a record names: elevated, only in a store no other
        // account can change. Rollback checks once it's going to change something.
        if ((command == "capture" || (command == "checkpoint" && positional is not ["list"])) && ActionCommands.Elevated
            && JumpBag.Core.Safety.OtherWriters.Refusal(ActionCommands.DefaultPacksRoot(), journal.Directory, store.Directory) is { } why)
        {
            stderr.WriteLine(why);
            return 1;
        }

        try
        {
            return command switch
            {
                "checkpoint" when positional is ["list"] => List(store, stdout),
                "checkpoint" when positional is ["delete", var id] => Delete(store, id, stdout, stderr),
                "checkpoint" => Checkpoint(machine, reference, areas, registry, files, restorePoint, stdout),
                "capture" => Capture(machine, positional, name, stdout, stderr),
                "diff" => Diff(machine, reference, areas, json, stdout, stderr),
                "rollback" => Rollback(machine, journal, reference, areas, yes, stdout, stderr),
                _ => 2,
            };
        }
        catch (EngineException ex)
        {
            stderr.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int Checkpoint(TimeMachine machine, string? name, List<string> areas, List<string> registry, List<string> files, bool restorePoint, TextWriter stdout)
    {
        var info = machine.Create(new CheckpointRequest(
            name,
            Areas: areas.Count > 0 ? areas : null,
            RegistryRoots: registry.Count > 0 ? [.. TimeMachine.DefaultRegistryRoots, .. registry.SelectMany(RegistryKeys)] : null,
            Files: files.Count > 0 ? [.. TimeMachine.DefaultFiles, .. files.Select(Path.GetFullPath)] : null,
            RestorePoint: restorePoint));
        Describe(info, stdout);
        stdout.WriteLine($"Later: 'jumpbag diff {info.Id}' lists what changed since; 'jumpbag rollback {info.Id}' puts it back.");
        return 0;
    }

    /// <summary>
    /// capture HKLM\...\Key | service:Name | task:\Path | C:\file-or-folder: a small checkpoint of just those, taken
    /// before one change made by hand.
    /// </summary>
    private static int Capture(TimeMachine machine, List<string> targets, string? name, TextWriter stdout, TextWriter stderr)
    {
        if (targets.Count == 0 || targets.Any(t => t.Trim().ToLowerInvariant() is "service:" or "task:"))
        {
            stderr.WriteLine("Name what to capture: a registry key (HKLM\\...), service:<name>, task:<path> or a file or folder.");
            return 2;
        }

        var registry = new List<string>();
        var tasks = new List<string>();
        var files = new List<string>();
        foreach (var target in targets)
        {
            if (target.StartsWith("service:", StringComparison.OrdinalIgnoreCase))
                registry.AddRange(RegistryKeys($@"HKLM\SYSTEM\CurrentControlSet\Services\{target[8..].Trim()}"));
            else if (target.StartsWith("task:", StringComparison.OrdinalIgnoreCase))
                tasks.Add(TimeMachine.TaskFor(target[5..]));
            else if (TimeMachine.RegistryKeysFor(target) is { } keys)
                registry.AddRange(keys);
            else
                files.Add(Path.GetFullPath(target));
        }

        var areas = new List<string>();
        if (registry.Count > 0)
            areas.Add("registry");
        if (tasks.Count > 0)
            areas.Add("tasks");
        if (files.Count > 0)
            areas.Add("files");
        var info = machine.Create(new CheckpointRequest(name ?? string.Join(", ", targets), CheckpointKinds.Capture, areas, registry, files, tasks));
        Describe(info, stdout);
        stdout.WriteLine($"After the change: 'jumpbag diff {info.Id}' shows it; 'jumpbag rollback {info.Id}' puts it back.");
        return 0;
    }

    private static IReadOnlyList<string> RegistryKeys(string target) =>
        TimeMachine.RegistryKeysFor(target) ?? throw new EngineException($"{target} isn't a registry key. Write it as HKLM\\..., HKCU\\... or HKCR\\.... Nothing was saved.");

    private static void Describe(CheckpointInfo info, TextWriter stdout)
    {
        stdout.WriteLine($"Checkpoint {info.Label}: {string.Join(", ", info.Areas)} ({Size(info.Bytes)}){(info.Elevated ? "" : ", without administrator rights")}.");
        if (info.RestorePoint is { } restore)
            stdout.WriteLine($"Restore point: {restore}.");
        foreach (var note in info.Notes)
            stdout.WriteLine($"  note: {note}");
    }

    private static int List(CheckpointStore store, TextWriter stdout)
    {
        var all = store.List();
        if (all.Count == 0)
        {
            stdout.WriteLine("No checkpoints yet. 'jumpbag checkpoint [name]' takes one.");
            return 0;
        }

        foreach (var info in all)
            stdout.WriteLine($"{info.Id}  {info.Created.LocalDateTime:yyyy-MM-dd HH:mm}  {info.Kind,-15} {Size(info.Bytes),9}  {info.Name}");
        stdout.WriteLine($"The newest {CheckpointStore.Keep} full checkpoints are kept, and the newest {CheckpointStore.Keep} captures and before-rollback ones; a checkpoint holding set-aside files is kept until you delete it.");
        return 0;
    }

    private static int Delete(CheckpointStore store, string id, TextWriter stdout, TextWriter stderr)
    {
        if (store.Find(id) is not { } info || !store.Delete(info.Id))
        {
            stderr.WriteLine($"No checkpoint '{id}'.");
            return 1;
        }

        stdout.WriteLine($"Deleted checkpoint {info.Label}.");
        return 0;
    }

    private static CheckpointInfo Find(TimeMachine machine, string? reference) =>
        machine.Store.Find(reference) ?? throw new EngineException(reference is null
            ? machine.Store.List().FirstOrDefault() is { } newest
                ? $"No full checkpoint yet; the newest saved state is {newest.Kind} {newest.Label}. Name it, or 'jumpbag checkpoint list' lists them."
                : "No checkpoint yet. 'jumpbag checkpoint [name]' takes one."
            : $"No checkpoint '{reference}'. 'jumpbag checkpoint list' lists them.");

    private static int Diff(TimeMachine machine, string? reference, List<string> areas, bool json, TextWriter stdout, TextWriter stderr)
    {
        var checkpoint = Find(machine, reference);
        var diff = machine.Diff(checkpoint, areas.Count > 0 ? areas : null);
        if (json)
        {
            stdout.WriteLine(InsightJson.Serialize(new { checkpoint = diff.Checkpoint, changes = diff.Changes, notes = diff.Notes }));
            return 0;
        }

        stdout.WriteLine($"Since checkpoint {checkpoint.Label}, {checkpoint.Created.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}:");
        PrintChanges(diff.Changes, stdout);
        foreach (var note in diff.Notes)
            stdout.WriteLine($"  note: {note}");
        if (diff.CanPutBack.Count > 0)
            stdout.WriteLine($"{diff.CanPutBack.Count} change(s) can be put back: 'jumpbag rollback {checkpoint.Id}' shows how.");
        return 0;
    }

    /// <summary>What rollback does with a change: the other way round from how diff shows it.</summary>
    private static string PutBack(Change change) => change.What switch
    {
        "changed" => $"set      {change.Item}: {change.After} -> {change.Before}",
        "added" => $"remove   {change.Item}{(change.After is null ? "" : $" ({change.After})")}",
        _ => $"restore  {change.Item}{(change.Before is null ? "" : $": {change.Before}")}",
    };

    private static void PrintChanges(IEnumerable<Change> changes, TextWriter stdout, bool hazards = false)
    {
        var any = false;
        foreach (var group in changes.GroupBy(c => c.Area))
        {
            any = true;
            stdout.WriteLine($"{group.Key} ({group.Count()})");
            foreach (var change in group)
            {
                stdout.WriteLine($"  {(hazards ? PutBack(change) : change.ToString())}{(change.By is null ? "" : $"   [by {change.By}]")}");
                if (change.CantPutBack is { } why)
                    stdout.WriteLine($"      not put back: {why}");
                if (hazards && change.Hazard is { } hazard)
                    stdout.WriteLine($"      HAZARD: {hazard}");
            }
        }

        if (!any)
            stdout.WriteLine("  Nothing changed.");
    }

    private static int Rollback(TimeMachine machine, Journal journal, string? reference, List<string> areas, bool yes, TextWriter stdout, TextWriter stderr)
    {
        var checkpoint = Find(machine, reference);
        var only = areas.Count > 0 ? areas : null;
        if (!yes)
        {
            var diff = machine.Diff(checkpoint, only);
            stdout.WriteLine($"Rollback to checkpoint {checkpoint.Label} would put back:");
            PrintChanges(diff.CanPutBack, stdout, hazards: true);
            if (diff.CantPutBack.Count > 0)
            {
                stdout.WriteLine("Not put back:");
                PrintChanges(diff.CantPutBack, stdout);
            }

            foreach (var note in diff.Notes)
                stdout.WriteLine($"  note: {note}");
            if (machine.WhyNot(checkpoint, diff) is { } why)
            {
                stdout.WriteLine(why);
                return 1;
            }

            if (journal.SafetyStop is { } stop)
            {
                stdout.WriteLine($"A safety stop is active ({stop}): rollback doesn't run until a person checks the system and runs 'jumpbag safety-stop clear'.");
                return 1;
            }

            if (diff.CanPutBack.Count == 0)
                return 0;
            stdout.WriteLine("It saves the current state first, so the rollback itself can be rolled back. Some settings apply only after Explorer restarts, you sign out or Windows restarts.");
            stdout.WriteLine(diff.CanPutBack.Any(c => c.Hazard is not null)
                ? "Nothing has been changed. This includes hazards: tell the person what can go wrong and the way back, and run it with --yes only after they agree."
                : "Nothing has been changed. Run it with --yes after the person agrees.");
            return 0;
        }

        if (ActionCommands.Elevated && JumpBag.Core.Safety.OtherWriters.Refusal(ActionCommands.DefaultPacksRoot(), journal.Directory, machine.Store.Directory) is { } refused)
        {
            stderr.WriteLine(refused);
            return 1;
        }

        var result = machine.Rollback(checkpoint, only);
        foreach (var (change, ok, detail) in result.Results.Where(r => !r.Ok))
            stdout.WriteLine($"  FAILED {change.Area}: {change.Item}: {detail}");
        stdout.WriteLine($"{result.Results.Count(r => r.Ok)} change(s) put back. Journal entry {result.Entry.Id}. The state before this rollback is checkpoint {result.Before.Id}.");
        if (result.StillDifferent.Count > 0)
        {
            stdout.WriteLine("Still different from the checkpoint:");
            PrintChanges(result.StillDifferent, stdout);
        }

        if (result.NotPutBack.Count > 0)
        {
            stdout.WriteLine("Not put back:");
            PrintChanges(result.NotPutBack, stdout);
        }

        foreach (var note in result.Notes)
            stdout.WriteLine($"  note: {note}");
        stdout.WriteLine("Some settings apply only after Explorer restarts, you sign out or Windows restarts.");
        return result.Complete ? 0 : 1;
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / 1024.0 / 1024:0.#} MB",
    };
}
