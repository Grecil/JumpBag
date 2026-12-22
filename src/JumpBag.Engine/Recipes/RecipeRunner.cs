using System.Globalization;
using JumpBag.Core;
using JumpBag.Core.Insight;
using JumpBag.Core.Safety;
using JumpBag.Engine.Session;

namespace JumpBag.Engine.Recipes;

/// <summary>Whether a step is in place on this PC.</summary>
public enum StepState
{
    /// <summary>Already done: apply skips it.</summary>
    InPlace,

    /// <summary>Not as the recipe says: apply runs it.</summary>
    Drifted,

    /// <summary>Can't be checked (a command without a check, a one-off action): apply runs it every time.</summary>
    Unknown,

    /// <summary>The recipe can't run this step here (an action this JumpBag doesn't have, bad parameters).</summary>
    Error,
}

public sealed record StepStatus(int Number, RecipeStep Step, StepState State, string Detail);

public sealed record StepOutcome(int Number, RecipeStep Step, string Result, string Detail, string? Entry = null);

public static class StepResults
{
    public const string Applied = "applied";
    public const string InPlace = "in place";
    public const string Skipped = "skipped";   // its check before the change said it doesn't apply here
    public const string Failed = "failed";
    public const string NotRun = "not run";    // after a failure, without --keep-going
}

/// <summary>
/// Checks and applies a recipe's steps. An action is in place when its state checks (or verify checks) pass, read
/// without changing anything. A command or script is in place when its check succeeds; without a check it can't be
/// told, so apply runs it every time. Apply runs each step that isn't in place: actions as transactions (journaled,
/// undoable), commands and scripts as exec does (journaled; a checkpoint puts back what they changed).
/// </summary>
public sealed class RecipeRunner(ActionCatalog catalog, Journal journal, TransactionEngine engine, string folder)
{
    /// <summary>Checks run as the caller; their time limit.</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(2);

    public Func<bool> IsElevated { get; init; } = Elevation.IsElevated;

    public List<StepStatus> Drift(Recipe recipe) =>
        recipe.Steps.Select((step, i) => Status(i + 1, step)).ToList();

    /// <summary>
    /// Whether <paramref name="step"/> is in place. A recipe's own check is its code: one with a hazard (it would change
    /// something a check has no business changing) runs only once the person agreed to apply (<paramref name="agreed"/>).
    /// </summary>
    public StepStatus Status(int number, RecipeStep step, bool agreed = false)
    {
        if (step.Action is { } id)
        {
            if (catalog.Find(id) is not { } action)
                return new(number, step, StepState.Error, $"This JumpBag has no action '{id}': update JumpBag, or add the pack that has it.");
            if (action.Manifest.RecipeKind != "setting")
                return new(number, step, StepState.Unknown, $"a {action.Manifest.RecipeKind} action: there's no setting to check, so it runs every time");

            try
            {
                if (engine.NotInPlace(id, step.Params) is not { } differs)
                    return new(number, step, StepState.InPlace, "in place");
                if (action.Manifest.Elevation == "required" && !IsElevated())
                    return new(number, step, StepState.Unknown, $"couldn't confirm without administrator rights ({differs})");
                return new(number, step, StepState.Drifted, differs);
            }
            catch (EngineException ex)
            {
                return new(number, step, StepState.Error, ex.Message);
            }
        }

        if (step.Check is null && step.CheckPs is null)
            return new(number, step, StepState.Unknown, "no check, so it runs every time");
        if (!agreed && CheckHazards(step) is [var hazard, ..])
            return new(number, step, StepState.Unknown, $"its check wasn't run: it would change something ({hazard.Kind}: {hazard.What}), and a check should only look. apply --yes runs it");

        var (ok, detail) = RunCheck(step);
        return new(number, step, ok ? StepState.InPlace : StepState.Drifted, detail);
    }

    /// <summary>
    /// Runs every step that isn't in place, in order. Stops at the first failure unless <paramref name="keepGoing"/>.
    /// Each line of progress (and of a command's output) goes to <paramref name="progress"/>.
    /// </summary>
    public List<StepOutcome> Apply(Recipe recipe, string reason, bool keepGoing, Action<string> progress)
    {
        var outcomes = new List<StepOutcome>();
        var stopped = false;
        for (var i = 0; i < recipe.Steps.Count; i++)
        {
            var step = recipe.Steps[i];
            var number = i + 1;
            if (stopped)
            {
                outcomes.Add(new(number, step, StepResults.NotRun, "an earlier step failed"));
                continue;
            }

            var status = Status(number, step, agreed: true);
            StepOutcome outcome;
            if (status.State == StepState.InPlace)
                outcome = new(number, step, StepResults.InPlace, status.Detail);
            else if (status.State == StepState.Error)
                outcome = new(number, step, StepResults.Failed, status.Detail);
            else
            {
                progress(string.Create(CultureInfo.InvariantCulture, $"{number}. {step.Describe()}"));
                outcome = step.Action is not null ? RunAction(number, step, reason) : RunCommand(number, step, progress);
            }

            progress(string.Create(CultureInfo.InvariantCulture, $"{number}. {outcome.Result,-9} {step.Describe()}{(outcome.Result == StepResults.InPlace ? "" : $"  ({outcome.Detail})")}"));
            outcomes.Add(outcome);
            stopped = outcome.Result == StepResults.Failed && !keepGoing;
        }

        return outcomes;
    }

    private StepOutcome RunAction(int number, RecipeStep step, string reason)
    {
        var entry = engine.Run(step.Action!, step.Params, new RunRequest(Approved: true, RequestedBy: "recipe", Reason: reason));
        return entry.Outcome switch
        {
            Outcomes.Committed => new(number, step, StepResults.Applied, $"journal {entry.Id}", entry.Id),
            // Its own checks before the change said no: a device this PC doesn't have, a setting already as asked.
            Outcomes.PreconditionFailed => new(number, step, StepResults.Skipped, entry.Error ?? "a check before the change said no", entry.Id),
            _ => new(number, step, StepResults.Failed, $"{entry.Outcome}: {entry.Error}", entry.Id),
        };
    }

    private StepOutcome RunCommand(int number, RecipeStep step, Action<string> progress)
    {
        var (program, arguments) = Command(step);
        var request = new SessionRequest
        {
            Op = "exec",
            Program = program,
            Arguments = arguments,
            Directory = folder,
            Approved = true, // apply --yes: the person read the recipe (show) and agreed
            RequestedBy = "recipe",
            TimeoutSeconds = ExecRunner.MaxTimeoutSeconds,
        };
        var reply = new ExecRunner(journal).Run(request, line => progress("     " + line.Text));
        if (reply.Type == "refused")
            return new(number, step, StepResults.Failed, reply.Text ?? "refused");
        if (reply.Code != 0)
            return new(number, step, StepResults.Failed, string.Create(CultureInfo.InvariantCulture, $"exit code {reply.Code}, journal {reply.Entry}"), reply.Entry);

        if (step.Check is not null || step.CheckPs is not null)
        {
            var (ok, detail) = RunCheck(step);
            if (!ok)
                return new(number, step, StepResults.Failed, $"it ran, but its check still fails ({detail}); journal {reply.Entry}", reply.Entry);
        }

        return new(number, step, StepResults.Applied, $"journal {reply.Entry}", reply.Entry);
    }

    /// <summary>The program and arguments a command or script step runs, with {recipe} as this recipe's folder.</summary>
    public (string Program, List<string> Arguments) Command(RecipeStep step)
    {
        if (step.Exec is { } exec)
        {
            var argv = exec.Select(Expand).ToList();
            return (argv[0], argv.Skip(1).ToList());
        }

        return ("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", RecipeVariable() + step.Ps]);
    }

    /// <summary>An exec or check argument with {recipe} as this recipe's folder.</summary>
    public string Expand(string argument) => argument.Replace("{recipe}", folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>Scripts see the recipe's folder as $Recipe.</summary>
    private string RecipeVariable() => RecipeVariable(folder);

    /// <summary>The line put before a script so it sees <paramref name="recipeFolder"/> as $Recipe.</summary>
    internal static string RecipeVariable(string recipeFolder) => $"$Recipe = '{recipeFolder.Replace("'", "''", StringComparison.Ordinal)}'\n";

    /// <summary>
    /// A check: a command that exits 0, or a script whose last output is true, when the step is already done. Checks
    /// run without a journal entry (they're meant to read, not change), in the recipe's folder as its commands do.
    /// </summary>
    private (bool Ok, string Detail) RunCheck(RecipeStep step)
    {
        var (program, arguments) = CheckCommand(step);
        var notes = new List<string>();
        var result = ProcessRunner.Run(program, arguments, CheckTimeout, notes, workingDirectory: folder);
        if (result is null)
            return (false, $"the check couldn't run: {string.Join(" ", notes)}");
        if (result.TimedOut)
            return (false, "the check didn't finish within 2 minutes");
        if (result.ExitCode == 0)
            return (true, "its check succeeds");

        var said = (result.Error.Trim().Length > 0 ? result.Error : result.Output).Trim();
        if (said.Length > 200)
            said = said[..197] + "...";
        return (false, said.Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"not done: its check exits {result.ExitCode}: {said}")
            : string.Create(CultureInfo.InvariantCulture, $"not done: its check exits {result.ExitCode}"));
    }

    /// <summary>The program and arguments a step's check runs (it has one).</summary>
    private (string Program, List<string> Arguments) CheckCommand(RecipeStep step)
    {
        if (step.Check is { } check)
        {
            var argv = check.Select(Expand).ToList();
            return (argv[0], argv.Skip(1).ToList());
        }

        // The last thing the script outputs decides, as a verify script's does; an error means not in place.
        var script = $"$ErrorActionPreference = 'Stop'\n{RecipeVariable()}$result = & {{\n{step.CheckPs}\n}}\nif ($result -is [array]) {{ $result = $result[-1] }}\nif ($result) {{ exit 0 }} else {{ exit 1 }}";
        return ("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script]);
    }

    /// <summary>The hazards in a step's check, found as exec finds them: a check meant to look that would change something.</summary>
    public List<Hazard> CheckHazards(RecipeStep step)
    {
        if (step.Check is null && step.CheckPs is null)
            return [];
        var (program, arguments) = CheckCommand(step);
        return ExecRunner.FindHazards(program, arguments, folder);
    }

    /// <summary>The hazards a step would cause: an action's, from its plan; a command's or script's, as exec finds them.</summary>
    public List<Hazard> Hazards(RecipeStep step)
    {
        if (step.Action is { } id)
            return catalog.Find(id) is null ? [] : engine.Plan(id, step.Params).Hazards.ToList();
        var (program, arguments) = Command(step);
        return ExecRunner.FindHazards(program, arguments, folder);
    }
}
