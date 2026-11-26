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
    Func<IReadOnlyList<string>, ServiceResponse> runCli)
{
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

        // What the change will do, worked out by jumpbag.exe itself; a run that can't go ahead stops here, unasked.
        var shown = runCli(change.Show);
        if (shown.Exit != 0)
            return shown;

        var answer = ask(caller.SessionId, "Windows agent: approve a change", DialogText(change.Title, shown.Output));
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
        return ask(caller.SessionId, "Windows agent: approve a change", text) == Approval.Yes
            ? new ServiceResponse(0, "approved")
            : Refused("Not approved at the desktop. Nothing was changed.");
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
