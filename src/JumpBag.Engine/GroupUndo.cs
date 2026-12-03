namespace JumpBag.Engine;

/// <summary>Which journal an entry is in: this account's, or the JumpBag service's (changes made with administrator rights).</summary>
public enum JournalSide
{
    User,
    Machine,
}

public sealed record GroupUndoItem(JournalEntry Entry, JournalSide Side);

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
/// Undoes a change and every later one, across this account's journal and the service's, newest first, so each
/// undo puts back the state the change after it found. Stops at the first failure: a failed rollback has already
/// set the safety stop, and undoing older changes on top of an unknown state would make it worse.
/// </summary>
public static class GroupUndo
{
    /// <summary>
    /// The entry named and every later change that is committed, not an undo itself and not undone yet. The entry
    /// is looked up in both journals; its start time decides the range. Irreversible ones are listed, not undone.
    /// </summary>
    public static GroupUndoPlan Plan(string since, IEnumerable<JournalEntry> user, IEnumerable<JournalEntry>? machine)
    {
        var all = user.Select(e => new GroupUndoItem(e, JournalSide.User))
            .Concat((machine ?? []).Select(e => new GroupUndoItem(e, JournalSide.Machine)))
            .ToList();

        DateTimeOffset from;
        string? fromId = null;
        if (DateTimeOffset.TryParse(since, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var time) && since.Contains('T', StringComparison.Ordinal))
        {
            from = time; // the service lists its side of a range that starts with one of the user's changes
        }
        else if (all.FirstOrDefault(i => i.Entry.Id.Equals(since, StringComparison.Ordinal)) is { } start)
        {
            if (start.Entry.UndoOf is not null)
                return GroupUndoPlan.Failed($"{since} is itself an undo; name the change it undid, or a later one.");
            from = start.Entry.Started;
            fromId = start.Entry.Id;
        }
        else
        {
            return GroupUndoPlan.Failed($"No change {since} in the journal. 'jumpbag journal' lists them.");
        }

        var inRange = all
            .Where(i => i.Entry.UndoOf is null && i.Entry.UndoneBy is null && i.Entry.Outcome == Outcomes.Committed)
            .Where(i => i.Entry.Started > from || (i.Entry.Started == from && (fromId is null || string.CompareOrdinal(i.Entry.Id, fromId) >= 0)))
            .OrderByDescending(i => i.Entry.Started)
            .ThenByDescending(i => i.Entry.Id, StringComparer.Ordinal)
            .ToList();

        // A rollback to a checkpoint is undone with another rollback (to its before-rollback checkpoint), not by undo.
        var irreversible = inRange.Where(i => i.Entry.Irreversible || i.Entry.ActionId == Checkpoints.TimeMachine.RollbackActionId).ToList();
        var toUndo = inRange.Except(irreversible).ToList();
        return toUndo.Count == 0 && irreversible.Count == 0
            ? GroupUndoPlan.Failed($"Nothing to undo: no committed change from {since} on that hasn't been undone already.")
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

    /// <summary>One line per change, as the plan and the summary show them.</summary>
    public static string Line(GroupUndoItem item)
    {
        // An exec's argv only repeats its command, split for recipes.
        var shown = item.Entry.Parameters.Where(p => !(item.Entry.ActionId == Session.ExecRunner.ActionId && p.Key == "argv")).ToList();
        return $"{item.Entry.Id}  {item.Entry.ActionId}{(shown.Count > 0 ? " " + string.Join(" ", shown.Select(p => $"{p.Key}={p.Value}")) : "")}{(item.Side == JournalSide.Machine ? "  (administrator rights)" : "")}";
    }
}
