using JumpBag.Core.Network;
using JumpBag.Engine;

/// <summary>
/// 'jumpbag network fix', 'jumpbag repair fix' and 'jumpbag drivers fix': the offline fixers. Each fix runs exactly as
/// 'jumpbag run' would: trusted locations when elevated, the JumpBag service for changes that need administrator
/// rights, and the service's desktop dialog for Confirm-tier changes. A "yes" typed here never approves a
/// change on its own while the service is installed, so piping answers in can't stand in for the person.
/// </summary>
internal static class DoctorCommands
{
    public static int Run(string area, string[] options, TextWriter stdout, TextWriter stderr)
    {
        var passThrough = new List<string>();
        string? packs = null;
        for (var i = 0; i < options.Length; i++)
        {
            if (options[i] is "--packs" or "--journal" && i + 1 < options.Length)
            {
                if (options[i] == "--packs")
                    packs = options[i + 1];
                passThrough.AddRange([options[i], options[++i]]);
            }
            else
            {
                stderr.WriteLine($"Unknown option: {options[i]}");
                return 2;
            }
        }

        var catalog = ActionCatalog.Load(packs ?? ActionCommands.DefaultPacksRoot());
        foreach (var problem in catalog.Problems)
            stderr.WriteLine(problem);

        // Planning only describes the change. With the JumpBag service installed, a change needing administrator
        // rights isn't refused here: the service asks at the desktop and runs it.
        var serviceInstalled = JumpBag.Core.Service.ActionServiceClient.IsInstalled();
        var planner = new TransactionEngine(catalog, new Journal(Journal.DefaultDirectory), new EngineOptions
        {
            IsElevated = () => serviceInstalled || JumpBag.Core.Insight.Elevation.IsElevated(),
        });

        ActionPlan Plan(SuggestedFix fix) => planner.Plan(fix.Action, fix.Parameters);
        FixOutcome Fix(SuggestedFix fix) => RunFix(fix, $"offline {area} fix", passThrough);
        FixOutcome PutBackRun(IReadOnlyList<string> ids) => PutBack(ids, $"offline {area} fix didn't help", passThrough);

        var doctor = area switch
        {
            "network" => (Func<int>)new NetworkDoctor(() => NetworkDiagnoser.Run(), Plan, Fix, Console.In, stdout, PutBackRun).Run,
            "repair" => new Doctor(Doctors.RepairIntro, Doctors.RepairWorking, () => Doctors.Repair(JumpBag.Core.Insight.RepairCollector.Collect()), Plan, Fix, Console.In, stdout) { PutBack = PutBackRun }.Run,
            "drivers" => new Doctor(Doctors.DriversIntro, Doctors.DriversWorking, () => Doctors.Drivers(JumpBag.Core.Devices.DevicesCollector.Collect()), Plan, Fix, Console.In, stdout) { PutBack = PutBackRun }.Run,
            _ => throw new ArgumentOutOfRangeException(nameof(area)),
        };

        try
        {
            return doctor();
        }
        catch (EngineException ex)
        {
            stderr.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Runs the fix through 'jumpbag run'. --yes stands for the answer typed here; with the service installed,
    /// Confirm-tier and administrator changes are approved in its dialog regardless.
    /// </summary>
    private static FixOutcome RunFix(SuggestedFix fix, string reason, List<string> passThrough)
    {
        var args = new List<string> { fix.Action };
        args.AddRange(fix.Parameters.Select(p => $"{p.Key}={p.Value}"));
        args.AddRange(["--yes", "--reason", reason]);
        args.AddRange(passThrough);

        using var output = new StringWriter();
        var exit = ActionCommands.Run("run", [.. args], output, output);
        var text = output.ToString().TrimEnd();

        // A reversible change says how to undo it; that id lets the run offer to put its fixes back.
        var undo = System.Text.RegularExpressions.Regex.Match(text, @"jumpbag undo (\S+)");
        return new FixOutcome(exit == 0, text) { EntryId = exit == 0 && undo.Success ? undo.Groups[1].Value : null };
    }

    /// <summary>
    /// jumpbag undo --since the first --only these: exactly this run's changes, not any other made meanwhile. The typed
    /// "y" stands for the approval; with the service, its dialog asks too.
    /// </summary>
    private static FixOutcome PutBack(IReadOnlyList<string> ids, string reason, List<string> passThrough)
    {
        using var output = new StringWriter();
        var exit = ActionCommands.Run("undo", ["--since", ids[0], "--only", string.Join(',', ids), "--yes", "--reason", reason, .. passThrough], output, output);
        return new FixOutcome(exit == 0, output.ToString().TrimEnd());
    }
}
