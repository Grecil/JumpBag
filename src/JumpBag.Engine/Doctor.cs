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
public sealed record FixOutcome(bool Kept, string Message);

/// <summary>
/// The offline fixers' conversation ('jumpbag network fix', 'jumpbag repair fix', 'jumpbag drivers fix'):
/// check, explain, offer the fixes for the first problem, show the plan, ask, run it the way 'jumpbag run'
/// does (journaled, verified, undoable; with the JumpBag service, its dialog approves), and check again.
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

    /// <summary>0 when nothing is broken at the end, 1 otherwise.</summary>
    public int Run()
    {
        output.WriteLine(intro);
        var fixesRun = 0;
        while (true)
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

            if (!actionPlan.CanRun)
            {
                foreach (var problem in actionPlan.Problems)
                    output.WriteLine($"  Can't run: {problem}");
                return 1;
            }

            // Confirm-tier changes need a typed "yes", not just "y".
            var confirmTier = actionPlan.Action.Manifest.Tier == "confirm";
            var answer = Ask(confirmTier ? "This change needs your approval. Type yes to go ahead: " : "Go ahead? [y/N] ");
            if (!(confirmTier ? answer == "yes" : answer is "y" or "yes"))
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

    /// <summary>A journal entry as the person should hear it.</summary>
    public static FixOutcome FromEntry(JournalEntry entry) => new(
        entry.Outcome == Outcomes.Committed,
        entry.Outcome switch
        {
            Outcomes.Committed when !entry.Irreversible => $"Done. To undo it: jumpbag undo {entry.Id}",
            Outcomes.Committed => "Done.",
            Outcomes.RolledBack => $"That didn't help, so it was put back as it was. {entry.Error}",
            _ => $"The fix did not finish ({entry.Outcome}). {entry.Error}",
        });
}
