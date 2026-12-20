using System.Globalization;
using System.Text.Json.Nodes;
using JumpBag.Core.Insight;
using JumpBag.Core.Safety;

namespace JumpBag.Engine.Checkpoints;

/// <summary>What to save. Null lists mean the defaults: every area, the default registry roots and files, all tasks.</summary>
public sealed record CheckpointRequest(
    string? Name = null,
    string Kind = CheckpointKinds.Checkpoint,
    IReadOnlyCollection<string>? Areas = null,
    IReadOnlyList<string>? RegistryRoots = null,
    IReadOnlyList<string>? Files = null,
    IReadOnlyList<string>? Tasks = null,
    bool RestorePoint = false,
    string? RollbackTo = null);

public sealed record DiffResult(CheckpointInfo Checkpoint, List<Change> Changes, List<string> Notes)
{
    public List<Change> CanPutBack => Changes.Where(c => c.CantPutBack is null).ToList();
    public List<Change> CantPutBack => Changes.Where(c => c.CantPutBack is not null).ToList();
}

public sealed record RollbackResult(
    CheckpointInfo Checkpoint,
    CheckpointInfo Before,
    JournalEntry Entry,
    IReadOnlyList<(Change Change, bool Ok, string Detail)> Results,
    IReadOnlyList<Change> StillDifferent,
    IReadOnlyList<Change> NotPutBack,
    IReadOnlyList<string> Notes)
{
    public bool Complete => Entry.Outcome == Outcomes.Committed;
}

/// <summary>
/// Checkpoints, diff and rollback: the net for changes made outside JumpBag's actions (an agent's shell, a tweak
/// script, an installer). A checkpoint saves the areas tinkering changes; diff lists what differs now and which
/// JumpBag action did it, when one did; rollback puts it back after saving the current state, so a rollback can
/// itself be rolled back.
/// </summary>
public sealed class TimeMachine(CheckpointStore store, Journal journal)
{
    private static readonly ICheckpointArea[] AllAreas =
        [new RegistryArea(), new PowerArea(), new TasksArea(), new FilesArea(), new BootArea(), new FeaturesArea(), new AppsArea(), new DefenderArea()];

    public static IReadOnlyList<string> AreaNames { get; } = AllAreas.Select(a => a.Name).ToList();

    /// <summary>What a change can be filtered by with --area: the saved areas and the groups the registry is shown in.</summary>
    public static IReadOnlyList<string> ChangeAreas { get; } =
        ["registry", "services", "firewall", "power", "environment", "startup", "policies", "network", "drivers", "tasks", "files", "boot", "features", "apps", "defender"];

    public static IReadOnlyList<string> DefaultRegistryRoots => RegistryArea.DefaultRoots;

    public static IReadOnlyList<string> DefaultFiles => FilesArea.DefaultFiles;

    public CheckpointStore Store => store;

    public Func<bool> IsElevated { get; init; } = Elevation.IsElevated;

    public CheckpointInfo Create(CheckpointRequest request)
    {
        var areas = request.Areas is { Count: > 0 } chosen ? AllAreas.Where(a => chosen.Contains(a.Name)).ToList() : AllAreas.ToList();
        var info = new CheckpointInfo
        {
            Id = store.NewId(),
            Name = request.Name,
            Kind = request.Kind,
            Created = DateTimeOffset.Now,
            Elevated = IsElevated(),
            UserSid = CheckpointStore.CurrentUserSid(),
            Computer = Environment.MachineName,
            WindowsBuild = SystemCollector.WindowsBuild(),
            Areas = areas.Select(a => a.Name).ToList(),
            RegistryRoots = areas.Any(a => a is RegistryArea) ? (request.RegistryRoots ?? RegistryArea.DefaultRoots).ToList() : [],
            Files = areas.Any(a => a is FilesArea) ? (request.Files ?? FilesArea.DefaultFiles).ToList() : [],
            Tasks = (request.Tasks ?? []).ToList(),
            RollbackTo = request.RollbackTo,
        };

        var folder = store.FolderOf(info.Id);
        Directory.CreateDirectory(folder);
        var notes = areas.Select(_ => new List<string>()).ToArray();
        try
        {
            Parallel.For(0, areas.Count, i => areas[i].Capture(info, folder, notes[i]));
        }
        catch (Exception ex)
        {
            Directory.Delete(folder, recursive: true);
            throw new EngineException($"The checkpoint couldn't be taken: {EngineException.Describe(ex)}");
        }

        info.Notes = notes.SelectMany(n => n).ToList();
        if (request.RestorePoint)
            info.RestorePoint = RestorePoints.TryCreate($"JumpBag checkpoint {request.Name ?? info.Id}").Detail;
        info.Bytes = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        store.Save(info); // written last: a folder without it is an unfinished checkpoint, and is skipped
        store.Prune(spare: request.RollbackTo);
        return info;
    }

    public DiffResult Diff(CheckpointInfo checkpoint, IReadOnlyCollection<string>? areas = null)
    {
        var folder = store.FolderOf(checkpoint.Id);
        var saved = AllAreas.Where(a => checkpoint.Areas.Contains(a.Name)).ToList();
        var results = new List<Change>[saved.Count];
        var notes = saved.Select(_ => new List<string>()).ToArray();
        Parallel.For(0, saved.Count, i =>
        {
            results[i] = saved[i].Diff(checkpoint, folder, notes[i]);
            foreach (var change in results[i])
                change.Source = saved[i].Name;
        });

        var changes = results.SelectMany(r => r).Where(c => areas is not { Count: > 0 } || areas.Contains(c.Area)).ToList();
        var allNotes = notes.SelectMany(n => n).ToList();
        if (checkpoint.Elevated && !IsElevated())
            allNotes.Add("This checkpoint was taken with administrator rights and this diff runs without them: what can't be read now is left out.");
        if (UpdatedSince(checkpoint, SystemCollector.WindowsBuild()) is { } updated)
            allNotes.Add(updated);
        Attribute(checkpoint, changes);
        return new DiffResult(checkpoint, changes, allNotes);
    }

    /// <summary>What a Windows update since the checkpoint means for the list of changes. Null when there was none, or it isn't known.</summary>
    internal static string? UpdatedSince(CheckpointInfo checkpoint, string? now) =>
        checkpoint.WindowsBuild is { } then && now is not null && then != now
            ? $"Windows was updated since this checkpoint (build {then}, now {now}). Some of these changes can come from that update."
            : null;

    /// <summary>Names the JumpBag action that made a change, from what each journal entry since the checkpoint saved before it ran.</summary>
    private void Attribute(CheckpointInfo checkpoint, List<Change> changes)
    {
        var entries = journal.Since(checkpoint.Created).Where(e => e.UndoOf is null && e.Outcome == Outcomes.Committed).ToList();
        foreach (var entry in entries)
        {
            foreach (var captured in entry.Captured)
            {
                // A script capture's args are a single value, not an object.
                var args = captured.Args as JsonObject;
                var path = args?["path"]?.ToString() is { } raw ? RegistryPaths.Normalize(raw) : null;
                var name = args?["name"]?.ToString();
                foreach (var change in changes.Where(c => c.By is null))
                {
                    var matches = change.Key switch
                    {
                        RegChange reg when captured.Provider == "registry_value" && path is not null =>
                            reg.KeyPath.Equals(path, StringComparison.OrdinalIgnoreCase)
                            && (name is null || string.Equals(reg.ValueName ?? "", name.Equals("(default)", StringComparison.OrdinalIgnoreCase) ? "" : name, StringComparison.OrdinalIgnoreCase)),
                        RegChange reg when captured.Provider == "service_state" && name is not null =>
                            reg.KeyPath.Equals($@"HKLM\SYSTEM\CurrentControlSet\Services\{name}", StringComparison.OrdinalIgnoreCase),
                        _ => false,
                    };
                    if (matches)
                        change.By = $"{entry.Id} {entry.ActionId}";
                }
            }
        }
    }

    /// <summary>Why this rollback can't run here, or null.</summary>
    public string? WhyNot(CheckpointInfo checkpoint, DiffResult diff)
    {
        if (checkpoint.UserSid.Length > 0 && checkpoint.UserSid != CheckpointStore.CurrentUserSid())
            return $"{checkpoint.Label} was taken by another account ({checkpoint.UserSid}); its HKCU and profile files are that account's. Roll it back from that account. Nothing was changed.";
        if (checkpoint.Computer.Length > 0 && !checkpoint.Computer.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return $"{checkpoint.Label} was taken on {checkpoint.Computer}, not this PC. Nothing was changed.";
        var admin = diff.CanPutBack.Count(c => c.NeedsAdmin);
        if (admin > 0 && !IsElevated())
            return $"{admin} of these changes need administrator rights to put back. {Elevation.HowTo} Or limit it with --area. Nothing was changed.";
        return null;
    }

    /// <summary>
    /// Puts back what differs from the checkpoint (in the areas given, or all). Saves the current state first, as a
    /// before-rollback checkpoint, and records the rollback in the journal.
    /// </summary>
    public RollbackResult Rollback(CheckpointInfo checkpoint, IReadOnlyCollection<string>? areas = null)
    {
        using var lockHandle = journal.AcquireLock();
        if (journal.SafetyStop is { } stop)
            throw new EngineException($"A safety stop is active after a failed rollback ({stop}). The user checks the system, then clears it with 'jumpbag safety-stop clear'. Nothing was changed.");

        // An interrupted change blocks this as it blocks every change, with one exception: a rollback that was itself
        // interrupted can be finished by running it again, or undone by rolling back to its before-rollback checkpoint.
        var interrupted = journal.MarkInterrupted();
        var resuming = interrupted.Where(e => e.ActionId == RollbackActionId
            && (e.Parameters.GetValueOrDefault("checkpoint") == checkpoint.Id || e.Parameters.GetValueOrDefault("before") == checkpoint.Id)).ToList();
        if (interrupted.Except(resuming).ToList() is { Count: > 0 } blocking)
            throw new EngineException($"{Journal.WhyBlocked(blocking)} Nothing was changed.");

        var diff = Diff(checkpoint, areas);
        if (WhyNot(checkpoint, diff) is { } why)
            throw new EngineException(why);

        var before = Create(new CheckpointRequest(
            $"before rollback to {checkpoint.Name ?? checkpoint.Id}", CheckpointKinds.BeforeRollback, checkpoint.Areas, checkpoint.RegistryRoots, checkpoint.Files, checkpoint.Tasks, RollbackTo: checkpoint.Id));

        var now = DateTimeOffset.Now;
        var entry = new JournalEntry
        {
            Id = string.Create(CultureInfo.InvariantCulture, $"{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}"),
            Started = now,
            ActionId = RollbackActionId,
            ActionVersion = "1.0.0",
            Title = $"Roll back to checkpoint {checkpoint.Label}",
            Tier = "confirm",
            RequestedBy = "cli",
            Parameters = new Dictionary<string, string> { ["checkpoint"] = checkpoint.Id, ["before"] = before.Id, ["areas"] = areas is { Count: > 0 } ? string.Join(',', areas) : "all" },
            Reason = $"Undo it with 'jumpbag rollback {before.Id}'.",
        };
        journal.Save(entry);

        var log = new RestoreLog { Before = store.FolderOf(before.Id) };
        var folder = store.FolderOf(checkpoint.Id);
        foreach (var area in AllAreas)
        {
            var changes = diff.CanPutBack.Where(c => c.Source == area.Name).ToList();
            if (changes.Count == 0)
                continue;
            try
            {
                area.Restore(checkpoint, folder, changes, log);
            }
            catch (Exception ex) // whatever it is, the other areas are still put back
            {
                foreach (var change in changes.Where(c => log.Results.All(r => r.Change != c)))
                    log.Record(change, false, EngineException.Describe(ex));
            }
        }

        foreach (var (change, ok, detail) in log.Results)
            entry.Record("rollback", $"{change.Area}: {change.Item}", ok, detail);

        // Checked again from scratch: what still differs is what rollback didn't manage, whatever it reported.
        var after = Diff(checkpoint, areas);
        var still = after.CanPutBack;
        entry.Record("verify", "diff", still.Count == 0, still.Count == 0 ? "nothing differs from the checkpoint any more" : $"{still.Count} change(s) still differ");
        entry.Finished = DateTimeOffset.Now;

        // No safety stop on a partial rollback, unlike an action's failed rollback: the state is known (diff lists
        // what's left), the before-rollback checkpoint returns to where things were, and a stop would block exactly
        // those next steps. The entry is Failed, so the CLI and the journal say so.
        var complete = still.Count == 0 && log.Results.All(r => r.Ok);
        entry.Outcome = complete ? Outcomes.Committed : Outcomes.Failed;
        if (!complete)
            entry.Error = $"{still.Count} change(s) still differ and {log.Results.Count(r => !r.Ok)} step(s) failed. 'jumpbag diff {checkpoint.Id}' lists what's left; 'jumpbag rollback {before.Id}' returns to how things were before this rollback.";
        journal.Save(entry);

        foreach (var earlier in resuming)
        {
            earlier.UndoneBy = entry.Id;
            journal.Save(earlier);
        }

        if (still.Count == 0 && areas is not { Count: > 0 })
        {
            // JumpBag's own changes since a checkpoint are gone with it: undoing them later would write stale state.
            if (checkpoint.Kind == CheckpointKinds.Checkpoint)
            {
                foreach (var later in journal.Since(checkpoint.Created).Where(e => e.Id != entry.Id && e.UndoOf is null && e.UndoneBy is null && e.Outcome == Outcomes.Committed && Covers(checkpoint, e)))
                {
                    later.UndoneBy = entry.Id;
                    journal.Save(later);
                }
            }

            // Rolling back a rollback brings those changes back: they can be undone again, and that rollback can't.
            if (checkpoint.Kind == CheckpointKinds.BeforeRollback)
            {
                foreach (var rollback in journal.Since(checkpoint.Created.AddMinutes(-1)).Where(e => e.ActionId == RollbackActionId && e.Parameters.GetValueOrDefault("before") == checkpoint.Id && e.UndoneBy is null))
                {
                    foreach (var revived in journal.List(int.MaxValue).Where(e => e.UndoneBy == rollback.Id))
                    {
                        revived.UndoneBy = null;
                        journal.Save(revived);
                    }

                    rollback.UndoneBy = entry.Id;
                    journal.Save(rollback);
                }
            }
        }

        return new RollbackResult(checkpoint, before, entry, log.Results, still, diff.CantPutBack, [.. log.Notes, .. after.Notes]);
    }

    /// <summary>True when everything the entry saved before it ran lies inside what the checkpoint saved.</summary>
    internal static bool Covers(CheckpointInfo checkpoint, JournalEntry entry) =>
        entry.Captured.Count > 0 && entry.Captured.All(captured =>
        {
            var args = captured.Args as JsonObject;
            var key = captured.Provider switch
            {
                "registry_value" => args?["path"]?.ToString() is { } raw ? RegistryPaths.Normalize(raw) : null,
                "service_state" => args?["name"]?.ToString() is { } name ? $@"HKLM\SYSTEM\CurrentControlSet\Services\{name}" : null,
                _ => null,
            };
            return captured.Provider == "windows_feature"
                ? checkpoint.Areas.Contains("features")
                : key is not null && checkpoint.Areas.Contains("registry") && checkpoint.RegistryRoots.Any(root => RegistryPaths.Normalize(root) is { } r && RegistryArea.Under(key, r));
        });

    public const string RollbackActionId = "checkpoint.rollback";

    /// <summary>
    /// The keys to save for a registry path as a person writes it. HKCR is a merged view of two keys, and this
    /// account's own key in HKU is HKCU. Null when it isn't a registry path at all; throws for a key no checkpoint saves.
    /// </summary>
    public static IReadOnlyList<string>? RegistryKeysFor(string target) => RegistryKeysFor(target, CheckpointStore.CurrentUserSid());

    internal static IReadOnlyList<string>? RegistryKeysFor(string target, string userSid)
    {
        var text = target.Trim().Replace('/', '\\');
        if (text.StartsWith("Registry::", StringComparison.OrdinalIgnoreCase))
            text = text["Registry::".Length..];
        var parts = text.Split('\\', 2);
        var rest = parts.Length > 1 ? parts[1] : "";
        string[] paths;
        switch (parts[0].TrimEnd(':').ToUpperInvariant())
        {
            case "HKCR" or "HKEY_CLASSES_ROOT":
                paths = [$@"HKLM\SOFTWARE\Classes\{rest}", $@"HKCU\Software\Classes\{rest}"];
                break;
            case "HKU" or "HKEY_USERS" when (rest + '\\').StartsWith(userSid + '\\', StringComparison.OrdinalIgnoreCase):
                paths = [$@"HKCU\{rest[userSid.Length..]}"];
                break;
            case "HKU" or "HKEY_USERS" or "HKCC" or "HKEY_CURRENT_CONFIG":
                throw new EngineException($"A checkpoint can't save {target}. It can save keys in HKLM, HKCU and HKCR, and your own account's key in HKU. Nothing was saved.");
            default:
                paths = [text];
                break;
        }

        if (RegistryPaths.Normalize(paths[0]) is null)
            return null;
        var keys = paths.Select(p => RegistryPaths.Normalize(p)!).ToList();
        return keys.All(RegistryArea.IsLeftOut)
            ? throw new EngineException($"No checkpoint saves {target}: Windows changes it by itself, so JumpBag leaves it out. Nothing was saved.")
            : keys;
    }

    /// <summary>The path of a task or task folder as a person writes it. Throws for a task no checkpoint saves.</summary>
    public static string TaskFor(string target)
    {
        var path = TasksArea.Normalize(target);
        return TasksArea.IsNoise(path)
            ? throw new EngineException($"No checkpoint saves {path}: Windows turns it on and off by itself, so JumpBag leaves it out. Nothing was saved.")
            : path;
    }
}
