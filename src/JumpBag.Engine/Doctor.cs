using JumpBag.Core.Network;

namespace JumpBag.Engine;

/// <summary>One thing a doctor checked: ok, warning, failed or skipped, with what it found.</summary>
public sealed record DoctorCheck(string Name, string Status, List<string> Findings);

/// <summary>
/// What a doctor found: its checks, a one-line summary, and the fixes for the first broken check.
/// Advice is what to say when something is broken but no action fixes it.
/// </summary>
public sealed record DoctorReport(List<DoctorCheck> Checks, string Summary, bool Broken, List<SuggestedFix> Fixes, string? Advice = null);

/// <summary>How a fix went: kept, or not (refused, rolled back, failed), with what to tell the person.</summary>
public sealed record FixOutcome(bool Kept, string Message)
{
    /// <summary>The journal entry of a kept fix that can be undone, so the run can offer to put its fixes back.</summary>
    public string? EntryId { get; init; }
}

/// <summary>
/// The offline fixers' conversation ('jumpbag network fix', 'jumpbag drivers fix'):
/// check, explain, offer the fixes for the first problem, show the plan, ask, run it the way 'jumpbag run'
/// does (journaled, verified, undoable), and check again.
/// No internet and no model needed.
/// </summary>
public sealed class Doctor(
    string intro,
    string working,
    Func<DoctorReport> diagnose,
    Func<SuggestedFix, ActionPlan> plan,
    Func<SuggestedFix, FixOutcome> run,
    TextReader input,
    TextWriter output)
{
    public const int MaxFixes = 3;

    /// <summary>
    /// Undoes exactly these changes, newest first (jumpbag undo --since the first --only these). When the problem is
    /// still there after this run's fixes, the run offers to put them back, and no other change made meanwhile;
    /// null leaves that out.
    /// </summary>
    public Func<IReadOnlyList<string>, FixOutcome>? PutBack { get; init; }

    /// <summary>What else changed what these changes touched since they ran, as undo --since shows it, or null when nothing did.</summary>
    public Func<IReadOnlyList<string>, string?>? Differences { get; init; }

    private readonly List<string> fixesKept = [];

    /// <summary>0 when nothing is broken at the end, 1 otherwise.</summary>
    public int Run()
    {
        output.WriteLine(intro);
        var fixesRun = 0;
        while (true)
        {
            var result = Step(ref fixesRun);
            if (result is not { } exit)
                continue;
            if (exit != 0)
                OfferToPutBack();
            return exit;
        }
    }

    /// <summary>When this run's fixes didn't solve it, offer to undo them all, newest first.</summary>
    private void OfferToPutBack()
    {
        if (fixesKept.Count == 0 || PutBack is null)
            return;
        output.WriteLine();
        var answer = Ask($"The problem is still there. Put back the {fixesKept.Count} change(s) this run made? [y/N] ");
        if (answer is not ("y" or "yes"))
        {
            output.WriteLine($"Kept them. To put them back later: jumpbag undo --since {fixesKept[0]} --only {string.Join(',', fixesKept)}");
            return;
        }

        if (WhatElseChanged() is { } differences)
        {
            output.WriteLine(differences);
            if (Ask("Putting them back overwrites any such changes (the journal keeps what it replaces). Type yes to go ahead: ") != "yes")
            {
                output.WriteLine($"Nothing was changed. To put them back anyway: jumpbag undo --since {fixesKept[0]} --only {string.Join(',', fixesKept)} --yes");
                return;
            }
        }

        output.WriteLine(PutBack(fixesKept).Message);
    }

    /// <summary>The differences to show before putting back. A check that fails is shown too: it doesn't mean nothing changed.</summary>
    private string? WhatElseChanged()
    {
        try
        {
            return Differences?.Invoke(fixesKept);
        }
        catch (Exception ex)
        {
            return $"JumpBag couldn't check whether something else changed what these changes touched: {EngineException.Describe(ex)}";
        }
    }

    /// <summary>One round: check, and if something is broken, offer and run a fix. Null to go round again.</summary>
    private int? Step(ref int fixesRun)
    {
        {
            var report = diagnose();
            output.WriteLine();
            WriteReport(report, output);

            if (!report.Broken)
                return 0;

            if (report.Fixes.Count == 0)
            {
                output.WriteLine();
                output.WriteLine(report.Advice ?? "There is no automatic fix for this. The finding above says what to do.");
                return 1;
            }

            if (fixesRun == MaxFixes)
            {
                output.WriteLine();
                output.WriteLine($"Stopping after {MaxFixes} fixes. See the finding above, or get help once you're back online.");
                return 1;
            }

            output.WriteLine();
            output.WriteLine("Suggested fixes:");
            for (var i = 0; i < report.Fixes.Count; i++)
                output.WriteLine($"  [{i + 1}] {report.Fixes[i].Why}");

            // With one fix there is nothing to choose: its plan is shown next, and the approval below is the only question.
            var choice = report.Fixes.Count == 1
                ? 1
                : int.TryParse(Ask($"Which fix (1-{report.Fixes.Count}), or Enter to stop? "), out var number) && number >= 1 && number <= report.Fixes.Count ? number : 0;
            if (choice == 0)
            {
                output.WriteLine("Nothing was changed.");
                return 1;
            }

            var fix = report.Fixes[choice - 1];
            var actionPlan = plan(fix);
            output.WriteLine();
            output.WriteLine($"{fix.Command}");
            foreach (var step in actionPlan.Steps)
                output.WriteLine($"  {step}");
            foreach (var warning in actionPlan.Warnings)
                output.WriteLine($"  Warning: {warning}");
            foreach (var hazard in actionPlan.Hazards)
                output.WriteLine($"  HAZARD: {hazard}");

            if (!actionPlan.CanRun)
            {
                foreach (var problem in actionPlan.Problems)
                    output.WriteLine($"  Can't run: {problem}");
                return 1;
            }

            // Confirm-tier changes and hazards need a typed "yes", not just "y".
            var needsApproval = actionPlan.NeedsApproval;
            var answer = Ask(needsApproval ? "This change needs your approval. Type yes to go ahead: " : "Go ahead? [y/N] ");
            if (!(needsApproval ? answer == "yes" : answer is "y" or "yes"))
            {
                output.WriteLine("Nothing was changed.");
                return 1;
            }

            output.WriteLine(working);
            var outcome = run(fix);
            fixesRun++;
            output.WriteLine(outcome.Message);
            if (!outcome.Kept)
                return 1;
            if (outcome.EntryId is { } id)
                fixesKept.Add(id);

            return null;
        }
    }

    private string Ask(string question)
    {
        output.Write(question);
        output.Flush();
        // Windows PowerShell puts a byte-order mark in front of text it pipes to a program; it isn't part of the answer.
        return (input.ReadLine() ?? "").Replace("﻿", "", StringComparison.Ordinal).Trim().ToLowerInvariant();
    }

    /// <summary>One line per check, with findings for anything not ok, then the summary.</summary>
    public static void WriteReport(DoctorReport report, TextWriter output)
    {
        foreach (var check in report.Checks)
        {
            var mark = check.Status switch
            {
                "ok" => "[ok]  ",
                "warning" => "[warn]",
                "failed" => "[FAIL]",
                _ => "[--]  ",
            };
            output.WriteLine($"{mark} {check.Name}");
            if (check.Status is "warning" or "failed")
            {
                foreach (var finding in check.Findings)
                    output.WriteLine($"         {finding}");
            }
        }

        output.WriteLine();
        output.WriteLine(report.Summary);
    }
}
