namespace JumpBag.Engine;

public sealed record GroupUndoItem(JournalEntry Entry);

/// <summary>What jumpbag undo --since will undo (newest first) and what in the range it can't.</summary>
public sealed record GroupUndoPlan(IReadOnlyList<GroupUndoItem> ToUndo, IReadOnlyList<GroupUndoItem> Irreversible, string? Error)
{
    public static GroupUndoPlan Failed(string error) => new([], [], error);
}

/// <summary>How a group undo ended: what was undone, where it stopped and why, and what's left.</summary>
public sealed record GroupUndoResult(IReadOnlyList<GroupUndoItem> Undone, GroupUndoItem? FailedAt, string? Failure, IReadOnlyList<GroupUndoItem> Left)
{
    public bool Complete => FailedAt is null;
}

/// <summary>
/// Undoes a change and every later one in the journal, newest first, so each
/// undo puts back the state the change after it found. Stops at the first failure: a failed rollback has already
/// set the safety stop, and undoing older changes on top of an unknown state would make it worse.
/// </summary>
public static class GroupUndo
{
    /// <summary>
    /// The entry named and every later change that undo takes, not an undo itself and not undone yet. The entry's
    /// start time decides the range. Irreversible ones are listed, not undone.
    /// </summary>
    public static GroupUndoPlan Plan(string since, IEnumerable<JournalEntry> entries)
    {
        var all = entries.Select(e => new GroupUndoItem(e)).ToList();

        if (all.FirstOrDefault(i => i.Entry.Id.Equals(since, StringComparison.Ordinal)) is not { } start)
            return GroupUndoPlan.Failed($"No change {since} in the journal. 'jumpbag journal' lists them.");
        if (start.Entry.UndoOf is not null)
            return GroupUndoPlan.Failed($"{since} is itself an undo; name the change it undid, or a later one.");
        var from = start.Entry.Started;
        var fromId = start.Entry.Id;

        var inRange = all
            .Where(i => i.Entry.UndoOf is null && i.Entry.UndoneBy is null && Outcomes.CanUndo(i.Entry.Outcome))
            .Where(i => i.Entry.Started > from || (i.Entry.Started == from && string.CompareOrdinal(i.Entry.Id, fromId) >= 0))
            .OrderByDescending(i => i.Entry.Started)
            .ThenByDescending(i => i.Entry.Id, StringComparer.Ordinal)
            .ToList();

        // A rollback to a checkpoint is undone with another rollback (to its before-rollback checkpoint), not by undo.
        var irreversible = inRange.Where(i => i.Entry.Irreversible || i.Entry.ActionId == Checkpoints.TimeMachine.RollbackActionId).ToList();
        var toUndo = inRange.Except(irreversible).ToList();
        return toUndo.Count == 0 && irreversible.Count == 0
            ? GroupUndoPlan.Failed($"Nothing to undo: no change from {since} on is left to undo.")
            : new GroupUndoPlan(toUndo, irreversible, null);
    }

    /// <summary>
    /// The plan narrowed to exactly these entries, still newest first: a fixer puts back only the changes its own
    /// run made, not others made in the meantime. An entry not in the range is simply not there.
    /// </summary>
    public static GroupUndoPlan Only(GroupUndoPlan plan, IReadOnlySet<string> ids)
    {
        if (plan.Error is not null)
            return plan;
        var toUndo = plan.ToUndo.Where(i => ids.Contains(i.Entry.Id)).ToList();
        var irreversible = plan.Irreversible.Where(i => ids.Contains(i.Entry.Id)).ToList();
        return new GroupUndoPlan(toUndo, irreversible, null);
    }

    /// <summary>Undoes each in order; stops at the first that fails and reports what's left.</summary>
    public static GroupUndoResult Run(GroupUndoPlan plan, Func<GroupUndoItem, (bool Ok, string Detail)> undo)
    {
        var undone = new List<GroupUndoItem>();
        for (var i = 0; i < plan.ToUndo.Count; i++)
        {
            var item = plan.ToUndo[i];
            var (ok, detail) = undo(item);
            if (!ok)
                return new GroupUndoResult(undone, item, detail, [.. plan.ToUndo.Skip(i + 1)]);
            undone.Add(item);
        }

        return new GroupUndoResult(undone, null, null, []);
    }

    /// <summary>What else changed what a change touched, as undo --since and the fixers show it.</summary>
    public static string DifferenceLine(JournalEntry entry, string details) =>
        $"Something else changed what {entry.Id} ({entry.ActionId}) touched after it ran: {details}.";

    /// <summary>One line per change, as the plan and the summary show them.</summary>
    public static string Line(GroupUndoItem item)
    {
        // An exec's argv only repeats its command, split for recipes.
        var shown = item.Entry.Parameters.Where(p => !(item.Entry.ActionId == Session.ExecRunner.ActionId && p.Key == "argv")).ToList();
        return $"{item.Entry.Id}  {item.Entry.ActionId}{(shown.Count > 0 ? " " + string.Join(" ", shown.Select(p => $"{p.Key}={p.Value}")) : "")}";
    }
}
