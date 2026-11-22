using Agent.Core.Network;

namespace Agent.Engine;

/// <summary>
/// The offline network fixer behind 'agent network fix': diagnose, explain, offer the suggested fix,
/// run it through the engine after the person agrees, and diagnose again. It needs no internet and
/// no model, so it works exactly when the coding agent can't be reached.
/// </summary>
public sealed class NetworkDoctor(
    Func<NetworkDiagnosis> diagnose,
    Func<SuggestedFix, ActionPlan> plan,
    Func<SuggestedFix, JournalEntry> run,
    TextReader input,
    TextWriter output)
{
    public const int MaxFixes = 3;

    /// <summary>0 when the network works at the end, 1 otherwise.</summary>
    public int Run()
    {
        output.WriteLine("Checking the network. This works offline; nothing changes without your OK.");
        var fixesRun = 0;
        while (true)
        {
            var diagnosis = diagnose();
            output.WriteLine();
            WriteReport(diagnosis, output);

            if (diagnosis.FirstBrokenLayer is null)
                return 0;

            if (diagnosis.Fixes.Count == 0)
            {
                output.WriteLine();
                output.WriteLine("There is no automatic fix for this. The finding above says what to do.");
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
            for (var i = 0; i < diagnosis.Fixes.Count; i++)
                output.WriteLine($"  [{i + 1}] {diagnosis.Fixes[i].Why}");

            // With one fix there is nothing to choose: its plan is shown next, and the approval below is the only question.
            var choice = diagnosis.Fixes.Count == 1
                ? 1
                : int.TryParse(Ask($"Which fix (1-{diagnosis.Fixes.Count}), or Enter to stop? "), out var number) && number >= 1 && number <= diagnosis.Fixes.Count ? number : 0;
            if (choice == 0)
            {
                output.WriteLine("Nothing was changed.");
                return 1;
            }

            var fix = diagnosis.Fixes[choice - 1];
            var actionPlan = plan(fix);
            output.WriteLine();
            output.WriteLine($"{fix.Command}");
            foreach (var step in actionPlan.Steps)
                output.WriteLine($"  {step}");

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

            output.WriteLine("Working. Changes that could cut the connection wait a few seconds and check the network before they're kept.");
            var entry = run(fix);
            fixesRun++;
            output.WriteLine(entry.Outcome switch
            {
                Outcomes.Committed when !entry.Irreversible => $"Done. To undo it: agent undo {entry.Id}",
                Outcomes.Committed => "Done.",
                Outcomes.RolledBack => $"That didn't help, so it was put back as it was. {entry.Error}",
                _ => $"The fix did not finish ({entry.Outcome}). {entry.Error}",
            });

            if (entry.Outcome != Outcomes.Committed)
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

    /// <summary>The ladder as plain text: one line per layer, with findings for anything not ok.</summary>
    public static void WriteReport(NetworkDiagnosis diagnosis, TextWriter output)
    {
        foreach (var layer in diagnosis.Layers)
        {
            var mark = layer.Status switch
            {
                "ok" => "[ok]  ",
                "warning" => "[warn]",
                "failed" => "[FAIL]",
                _ => "[--]  ",
            };
            output.WriteLine($"{mark} {LayerName(layer.Layer)}");
            if (layer.Status is "warning" or "failed")
            {
                foreach (var finding in layer.Findings)
                    output.WriteLine($"         {finding}");
            }
        }

        output.WriteLine();
        output.WriteLine(diagnosis.Summary);
    }

    private static string LayerName(string layer) => layer switch
    {
        "adapter" => "Network adapter",
        "wifi" => "Wi-Fi signal",
        "ip" => "IP address",
        "gateway" => "Router",
        "dns" => "DNS (looking up names)",
        "internet" => "Internet",
        "apps" => "Proxy, VPN and firewall",
        _ => layer,
    };
}
