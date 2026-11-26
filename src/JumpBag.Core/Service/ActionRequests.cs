using System.Text.Json;
using System.Text.RegularExpressions;

namespace JumpBag.Core.Service;

/// <summary>A request from jumpbag.exe to the JumpBag service, sent as one JSON line over the pipe.</summary>
public sealed record ServiceRequest(
    string Verb,
    string? Target = null,
    Dictionary<string, string>? Parameters = null,
    string? Reason = null);

/// <summary>The service's answer: jumpbag.exe's exit code and what it printed.</summary>
public sealed record ServiceResponse(int Exit, string Output);

/// <summary>Who is asking, as the service sees the other end of the pipe.</summary>
public sealed record ServiceCaller(int SessionId, bool IsAdministrator);

/// <summary>How a person at the desktop answered an approval dialog.</summary>
public enum Approval
{
    Yes,
    No,
    TimedOut,
    Failed,
}

/// <summary>
/// The JumpBag service's decisions, kept apart from pipes and processes so they can be tested.
/// Every change it makes needs a Yes from a person at the caller's desktop, in a Windows dialog the
/// model's terminal can't answer; only then does it run the machine install's jumpbag.exe as SYSTEM,
/// which applies every rule a run from an elevated terminal does.
/// </summary>
public sealed class ActionDispatcher(
    Func<int, string, string, Approval> ask,
    Func<IReadOnlyList<string>, ServiceResponse> runCli,
    Func<DateTimeOffset>? clock = null)
{
    /// <summary>How long a group undo's approval lasts for the undos it lists.</summary>
    public static readonly TimeSpan BatchLifetime = TimeSpan.FromMinutes(15);

    /// <summary>Changes from this service's journal a person approved undoing as one group, for one session, for a while.</summary>
    private sealed record Batch(int Session, HashSet<string> Ids, DateTimeOffset Expires);

    private readonly List<Batch> batches = [];
    private readonly Lock gate = new();
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    public const string PipeName = "JumpBagActions";
    public const int MaxRequestBytes = 64 * 1024;
    public const int MaxDialogChars = 2500;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Regex ActionId = new("^[a-z0-9][a-z0-9.-]{0,99}$", RegexOptions.CultureInvariant);
    private static readonly Regex EntryId = new("^[A-Za-z0-9][A-Za-z0-9&_.-]{0,99}$", RegexOptions.CultureInvariant);
    private static readonly Regex ParamName = new("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

    /// <summary>One change the service may make: what to show first, then what to run once approved.</summary>
    public sealed record Change(string Title, IReadOnlyList<string> Show, IReadOnlyList<string> Apply);

    public ServiceResponse Handle(ServiceRequest request, ServiceCaller caller)
    {
        if (caller.SessionId == 0)
            return Refused("The JumpBag service only takes requests from a signed-in person's session, where it can ask them.");

        if (request.Verb == "ping")
            return new ServiceResponse(0, "ready");

        if (request.Verb is "approve" or "approve-undo")
            return Approve(request, caller);

        if (request.Verb == "approve-undo-batch")
            return ApproveUndoBatch(request, caller);

        if (request.Verb == "undo-batch-clear")
        {
            // Only ever takes away: whatever this session's group approval still allows ends now.
            lock (gate)
                batches.RemoveAll(b => b.Session == caller.SessionId);
            return new ServiceResponse(0, "cleared");
        }

        if (!caller.IsAdministrator)
            return Refused("Your account isn't an administrator on this PC, so the JumpBag service won't make changes for it.");

        Change change;
        try
        {
            change = ChangeFor(request);
        }
        catch (ArgumentException ex)
        {
            return Refused(ex.Message);
        }

        // An undo the person already approved as part of a group runs without asking again, once.
        if (request.Verb == "undo" && request.Parameters?.GetValueOrDefault("batch") == "1" && TakeFromBatch(caller.SessionId, request.Target!))
            return runCli(change.Apply);

        // What the change will do, worked out by jumpbag.exe itself; a run that can't go ahead stops here, unasked.
        var shown = runCli(change.Show);
        if (shown.Exit != 0)
            return shown;

        var answer = ask(caller.SessionId, "JumpBag: approve a change", DialogText(change.Title, shown.Output));
        if (answer != Approval.Yes)
            return Refused(answer switch
            {
                Approval.No => "Declined at the desktop. Nothing was changed.",
                Approval.TimedOut => "Nobody answered the approval dialog within 2 minutes. Nothing was changed.",
                _ => "The approval dialog couldn't be shown in your session. Nothing was changed.",
            });

        return runCli(change.Apply);
    }

    /// <summary>
    /// A Confirm-tier change jumpbag.exe runs as the signed-in user: it asks here so the approval still
    /// comes from the desktop. Any account may ask, so the dialog never shows text the caller wrote:
    /// a run's plan is worked out by the machine install's jumpbag.exe, and an undo is described from
    /// checked ids only.
    /// </summary>
    private ServiceResponse Approve(ServiceRequest request, ServiceCaller caller)
    {
        string shown;
        try
        {
            if (request.Verb == "approve-undo")
            {
                var id = Require(request.Target, EntryId, "journal entry");
                var action = Require(request.Parameters?.GetValueOrDefault("action"), ActionId, "action");
                shown = $"Undo {id}, made by {action}: put back the state saved before that change.";
            }
            else
            {
                var plan = runCli(ChangeFor(request with { Verb = "run", Reason = null }).Show);
                if (plan.Exit != 0)
                    return plan;
                shown = plan.Output;
            }
        }
        catch (ArgumentException ex)
        {
            return Refused(ex.Message);
        }

        var text = "jumpbag.exe, running as you, asks to make this Confirm-tier change:\n\n" + Clip(shown) +
            "\n\nThe assistant chose these values. Choose Yes only if you asked for this change. No, or no answer within 2 minutes, cancels it.";
        return ask(caller.SessionId, "JumpBag: approve a change", text) == Approval.Yes
            ? new ServiceResponse(0, "approved")
            : Refused("Not approved at the desktop. Nothing was changed.");
    }

    /// <summary>
    /// jumpbag undo --since: one approval for undoing a group of changes. The dialog lists this service's own
    /// changes as its jumpbag.exe reads them from its journal; the caller's own changes appear only as checked ids
    /// and action ids, never as text the caller wrote. On Yes, this service's changes in that list may be undone,
    /// each once, by this session, for 15 minutes.
    /// </summary>
    private ServiceResponse ApproveUndoBatch(ServiceRequest request, ServiceCaller caller)
    {
        string since;
        var mine = new List<string>();
        string[] only = [];
        try
        {
            since = request.Target is { } t && DateTimeOffset.TryParseExact(t, "o", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out _)
                ? t
                : Require(request.Target, EntryId, "journal entry");
            foreach (var (key, value) in (request.Parameters ?? []).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (key == "only")
                {
                    // Exactly these changes (a fixer putting back its own run), each a checked id.
                    only = [.. value.Split(',').Take(101).Select(id => Require(id, EntryId, "journal entry"))];
                    if (only.Length > 100)
                        throw new ArgumentException("Too many changes in one group.");
                    continue;
                }

                if (!Regex.IsMatch(key, "^u[0-9]{1,3}$") || mine.Count >= 100)
                    throw new ArgumentException($"'{key}' isn't expected here.");
                var parts = value.Split(' ', 2);
                mine.Add($"{Require(parts[0], EntryId, "journal entry")}  {Require(parts.ElementAtOrDefault(1), ActionId, "action")}");
            }
        }
        catch (ArgumentException ex)
        {
            return Refused(ex.Message);
        }

        string[] filter = only.Length > 0 ? ["--only", string.Join(',', only)] : [];
        var shown = runCli(["undo", "--since", since, "--list", .. filter]);
        var ids = runCli(["undo", "--since", since, "--list", "--ids", .. filter]);
        if (shown.Exit != 0 || ids.Exit != 0)
            return shown.Exit != 0 ? shown : ids;
        var machineIds = ids.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => EntryId.IsMatch(line)).ToHashSet(StringComparer.Ordinal);
        if (machineIds.Count == 0 && mine.Count == 0)
            return Refused("Nothing to undo in that range. Nothing was changed.");
        if (machineIds.Count > 0 && !caller.IsAdministrator)
            return Refused("Some of these were made with administrator rights, and your account isn't an administrator, so the JumpBag service won't undo them. Nothing was changed.");

        var text = "The assistant asks to undo these changes, newest first, putting back the state saved before each:\n\n" +
            (machineIds.Count > 0 ? $"Made with administrator rights (from the JumpBag service's journal):\n{Clip(shown.Output)}\n\n" : "") +
            (mine.Count > 0 ? $"Made by your account:\n{string.Join("\n", mine.Select(m => "  " + m))}\n\n" : "") +
            "Changes that can't be undone stay as they are. Choose Yes only if you asked to undo these. No, or no answer within 2 minutes, cancels all of them.";
        if (ask(caller.SessionId, "JumpBag: approve undoing changes", text) != Approval.Yes)
            return Refused("Not approved at the desktop. Nothing was changed.");

        lock (gate)
        {
            batches.RemoveAll(b => b.Expires <= now() || b.Session == caller.SessionId);
            if (machineIds.Count > 0)
                batches.Add(new Batch(caller.SessionId, machineIds, now() + BatchLifetime));
        }

        return new ServiceResponse(0, "approved");
    }

    /// <summary>True, once, when this session's approved group lists this change and hasn't expired.</summary>
    private bool TakeFromBatch(int session, string id)
    {
        lock (gate)
        {
            batches.RemoveAll(b => b.Expires <= now());
            return batches.FirstOrDefault(b => b.Session == session) is { } batch && batch.Ids.Remove(id);
        }
    }

    /// <summary>Maps a request to jumpbag.exe arguments. Every value is checked, so none can become an option.</summary>
    public static Change ChangeFor(ServiceRequest request)
    {
        switch (request.Verb)
        {
            case "run":
            {
                var id = Require(request.Target, ActionId, "action");
                var parameters = new List<string>();
                foreach (var (name, value) in request.Parameters ?? [])
                {
                    if (!ParamName.IsMatch(name))
                        throw new ArgumentException($"'{name}' isn't a parameter name.");
                    if (value.Contains('\0', StringComparison.Ordinal) || value.Length > 4096)
                        throw new ArgumentException($"The value of {name} isn't usable.");
                    parameters.Add($"{name}={value}");
                }

                var reason = request.Reason is { Length: > 0 } r ? new[] { "--reason", Clean(r) } : [];
                return new Change(
                    $"Run {id}",
                    ["plan", id, .. parameters],
                    ["run", id, .. parameters, "--yes", .. reason]);
            }

            case "undo":
            {
                var id = Require(request.Target, EntryId, "journal entry");
                return new Change($"Undo {id}", ["journal", id], ["undo", id, "--yes"]);
            }

            case "resolve":
            {
                var id = Require(request.Target, EntryId, "journal entry");
                return new Change($"Keep the state interrupted change {id} left", ["journal", id], ["journal", "resolve", id]);
            }

            case "safety-stop-clear":
                return new Change("Clear the safety stop", ["safety-stop"], ["safety-stop", "clear"]);

            default:
                throw new ArgumentException($"Unknown request '{request.Verb}'.");
        }
    }

    public static string DialogText(string title, string shown) =>
        $"The assistant asks to make this change with administrator rights.\n\n{title}\n{Clip(shown)}\n\n" +
        "The assistant chose these values. Choose Yes only if you asked for this change. No, or no answer within 2 minutes, cancels it.";

    private static string Require(string? value, Regex pattern, string what) =>
        value is not null && pattern.IsMatch(value) ? value : throw new ArgumentException($"'{value}' isn't a valid {what}.");

    private static string Clean(string text)
    {
        text = text.Replace('\0', ' ').Trim();
        return text.Length > 500 ? text[..500] : text;
    }

    private static string Clip(string text)
    {
        text = text.Replace('\0', ' ').Trim();
        return text.Length <= MaxDialogChars ? text : text[..MaxDialogChars] + "\n(more not shown)";
    }

    private static ServiceResponse Refused(string message) => new(1, message);
}
