using System.Globalization;
using System.Management;
using System.Text.Json.Nodes;
using JumpBag.Core.Insight;
using JumpBag.Core.Packs;
using JumpBag.Core.Safety;

namespace JumpBag.Engine;

public sealed record RunRequest(bool Approved = false, string RequestedBy = "cli", string? Reason = null);

public sealed record EngineOptions
{
    /// <summary>Tests shorten the dead-man window; real runs use the manifest's window_s.</summary>
    public TimeSpan? DeadmanWindowOverride { get; init; }
    public TimeSpan DeadmanRetryDelay { get; init; } = TimeSpan.FromSeconds(2);
    public int DeadmanAttempts { get; init; } = 3;

    /// <summary>Tests simulate a lost network here; real runs use the manifest's built-in check.</summary>
    public Func<string, CheckResult>? DeadmanCheck { get; init; }
    public Func<bool> IsElevated { get; init; } = Elevation.IsElevated;

    /// <summary>Makes a restore point before Confirm-tier changes and hazards. Tests replace it so they never create real ones.</summary>
    public Func<string, CheckResult> CreateRestorePoint { get; init; } = RestorePoints.TryCreate;

    /// <summary>
    /// Arms a backstop that finishes an automatic dead-man check if this process dies during the window
    /// (the CLI schedules a SYSTEM task running 'jumpbag journal settle'); disposed once the check is decided.
    /// Null: no backstop (tests, and runs without administrator rights, which can't register the task).
    /// </summary>
    public Func<JournalEntry, TimeSpan, IDisposable?>? DeadmanBackstop { get; init; }
}

public sealed record ActionPlan(
    CatalogAction Action,
    IReadOnlyDictionary<string, object> Parameters,
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Problems)
{
    public bool CanRun => Problems.Count == 0;

    /// <summary>Warnings that apply on this PC: shown with the plan, never blocking.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>What can go badly wrong, and the way back. Never blocking, but the change needs approval (--yes).</summary>
    public IReadOnlyList<Hazard> Hazards { get; init; } = [];

    /// <summary>True when running it needs the person's yes: a Confirm-tier action, or one with hazards.</summary>
    public bool NeedsApproval => Action.Manifest.Tier == "confirm" || Hazards.Count > 0;
}

/// <summary>
/// Runs actions as transactions: preconditions, capture, apply, verify, dead-man's switch, then commit;
/// any failure after apply rolls back from the captured state, and the rollback itself is verified.
/// </summary>
public sealed class TransactionEngine(ActionCatalog catalog, Journal journal, EngineOptions? options = null)
{
    private readonly EngineOptions options = options ?? new EngineOptions();

    public ActionPlan Plan(string actionId, IReadOnlyDictionary<string, string> rawParameters)
    {
        var action = catalog.Find(actionId) ?? throw new EngineException($"No action named '{actionId}'. Run 'jumpbag actions' to list them.");
        var manifest = action.Manifest;
        var problems = new List<string>();

        IReadOnlyDictionary<string, object>? bound = null;
        try
        {
            bound = Parameters.Bind(manifest.Params, rawParameters);
        }
        catch (EngineException ex)
        {
            problems.Add(ex.Message);
        }

        var parameters = bound ?? new Dictionary<string, object>();
        problems.AddRange(StaticProblems(action));

        if (manifest.Elevation == "required" && !options.IsElevated())
            problems.Add($"This action needs administrator rights. {Elevation.HowTo}");

        var steps = new List<string>();
        var hazards = new List<Hazard>();
        try
        {
            steps = Describe(manifest, parameters);
            hazards = FindHazards(action, parameters);
            if (manifest.SetWslConfig is { } wslConfig)
            {
                // A value WSL would ignore is refused before anything changes.
                var (key, value) = WslConfigTarget(wslConfig, parameters);
                var setting = JumpBag.Core.Virtualization.WslConfigWriter.Writable(key);
                if (value is not null && JumpBag.Core.Virtualization.WslConfigFile.Problem(setting, value) is { } bad)
                    problems.Add(bad);
            }
        }
        catch (Exception ex)
        {
            if (bound is not null) // without its parameters a step can't be described, and the reason is already there
                problems.Add(EngineException.Describe(ex));
        }

        return new ActionPlan(action, parameters, steps, problems.Distinct().ToList()) { Warnings = ApplicableWarnings(manifest), Hazards = hazards };
    }

    /// <summary>
    /// The hazards this change would cause with these parameters: its declarative registry writes, the registry
    /// paths, services and files its registry_write_allowed, service_change_allowed, path_change_allowed and delete_allowed preconditions name, and the
    /// hazardous operations and literal registry paths in its apply script.
    /// </summary>
    private static List<Hazard> FindHazards(CatalogAction action, IReadOnlyDictionary<string, object> parameters)
    {
        var manifest = action.Manifest;
        var found = new List<Hazard>();
        foreach (var write in RegistryWrites(manifest, parameters))
        {
            if (Hazards.Registry(write.Path, write.Name, write.Value) is { } hazard)
                found.Add(hazard);
        }

        foreach (var (name, args) in Steps(manifest.Preconditions, parameters))
        {
            if (name == "registry_write_allowed" && args?["path"]?.ToString() is { } path && Hazards.Registry(path, args["name"]?.ToString(), args["value"]?.ToString()) is { } registry)
                found.Add(registry);
            else if (name == "service_change_allowed" && args?["name"]?.ToString() is { } service
                && Hazards.Service(service, args["start_type"]?.ToString(), StepRunner.CurrentStartType(service)) is { } core)
                found.Add(core);
            else if (name == "path_change_allowed" && args?["path"]?.ToString() is { } target && Hazards.Path(target) is { } location)
                found.Add(location);
            else if (name == "delete_allowed" && args?["path"]?.ToString() is { } doomed && Hazards.Delete(doomed) is { } deletion)
                found.Add(deletion);
        }

        if (manifest.Apply is { } apply)
        {
            var (file, function) = StepRunner.SplitReference(apply);
            var script = Path.Combine(action.ActionsDirectory, file);
            if (File.Exists(script))
                found.AddRange(ScriptHost.Hazards(script, function));
        }

        return found.DistinctBy(h => h.What).ToList();
    }

    /// <summary>
    /// Pack authoring checks that only `jumpbag pack validate` runs, never a plan: a script that writes the registry
    /// at a path computed at run time needs a registry_write_allowed precondition, or the plan can't name a hazard
    /// there. A pack of your own that skips it still runs; its hazards just go unnamed.
    /// </summary>
    public static List<string> AuthoringProblems(CatalogAction action)
    {
        var manifest = action.Manifest;
        if (manifest.Preconditions.Any(step => step.ContainsKey("registry_write_allowed")))
            return [];

        var problems = new List<string>();
        foreach (var (file, function) in ScriptReferences(manifest).Select(StepRunner.SplitReference).Distinct())
        {
            var script = Path.Combine(action.ActionsDirectory, file);
            if (File.Exists(script) && ScriptHost.WritesComputedRegistryPaths(script, function))
                problems.Add($"{file}#{function} writes registry values at a path computed at run time. Add a registry_write_allowed precondition for that path, so the plan can name a hazard there.");
        }

        return problems;
    }

    /// <summary>
    /// Problems that don't depend on parameters or the machine: unimplemented step names, and scripts that can't
    /// run (syntax errors, a missing function). `jumpbag pack validate` runs these too.
    /// </summary>
    public static List<string> StaticProblems(CatalogAction action)
    {
        var manifest = action.Manifest;
        var problems = new List<string>();

        RequireImplemented(manifest.Preconditions, StepRunner.Preconditions, "Precondition", problems);
        RequireImplemented(manifest.Warnings, PlanWarnings.Implemented, "Warning", problems);
        RequireImplemented(manifest.Capture, StepRunner.Captures, "Capture provider", problems);
        RequireImplemented(manifest.Verify, StepRunner.Checks, "Check", problems);
        RequireImplemented(manifest.State, StepRunner.Checks, "Check", problems);
        if (manifest.Deadman is { } dead && !StepRunner.Checks.Contains(dead.Check))
            problems.Add($"Check '{dead.Check}' is not implemented yet.");

        foreach (var (file, function) in ScriptReferences(manifest).Select(StepRunner.SplitReference).Distinct())
        {
            var script = Path.Combine(action.ActionsDirectory, file);
            if (!File.Exists(script))
                continue; // the validator already reports missing scripts

            problems.AddRange(ScriptHost.Inspect(script, function));
        }

        return problems.Distinct().ToList();
    }

    /// <summary>
    /// Whether what this action sets, with these parameters, is in place now: its state checks (or, without any, its
    /// verify checks), run read-only. Nothing is changed and nothing is journaled; recipes use it for drift and to
    /// skip a step already done. Null when every check passes, otherwise what differs.
    /// </summary>
    public string? NotInPlace(string actionId, IReadOnlyDictionary<string, string> rawParameters)
    {
        var action = catalog.Find(actionId) ?? throw new EngineException($"No action named '{actionId}'. Run 'jumpbag actions' to list them.");
        var parameters = Parameters.Bind(action.Manifest.Params, rawParameters);
        var checks = action.Manifest.State.Count > 0 ? Steps(action.Manifest.State, parameters).ToList() : VerifySteps(action.Manifest, parameters).ToList();
        if (checks.Count == 0)
            throw new EngineException($"{actionId} has no check that says whether it's in place.");

        using var runner = new StepRunner(action, parameters);
        foreach (var (name, args) in checks)
        {
            CheckResult result;
            try
            {
                result = runner.Check(name, args);
            }
            catch (Exception ex)
            {
                result = new CheckResult(false, EngineException.Describe(ex));
            }

            if (!result.Ok)
                return $"{name}: {result.Detail}";
        }

        return null;
    }

    /// <summary>Marks changes a crashed process left unfinished, and returns those still unresolved.</summary>
    public List<JournalEntry> CheckInterrupted()
    {
        using var lockHandle = journal.AcquireLock();
        return journal.MarkInterrupted();
    }

    /// <summary>A person reviewed an interrupted change and keeps whatever state it left.</summary>
    public JournalEntry ResolveInterrupted(string entryId)
    {
        using var lockHandle = journal.AcquireLock();
        journal.MarkInterrupted();
        if (journal.SetAsideIfDamaged(entryId) is { } damaged)
            return damaged;
        var entry = journal.Load(entryId) ?? throw new EngineException($"No journal entry '{entryId}'.");
        if (entry.Outcome != Outcomes.Interrupted)
            throw new EngineException($"{entryId} is '{entry.Outcome}', not an interrupted change.");

        entry.Outcome = Outcomes.InterruptedResolved;
        entry.Record("resolve", "manual", true, "reviewed by a person; the state it left was kept");
        journal.Save(entry);
        return entry;
    }

    public JournalEntry Run(string actionId, IReadOnlyDictionary<string, string> rawParameters, RunRequest request)
    {
        using var lockHandle = journal.AcquireLock(journal.ChangeWait);
        var interrupted = journal.MarkInterrupted();

        var plan = Plan(actionId, rawParameters);
        var action = plan.Action;
        var manifest = action.Manifest;
        var entry = journal.Create(action);
        entry.Parameters = rawParameters.ToDictionary(StringComparer.Ordinal);
        entry.RequestedBy = request.RequestedBy;
        entry.Reason = request.Reason;

        if (!plan.CanRun)
            return Finish(entry, Outcomes.Refused, string.Join(" ", plan.Problems));
        if (manifest.Tier == "confirm" && !request.Approved)
            return Finish(entry, Outcomes.Refused, "This is a Confirm-tier action. Review the plan, then approve it.");
        if (plan.Hazards.Count > 0 && !request.Approved)
        {
            return Finish(entry, Outcomes.Refused,
                $"This change is a hazard: {string.Join(" ", plan.Hazards.Select(h => h.What.TrimEnd('.') + "."))} Review the plan with the person, then approve it (--yes).");
        }
        // Neither is lifted by approval: --yes is the agent's word that the person agreed to this change, not a
        // look at what the failed or interrupted one left behind. A person clears them explicitly.
        if (journal.SafetyStop is { } stop)
            return Finish(entry, Outcomes.Refused, $"A safety stop is active after a failed rollback ({stop}). The user checks the system, then clears it with 'jumpbag safety-stop clear'.");
        if (interrupted.Count > 0)
            return Finish(entry, Outcomes.Refused, Journal.WhyBlocked(interrupted));

        foreach (var warning in plan.Warnings)
            entry.Record("warning", "shown with the plan", true, warning);
        foreach (var hazard in plan.Hazards)
            entry.Record("hazard", hazard.Kind, true, $"approved: {hazard}");

        using var runner = new StepRunner(action, plan.Parameters);

        foreach (var (name, args) in Steps(manifest.Preconditions, plan.Parameters))
        {
            var result = runner.Check(name, args);
            entry.Record("precondition", name, result.Ok, result.Detail);
            if (!result.Ok)
                return Finish(entry, Outcomes.PreconditionFailed, $"Precondition {name} failed: {result.Detail.TrimEnd('.')}. Nothing was changed.");
        }

        try
        {
            foreach (var (name, args) in CaptureSteps(manifest, plan.Parameters))
            {
                entry.Captured.Add(new CapturedState(name, args, runner.Capture(name, args)));
                entry.Record("capture", name, true, "current state saved");
            }
        }
        catch (Exception ex)
        {
            return Finish(entry, Outcomes.Refused, $"The current state could not be saved, so nothing was changed: {EngineException.Describe(ex)}");
        }

        // A system-wide safety net for Confirm-tier changes and hazards. Its absence never blocks the change.
        if (plan.NeedsApproval)
        {
            var restorePoint = options.CreateRestorePoint($"JumpBag: {manifest.Title}");
            entry.Record("restore-point", "system restore", restorePoint.Ok, restorePoint.Detail);
        }

        // Written before anything changes, so an interrupted change can still be found and undone.
        entry.Outcome = Outcomes.Applying;
        journal.Save(entry);

        var applyName = manifest.DeclarativeName ?? manifest.Apply!;
        try
        {
            if (manifest.SetWslConfig is { } wslConfig)
            {
                var (key, value) = WslConfigTarget(wslConfig, plan.Parameters);
                JumpBag.Core.Virtualization.WslConfigWriter.Set(key, value);
                entry.Record("apply", applyName, true, value is null ? $"{key} removed from .wslconfig" : $".wslconfig {key}={value}");
            }
            else if (manifest.SetAudioDefault is { } audio)
            {
                var (device, direction, role) = AudioTarget(audio, plan.Parameters);
                JumpBag.Core.Peripherals.AudioWriter.SetDefault(device, direction, role);
                entry.Record("apply", applyName, true, $"{device} is now the {direction} default ({role})");
            }
            else if (manifest.SetDisplay is { } display)
            {
                var (target, hz, hdr) = DisplayTarget(display, plan.Parameters);
                if (hz is { } rate)
                    JumpBag.Core.Peripherals.DisplayWriter.SetRefreshRate(target, rate);
                if (hdr is { } on)
                    JumpBag.Core.Peripherals.DisplayWriter.SetHdr(target, on == "on");
                entry.Record("apply", applyName, true, hz is not null ? $"{target}: {hz} Hz" : $"{target}: HDR {hdr}");
            }
            else if (manifest.SetRegistry.Count > 0)
            {
                foreach (var write in RegistryWrites(manifest, plan.Parameters))
                    RegistryWriter.Write(write);
                entry.Record("apply", applyName, true, $"{manifest.SetRegistry.Count} value(s) written");
            }
            else
            {
                // Whatever apply returns last (for example what a cleanup freed) goes into the journal.
                var output = runner.RunScript(manifest.Apply!, new Dictionary<string, object?>());
                var report = output.Count > 0 ? ScriptHost.ToJson(output[^1])?.ToJsonString() : null;
                entry.Record("apply", applyName, true, report ?? "done");
            }
        }
        catch (Exception ex)
        {
            var message = EngineException.Describe(ex);
            entry.Record("apply", applyName, false, message);
            return Rollback(entry, action, runner, plan.Parameters, $"Apply failed: {message}");
        }

        foreach (var (name, args) in VerifySteps(manifest, plan.Parameters))
        {
            var result = runner.Check(name, args);
            entry.Record("verify", name, result.Ok, result.Detail);
            if (!result.Ok)
                return Rollback(entry, action, runner, plan.Parameters, $"Check {name} failed after the change: {result.Detail.TrimEnd('.')}.");
        }

        if (manifest.Deadman is { } deadman)
        {
            var window = options.DeadmanWindowOverride ?? TimeSpan.FromSeconds(deadman.WindowSeconds);

            // The person is asked straight away, like Windows' own display prompt, with the window as the time
            // to answer; automatic checks wait for the change to settle first.
            var asksPerson = deadman.Check == "display_confirmed";
            var seconds = ((int)window.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            entry.Record("deadman", deadman.Check, true,
                asksPerson ? $"asking the person to keep the change; {seconds} s to answer" : $"waiting {seconds} s, then confirming");
            SaveDuringWait(entry);

            // If this process dies while waiting, the backstop finishes the check (jumpbag journal settle).
            // Only automatic checks: a person's confirmation needs their session.
            // Only admin actions: as SYSTEM, a per-user action's rollback would write SYSTEM's own HKCU, not the person's.
            using var backstop = asksPerson || manifest.Elevation != "required" ? null : options.DeadmanBackstop?.Invoke(entry, window);
            if (!asksPerson)
                Thread.Sleep(window);

            var result = new CheckResult(false, "not run");
            JsonNode? deadmanArgs = asksPerson ? new JsonObject { ["seconds"] = (int)window.TotalSeconds } : null;
            for (var attempt = 1; attempt <= options.DeadmanAttempts && !result.Ok && !result.Definite; attempt++)
            {
                if (attempt > 1)
                    Thread.Sleep(options.DeadmanRetryDelay);
                result = options.DeadmanCheck?.Invoke(deadman.Check) ?? runner.Check(deadman.Check, deadmanArgs);
            }

            entry.Record("deadman", deadman.Check, result.Ok, result.Detail);
            if (!result.Ok)
            {
                SaveDuringWait(entry); // the failed result is on disk before the revert starts
                // A person answers at once; an automatic check fails only after the wait.
                return Rollback(entry, action, runner, plan.Parameters, asksPerson
                    ? $"Dead-man's switch: the change wasn't kept ({result.Detail}), so it was reverted."
                    : string.Create(CultureInfo.InvariantCulture, $"Dead-man's switch: {deadman.Check} still failed {window.TotalSeconds:0} s after the change ({result.Detail}), so the change was reverted."));
            }
        }

        CaptureAfter(entry, runner);
        return Finish(entry, Outcomes.Committed, null);
    }

    /// <summary>
    /// Finishes a dead-man check that its process didn't (it died during the window): runs the check now,
    /// keeps the change if it passes and reverts it if not. Waits briefly for the journal lock in case the
    /// original process is still shutting down; does nothing if it still holds the lock, or when the check
    /// was already decided. If the check had already failed before the process stopped during rollback,
    /// reverts immediately without checking again.
    /// </summary>
    public JournalEntry? Settle(string entryId, TimeSpan? lockWait = null)
    {
        IDisposable lockHandle;
        try
        {
            lockHandle = journal.AcquireLock(lockWait ?? TimeSpan.FromSeconds(30));
        }
        catch (EngineException)
        {
            return null; // the original process is still running and will decide itself
        }

        using (lockHandle)
        {
            var entry = journal.Load(entryId) ?? throw new EngineException($"No journal entry '{entryId}'.");
            if (!DeadmanPending(entry))
                return entry;

            var action = catalog.Find(entry.ActionId) ?? throw new EngineException($"Action {entry.ActionId} is no longer installed.");
            var deadman = action.Manifest.Deadman ?? throw new EngineException($"{entry.ActionId} has no dead-man's switch.");
            IReadOnlyDictionary<string, object> parameters;
            try
            {
                parameters = Parameters.Bind(action.Manifest.Params, entry.Parameters);
            }
            catch (EngineException)
            {
                parameters = new Dictionary<string, object>();
            }

            using var runner = new StepRunner(action, parameters);
            var checks = entry.Steps.Where(s => s.Phase == "deadman").ToList();
            if (checks.Count >= 2 && !checks[^1].Ok)
            {
                return Rollback(entry, action, runner, parameters,
                    $"Dead-man's switch: {deadman.Check} had already failed ({checks[^1].Detail}); the backstop finished reverting after jumpbag.exe stopped during rollback.");
            }

            var result = new CheckResult(false, "not run");
            for (var attempt = 1; attempt <= options.DeadmanAttempts && !result.Ok && !result.Definite; attempt++)
            {
                if (attempt > 1)
                    Thread.Sleep(options.DeadmanRetryDelay);
                result = options.DeadmanCheck?.Invoke(deadman.Check) ?? runner.Check(deadman.Check, null);
            }

            entry.Record("deadman", deadman.Check, result.Ok, $"{result.Detail} (finished by the backstop: jumpbag.exe stopped during the window)");
            if (result.Ok)
            {
                CaptureAfter(entry, runner);
                return Finish(entry, Outcomes.Committed, null);
            }

            journal.Save(entry); // the failed result is on disk before the revert starts
            return Rollback(entry, action, runner, parameters, $"Dead-man's switch: {deadman.Check} failed when the backstop checked after jumpbag.exe stopped ({result.Detail}), so the change was reverted.");
        }
    }

    /// <summary>The wait was recorded without a result, or a failed result was recorded without finishing rollback.</summary>
    internal static bool DeadmanPending(JournalEntry entry)
    {
        if (entry.UndoneBy is not null || entry.Outcome is not (Outcomes.Applying or Outcomes.Interrupted))
            return false;
        var checks = entry.Steps.Where(s => s.Phase == "deadman").ToList();
        return checks.Count == 1 || (checks.Count >= 2 && !checks[^1].Ok);
    }

    /// <summary>Restores the state captured by an earlier change, and verifies it.</summary>
    public JournalEntry Undo(string entryId, RunRequest request)
    {
        using var lockHandle = journal.AcquireLock(journal.ChangeWait);
        var interrupted = journal.MarkInterrupted();

        var original = journal.Load(entryId) ?? throw new EngineException($"No journal entry '{entryId}'.");
        if (original.UndoneBy is not null)
            throw new EngineException($"{entryId} was already undone by {original.UndoneBy}.");
        if (original.UndoOf is not null)
        {
            throw new EngineException(original.Outcome == Outcomes.Undone
                ? $"{entryId} is itself an undo. Run the action again instead."
                : $"{entryId} is an undo that didn't finish. Run 'jumpbag undo {original.UndoOf}' to try it again.");
        }
        if (!Outcomes.CanUndo(original.Outcome))
            throw new EngineException($"{entryId} ended as '{original.Outcome}', so there is nothing to undo.");
        if (original.Irreversible)
            throw new EngineException($"{original.ActionId} is irreversible and cannot be undone.");
        if (original.ActionId == Checkpoints.TimeMachine.RollbackActionId)
            throw new EngineException($"{entryId} rolled back to a checkpoint. Undo it with 'jumpbag rollback {original.Parameters.GetValueOrDefault("before")}', which returns to the state saved just before it.");

        var action = catalog.Find(original.ActionId)
            ?? throw new EngineException($"Action {original.ActionId} is no longer installed, so it can't be undone automatically.");
        if (WhyNotUndoable(original) is { } why)
            throw new EngineException($"{why} A checkpoint that holds the old values can put them back: 'jumpbag rollback <checkpoint>'. Nothing was changed.");

        // Refused before anything runs: a rollback without the rights it needs fails partway and sets the safety stop.
        if (action.Manifest.Elevation == "required" && !options.IsElevated())
            throw new EngineException($"{entryId} ({original.ActionId}) was made with administrator rights, so undoing it needs them too. {Elevation.HowTo} Nothing was changed.");

        // Steps that guard which registry key or service an action may touch run again on the saved
        // parameters: the journal is data, and undo must not write where the action itself couldn't.
        var guards = action.Manifest.Preconditions.Where(step => step.ContainsKey("registry_write_allowed") || step.ContainsKey("service_change_allowed")).ToList();
        IReadOnlyDictionary<string, object> parameters;
        string? bindError = null;
        try
        {
            parameters = Parameters.Bind(action.Manifest.Params, original.Parameters);
        }
        catch (EngineException ex)
        {
            bindError = ex.Message;
            parameters = new Dictionary<string, object>(); // a rollback script still gets -Captured
        }

        // The guards and the engine's own restore of registry values both need the parameters.
        var unbound = bindError is not null && (guards.Count > 0 || action.Manifest.SetRegistry.Count > 0 || action.Manifest.Capture.Any(step => step.ContainsKey("registry_value")));
        using var runner = new StepRunner(action, parameters);
        var changed = unbound ? [] : CompareStates(original, item => runner.Capture(item.Provider, item.Args));
        if (changed.Count > 0 && !request.Approved)
            throw new EngineException(DescribeExternalChanges(original.Id, changed));

        var entry = journal.Create(action);
        entry.UndoOf = original.Id;
        entry.Parameters = original.Parameters;
        entry.Captured = original.Captured;
        entry.RequestedBy = request.RequestedBy;
        entry.Reason = request.Reason;

        RecordUndoHazards(entry, original);

        if (original.Tier == "confirm" && !request.Approved)
            return Finish(entry, Outcomes.Refused, "Undoing a Confirm-tier change needs approval.");

        entry.Outcome = Outcomes.Applying;
        journal.Save(entry);

        if (unbound)
            return Finish(entry, Outcomes.Refused, $"The saved parameters no longer pass the action's checks ({bindError}), so it isn't undone. Nothing was changed.");

        foreach (var (name, args) in Steps(guards, parameters))
        {
            var result = runner.Check(name, args);
            entry.Record("undo-guard", name, result.Ok, result.Detail);
            if (!result.Ok)
                return Finish(entry, Outcomes.Refused, $"{name} refused the saved target: {result.Detail.TrimEnd('.')}. Nothing was changed.");
        }

        if (changed.Count > 0)
        {
            var replaced = changed.Where(c => c.Now is not null).Select(c => new CapturedState(c.Before.Provider, c.Before.Args, c.Now!)).ToList();
            if (replaced.Count > 0)
                entry.Replaced = replaced;
            foreach (var item in changed)
                entry.Record("replaced", DescribeTarget(item.Before), true, DescribeChange(item));
            journal.Save(entry);
        }

        var restored = Restore(entry, original.Captured, action, runner, parameters, "undo", out var scriptError);
        if (restored)
        {
            // An earlier try at this undo that was cut short is finished by this one, and stops blocking other changes.
            foreach (var done in interrupted.Where(e => e.UndoOf == original.Id).Append(original))
            {
                done.UndoneBy = entry.Id;
                journal.Save(done);
            }

            if (journal.SafetyStop is { } stop && stop.Contains(original.Id, StringComparison.Ordinal))
                entry.Record("safety-stop", "still active", true, "This change is undone now. Once the person has checked the PC, 'jumpbag safety-stop clear' lifts the stop.");
            return Finish(entry, Outcomes.Undone, scriptError);
        }

        journal.SetSafetyStop($"{entry.Id}: undo of {original.Id} ({original.ActionId}) did not restore the saved state");
        return Finish(entry, Outcomes.RollbackFailed, "The earlier state could not be fully restored.");
    }

    /// <summary>
    /// Why this version can't put back what an entry saved, known before anything is written; null when it can try. Undo
    /// refuses such an entry, and undo --since asks for the whole group first.
    /// </summary>
    public string? WhyNotUndoable(JournalEntry original)
    {
        if (catalog.Find(original.ActionId) is not { Manifest: { } manifest })
            return null; // no longer installed: its undo says so
        if (Major(manifest.Version) != Major(original.ActionVersion))
            return $"{original.ActionId} changed from {original.ActionVersion} to {manifest.Version}, and undo needs the same major version.";
        return original.Captured.FirstOrDefault(c => c.Provider == "registry_value" && RegistryWriter.LacksType(c.State)) is { } untyped
            ? $"{DescribeTarget(untyped)} was saved without its registry type, so it can't be put back."
            : null;
    }

    /// <summary>
    /// Names the hazards of an undo, which need no new yes. A saved registry value is judged by what undo writes back, as
    /// a checkpoint rollback does: turning a protection back on isn't a hazard, and turning it off again is. For the
    /// rest, undo writes the same places the approved hazard did.
    /// </summary>
    private static void RecordUndoHazards(JournalEntry undo, JournalEntry original)
    {
        static bool Names(StepRecord step, string what) => step.Detail.StartsWith($"approved: {what}.", StringComparison.OrdinalIgnoreCase);

        var approved = original.Steps.Where(s => s.Phase == "hazard").ToList();
        var values = original.Captured.Where(c => c.Provider == "registry_value").Select(c =>
        {
            var (path, name) = (c.Args?["path"]?.ToString() ?? "", c.Args?["name"]?.ToString() ?? "");
            var saved = c.State["kind"]?.ToString() == "DWord" ? c.State["value"]?.ToString() : null;
            return (Name: name, AnyWrite: Hazards.Registry(path, name), Undo: Hazards.Registry(path, name, saved));
        }).ToList();

        var kept = approved.Where(s => !values.Any(v => v.AnyWrite is { } any && Names(s, any.What))).ToList();
        foreach (var hazard in kept)
            undo.Record("hazard", hazard.Name, true, $"undo writes back where this hazard was approved: {hazard.Detail["approved: ".Length..]}");
        foreach (var (name, _, hazard) in values)
        {
            // Not when the whole key was named already.
            if (hazard is not null && !kept.Any(s => Names(s, hazard.What[..^(name.Length + 1)])))
                undo.Record("hazard", hazard.Kind, true, $"undo writes this value back: {hazard}");
        }
    }

    /// <summary>
    /// What something else changed since each change of a group was made, read before any of it is undone, so that
    /// undo --since can stop before it changes anything. The group is undone newest first: where a newer change in the
    /// group touched the same thing, its undo puts back what it saved, so that is what the older change will find.
    /// Changes whose action is no longer installed aren't compared: their undo says why it can't run.
    /// </summary>
    public IReadOnlyList<(JournalEntry Entry, string Differences)> GroupDifferences(IReadOnlyList<JournalEntry> newestFirst)
    {
        using var lockHandle = journal.AcquireLock(journal.ChangeWait);
        // One target under any spelling: registry paths by hive and key, and Windows names are case-insensitive.
        var putBack = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        static string Key(CapturedState item) => item.Provider == "registry_value"
            ? $"registry_value {RegistryTarget(item.Args)}"
            : $"{item.Provider} {item.Args?.ToJsonString()}";

        var found = new List<(JournalEntry, string)>();
        foreach (var original in newestFirst)
        {
            if (catalog.Find(original.ActionId) is { } action)
            {
                using var runner = new StepRunner(action, new Dictionary<string, object>()); // captures take no parameters
                var changed = CompareStates(original, item => putBack.TryGetValue(Key(item), out var expected) ? expected : runner.Capture(item.Provider, item.Args));
                if (changed.Count > 0)
                    found.Add((original, DescribeDifferences(changed)));
            }

            foreach (var item in original.Captured)
                putBack[Key(item)] = item.State;
        }

        return found;
    }

    /// <summary>
    /// The registry value a registry_value capture names, spelled one way: the normalized key, then the value's name (empty
    /// for the default value). NUL, which neither can hold, keeps a name with a backslash apart from a deeper key.
    /// </summary>
    internal static string RegistryTarget(JsonNode? args)
    {
        var path = args?["path"]?.ToString() ?? "";
        return $"{RegistryPaths.Normalize(path) ?? path}\0{RegistryWriter.ValueName(args?["name"]?.ToString() ?? "")}";
    }

    private sealed record ExternalChange(CapturedState Before, CapturedState After, JsonNode? Now, string? Error);

    /// <summary>Saves what each captured target looked like after the change succeeded, so undo can notice outside edits.</summary>
    private static void CaptureAfter(JournalEntry entry, StepRunner runner)
    {
        if (entry.Captured.Count == 0)
            return;

        var after = new List<CapturedState?>(entry.Captured.Count);
        foreach (var item in entry.Captured)
        {
            try
            {
                after.Add(new CapturedState(item.Provider, item.Args, runner.Capture(item.Provider, item.Args)));
            }
            catch (Exception)
            {
                after.Add(null);
            }
        }

        if (after.Any(s => s is not null))
            entry.After = after;
    }

    /// <summary>The captured targets whose state now (from <paramref name="now"/>) is neither the saved before nor the saved after.</summary>
    private static List<ExternalChange> CompareStates(JournalEntry original, Func<CapturedState, JsonNode> now)
    {
        if (original.After is not { Count: > 0 } savedAfter)
            return [];

        var changed = new List<ExternalChange>();
        for (var i = 0; i < original.Captured.Count && i < savedAfter.Count; i++)
        {
            if (savedAfter[i] is not { } after)
                continue;

            var before = original.Captured[i];
            JsonNode current;
            try
            {
                current = now(before);
            }
            catch (Exception ex)
            {
                changed.Add(new ExternalChange(before, after, null, EngineException.Describe(ex)));
                continue;
            }

            if (!StepRunner.MatchesState(before.Provider, after.State, current)
                && !StepRunner.MatchesState(before.Provider, before.State, current))
                changed.Add(new ExternalChange(before, after, current, null));
        }

        return changed;
    }

    private static string DescribeTarget(CapturedState captured) => captured.Provider switch
    {
        "registry_value" => $@"{captured.Args?["path"]}\{captured.Args?["name"]}",
        "service_state" => $"service {captured.Args?["name"]}",
        _ => captured.Args is null ? captured.Provider : $"{captured.Provider} {captured.Args.ToJsonString()}",
    };

    private static string DescribeChange(ExternalChange change) => change.Now is not null
        ? $"before {change.Before.State.ToJsonString()}, after {change.After.State.ToJsonString()}, replaced {change.Now.ToJsonString()}"
        : $"before {change.Before.State.ToJsonString()}, after {change.After.State.ToJsonString()}, could not read current state ({change.Error})";

    private static string DescribeDifferences(IReadOnlyList<ExternalChange> changed) =>
        string.Join("; ", changed.Select(c => c.Now is not null
            ? $"{DescribeTarget(c.Before)} (before: {c.Before.State.ToJsonString()}, after: {c.After.State.ToJsonString()}, now: {c.Now.ToJsonString()})"
            : $"{DescribeTarget(c.Before)} (before: {c.Before.State.ToJsonString()}, after: {c.After.State.ToJsonString()}, could not read now: {c.Error})"));

    private static string DescribeExternalChanges(string originalId, IReadOnlyList<ExternalChange> changed)
    {
        var details = DescribeDifferences(changed);
        return $"Something else changed what {originalId} touched after it ran: {details}. Run 'jumpbag undo {originalId} --yes' to restore the saved state anyway (what it replaces will be saved in the undo's journal entry). Nothing was changed.";
    }

    private JournalEntry Rollback(JournalEntry entry, CatalogAction action, StepRunner runner, IReadOnlyDictionary<string, object> parameters, string reason)
    {
        if (action.Manifest.Irreversible || (action.Manifest.Rollback is null && !action.Manifest.RestoredByEngine))
            return Finish(entry, Outcomes.Failed, $"{reason} The action is irreversible, so it could not be rolled back.");

        var restored = Restore(entry, entry.Captured, action, runner, parameters, "rollback", out var scriptError);
        if (!restored)
            journal.SetSafetyStop($"{entry.Id}: rollback of {entry.ActionId} did not restore the saved state");

        return Finish(entry, restored ? Outcomes.RolledBack : Outcomes.RollbackFailed, scriptError is null ? reason : $"{reason} {scriptError}");
    }

    /// <param name="scriptError">What the restore threw though the saved state is back: what it does beyond that state may be missing.</param>
    private static bool Restore(JournalEntry record, IReadOnlyList<CapturedState> captured, CatalogAction action, StepRunner runner,
        IReadOnlyDictionary<string, object> parameters, string phase, out string? scriptError)
    {
        scriptError = null;
        var done = "done";
        var rollback = action.Manifest.DeclarativeName ?? action.Manifest.Rollback ?? "registry_value";
        string? thrown = null;
        try
        {
            if (action.Manifest.SetWslConfig is not null)
            {
                foreach (var state in captured)
                    JumpBag.Core.Virtualization.WslConfigWriter.Restore(state.State);
            }
            else if (action.Manifest.SetAudioDefault is not null)
            {
                foreach (var state in captured)
                    JumpBag.Core.Peripherals.AudioWriter.Restore(state.State);
            }
            else if (action.Manifest.SetDisplay is not null)
            {
                foreach (var state in captured)
                    JumpBag.Core.Peripherals.DisplayWriter.Restore(state.Args!["display"]!.ToString(), state.State);
            }
            else
            {
                // The engine puts back every registry value it saved, newest first. The journal is data, so it puts back
                // only values that this action's own capture steps name with these parameters, and checks them all first.
                var allowed = RegistryCaptures(action.Manifest, parameters).Select(s => RegistryTarget(s.Args)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var values = captured.Where(s => s.Provider == "registry_value").Reverse().ToList();
                if (values.FirstOrDefault(s => !allowed.Contains(RegistryTarget(s.Args))) is { } stray)
                {
                    record.Record(phase, rollback, false, $"The saved state names a registry value that {action.Manifest.Id} doesn't capture ({DescribeTarget(stray)}), so nothing is restored.");
                    return false;
                }
                foreach (var state in values)
                    RegistryWriter.Restore(state.Args, state.State);

                // A rollback script, if the action has one, runs after. One capture is passed as its state, several as a list in manifest order.
                if (action.Manifest.Rollback is { } script)
                {
                    object? argument = captured.Count == 1
                        ? ScriptHost.ToPowerShell(captured[0].State)
                        : captured.Select(c => ScriptHost.ToPowerShell(c.State)).ToArray();
                    // A sentence it returns last goes into the journal (a boot trial's task that couldn't be deleted).
                    var output = runner.RunScript(script, new Dictionary<string, object?> { ["Captured"] = argument });
                    if (output.Count > 0 && ScriptHost.ToJson(output[^1]) is JsonValue last && last.TryGetValue<string>(out var said) && said.Length > 0)
                        done = said;
                }
            }

            record.Record(phase, rollback, true, done);
        }
        catch (Exception ex)
        {
            thrown = EngineException.Describe(ex);
            record.Record(phase, rollback, false, thrown);
        }

        // If the rollback threw and there is nothing to verify against, keep it as a failure.
        if (captured.Count == 0)
            return thrown is null;

        var allRestored = true;
        foreach (var state in captured)
        {
            bool matches;
            string detail;
            try
            {
                matches = runner.Matches(state.Provider, state.Args, state.State);
                detail = matches ? "matches the saved state" : "differs from the saved state";
            }
            catch (Exception ex)
            {
                matches = false;
                detail = $"differs from the saved state ({EngineException.Describe(ex)})";
            }

            record.Record($"{phase}-check", state.Provider, matches, detail);
            allRestored &= matches;
        }

        if (allRestored && thrown is not null)
            scriptError = $"The saved state is back, but {rollback} failed, so something else it does may be missing: {thrown}";
        return allRestored;
    }

    /// <summary>A save that may fail (a full disk) without stopping the dead-man check and its revert, which matter more.</summary>
    private void SaveDuringWait(JournalEntry entry)
    {
        try
        {
            journal.Save(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            entry.Record("journal", "save", false, EngineException.Describe(ex));
        }
    }

    private JournalEntry Finish(JournalEntry entry, string outcome, string? error)
    {
        entry.Outcome = outcome;
        entry.Error = error;
        entry.Finished = DateTimeOffset.Now;
        journal.Save(entry);
        return entry;
    }

    private static IEnumerable<(string Name, JsonNode? Args)> Steps(List<Dictionary<string, object?>> steps, IReadOnlyDictionary<string, object> parameters)
    {
        foreach (var step in steps)
        {
            var (name, value) = step.First();
            yield return (name, ScriptHost.ToJson(Parameters.Substitute(value, parameters)));
        }
    }

    /// <summary>The registry values a set_registry writes, with parameters filled in.</summary>
    private static IEnumerable<RegistryWrite> RegistryWrites(ActionManifest manifest, IReadOnlyDictionary<string, object> parameters)
    {
        string Text(string value) => Convert.ToString(Parameters.Substitute(value, parameters), CultureInfo.InvariantCulture) ?? "";
        return manifest.SetRegistry.Select(w => new RegistryWrite { Path = Text(w.Path), Name = Text(w.Name), Type = Text(w.Type), Value = Text(w.Value) });
    }

    /// <summary>The display, refresh rate and HDR state a set_display names, with parameters filled in.</summary>
    private static (string Display, int? Hz, string? Hdr) DisplayTarget(DisplayChange change, IReadOnlyDictionary<string, object> parameters)
    {
        string? Text(string? value) => value is null ? null : Convert.ToString(Parameters.Substitute(value, parameters), CultureInfo.InvariantCulture);
        var hz = Text(change.RefreshHz);
        return (Text(change.Display)!, hz is null ? null : int.Parse(hz, CultureInfo.InvariantCulture), Text(change.Hdr)?.ToLowerInvariant());
    }

    /// <summary>The .wslconfig key and value a set_wsl_config names, with parameters filled in (null value: remove).</summary>
    private static (string Key, string? Value) WslConfigTarget(WslConfigChange change, IReadOnlyDictionary<string, object> parameters)
    {
        string? Text(string? value) => value is null ? null : Convert.ToString(Parameters.Substitute(value, parameters), CultureInfo.InvariantCulture);
        var value = Text(change.Value);
        return (Text(change.Key)!, string.IsNullOrEmpty(value) ? null : value);
    }

    private static (string Device, string Direction, string Role) AudioTarget(AudioDefaultChange change, IReadOnlyDictionary<string, object> parameters)
    {
        string Text(string value) => Convert.ToString(Parameters.Substitute(value, parameters), CultureInfo.InvariantCulture) ?? "";
        return (Text(change.Device), Text(change.Direction).ToLowerInvariant(), Text(change.Role).ToLowerInvariant());
    }

    /// <summary>Declarative tweaks capture every value they will write; scripted actions declare their own.</summary>
    private static IEnumerable<(string Name, JsonNode? Args)> CaptureSteps(ActionManifest manifest, IReadOnlyDictionary<string, object> parameters)
    {
        if (manifest.SetWslConfig is not null)
            return [("wsl_config", null)];
        if (manifest.SetAudioDefault is { } audio)
            return [("audio_defaults", new JsonObject { ["direction"] = AudioTarget(audio, parameters).Direction })];
        if (manifest.SetDisplay is { } display)
            return [("display_mode", new JsonObject { ["display"] = DisplayTarget(display, parameters).Display })];
        return manifest.SetRegistry.Count > 0 ? RegistryCaptures(manifest, parameters) : Steps(manifest.Capture, parameters);
    }

    /// <summary>
    /// The registry values an action captures. Only these steps get their parameters filled in, so an action that
    /// captures none doesn't need saved parameters that still pass its checks.
    /// </summary>
    private static IEnumerable<(string Name, JsonNode? Args)> RegistryCaptures(ActionManifest manifest, IReadOnlyDictionary<string, object> parameters) =>
        manifest.SetRegistry.Count > 0
            ? RegistryWrites(manifest, parameters).Select(w => ("registry_value", (JsonNode?)new JsonObject { ["path"] = w.Path, ["name"] = w.Name }))
            : Steps(manifest.Capture.Where(step => step.ContainsKey("registry_value")).ToList(), parameters);

    /// <summary>Declarative tweaks verify that every value reads back as written.</summary>
    private static IEnumerable<(string Name, JsonNode? Args)> VerifySteps(ActionManifest manifest, IReadOnlyDictionary<string, object> parameters)
    {
        if (manifest.SetWslConfig is { } wslConfig)
        {
            var (key, value) = WslConfigTarget(wslConfig, parameters);
            return [("wsl_config_is", new JsonObject { ["key"] = key, ["value"] = value })];
        }

        if (manifest.SetAudioDefault is { } audio)
        {
            var (device, direction, role) = AudioTarget(audio, parameters);
            return [("audio_default_is", new JsonObject { ["device"] = device, ["direction"] = direction, ["role"] = role })];
        }

        if (manifest.SetDisplay is { } display)
        {
            var (target, hz, hdr) = DisplayTarget(display, parameters);
            return [("display_mode_is", new JsonObject { ["display"] = target, ["refresh_hz"] = hz, ["hdr"] = hdr })];
        }

        return manifest.SetRegistry.Count > 0
            ? RegistryWrites(manifest, parameters).Select(w => ("registry_value_equals", (JsonNode?)new JsonObject { ["path"] = w.Path, ["name"] = w.Name, ["value"] = w.Value }))
            : Steps(manifest.Verify, parameters);
    }

    private static List<string> Describe(ActionManifest manifest, IReadOnlyDictionary<string, object> parameters)
    {
        string Line((string Name, JsonNode? Args) step) =>
            step.Args is null ? step.Name : $"{step.Name} {step.Args.ToJsonString()}";

        var lines = new List<string> { $"Tier: {manifest.Tier}{(manifest.Irreversible ? " (irreversible)" : "")}" };
        lines.AddRange(Steps(manifest.Preconditions, parameters).Select(s => $"Check first: {Line(s)}"));

        if (manifest.SetWslConfig is { } wslConfig)
        {
            var (key, value) = WslConfigTarget(wslConfig, parameters);
            lines.Add(value is null ? $"Set: remove {key} from .wslconfig so WSL uses its default, saving the file first" : $"Set: {key}={value} in .wslconfig, saving the file first");
            lines.Add("Verify: the file holds the new setting");
        }
        else if (manifest.SetAudioDefault is { } audio)
        {
            var (device, direction, role) = AudioTarget(audio, parameters);
            lines.Add($"Set: {device} as the {direction} default for {(role == "all" ? "apps and calls" : role)}, saving the current defaults first");
            lines.Add("Verify: Windows reports the new default");
        }
        else if (manifest.SetDisplay is { } display)
        {
            var (target, hz, hdr) = DisplayTarget(display, parameters);
            lines.Add(hz is not null ? $"Set: {target} to {hz} Hz, saving the current mode first" : $"Set: turn HDR {hdr} for {target}, saving the current state first");
            lines.Add("Verify: the display reports the new setting");
        }
        else if (manifest.SetRegistry.Count > 0)
        {
            lines.AddRange(RegistryWrites(manifest, parameters).Select(w => $"Set: {w.Path}\\{w.Name} = {(w.Value.Length == 0 ? "(empty)" : w.Value)} ({w.Type}), saving the current value first"));
            lines.Add("Verify: every value reads back as written");
        }
        else
        {
            lines.AddRange(Steps(manifest.Capture, parameters).Select(s => $"Save current state: {Line(s)}"));
            var args = string.Join(" ", parameters.Select(p => $"{p.Key}={(p.Value is Array a ? string.Join(",", a.Cast<object>()) : p.Value)}"));
            lines.Add($"Apply: {manifest.Apply} {args}".TrimEnd());
            lines.AddRange(Steps(manifest.Verify, parameters).Select(s => $"Verify: {Line(s)}"));

            // What the scripts run, as the pack lists it. It documents; it doesn't limit.
            if (manifest.Commands.Count > 0)
                lines.Add($"Runs: {string.Join(", ", manifest.Commands)}");
        }

        lines.Add($"Touches: {string.Join(", ", manifest.Touches)}{(manifest.Elevation == "required" ? "; needs administrator rights" : "")}");

        if (manifest.Deadman is { Check: "display_confirmed" } asks)
            lines.Add($"Dead-man's switch: you are asked to keep the change; without a Yes within {asks.WindowSeconds} s it is reverted");
        else if (manifest.Deadman is { } deadman)
            lines.Add($"Dead-man's switch: {deadman.Check} must pass {deadman.WindowSeconds} s after the change, or it is reverted");
        if (manifest.Applies is "wsl-restart")
            lines.Add("Takes effect: when WSL next starts (after wsl --shutdown, or about 8 seconds after every distro closes)");
        else if (manifest.Applies is { } applies)
            lines.Add($"Takes effect: {applies.Replace('-', ' ')}");
        lines.Add(manifest.Irreversible
            ? "If anything fails: stop (this action cannot be rolled back)"
            : manifest.Rollback is null
                ? "If anything fails: put every saved value back, then confirm they match"
                : $"If anything fails: roll back with {manifest.Rollback}, then confirm the saved state is back");
        return lines;
    }

    private static List<string> ApplicableWarnings(ActionManifest manifest) =>
        manifest.Warnings.Select(step => step.Keys.First()).Where(PlanWarnings.Implemented.Contains)
            .Select(PlanWarnings.Evaluate).OfType<string>().Distinct().ToList();

    private static void RequireImplemented(List<Dictionary<string, object?>> steps, IReadOnlySet<string> implemented, string kind, List<string> problems)
    {
        foreach (var name in steps.Select(step => step.Keys.First()).Where(name => !implemented.Contains(name)))
            problems.Add($"{kind} '{name}' is not implemented yet.");
    }

    private static IEnumerable<string> ScriptReferences(ActionManifest manifest)
    {
        if (manifest.Apply is { } apply)
            yield return apply;
        if (manifest.Rollback is { } rollback)
            yield return rollback;
        foreach (var step in manifest.Preconditions.Concat(manifest.Capture).Concat(manifest.Verify).Concat(manifest.State))
        {
            if (step.TryGetValue("script", out var reference) && reference is string text)
                yield return text;
        }
    }

    private static string Major(string version) => version.Split('.')[0];
}
