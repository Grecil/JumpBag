using System.Diagnostics;
using System.Net.NetworkInformation;
using JumpBag.Core.Insight;
using JumpBag.Core.Packs;

namespace JumpBag.Engine;

/// <summary>One action's round trip: passed, failed, not applicable here, or skipped (and why).</summary>
public sealed record RoundTripResult(string Action, string Result, string Detail, double Seconds);

/// <summary>
/// Runs pack actions for real, then undoes them, on a disposable machine: each must commit (its own checks
/// pass) and its undo must put back exactly the state saved before (the engine's undo check). This changes
/// Windows, so it refuses to run anywhere but Windows Sandbox or a virtual machine an administrator marked
/// disposable in HKLM (a GitHub-hosted runner's workflow marks itself). Release builds leave it out.
/// </summary>
public static class RoundTrip
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string NotApplicable = "not applicable";
    public const string Skipped = "skipped";

    /// <summary>The marker a disposable VM's administrator sets: HKLM\SOFTWARE\JumpBag\Testing, DisposableMachine = 1.</summary>
    public const string MarkerKey = @"SOFTWARE\JumpBag\Testing";
    public const string MarkerValue = "DisposableMachine";

    /// <summary>
    /// Null on a disposable machine; otherwise why it won't run here. Every path needs a virtual machine and
    /// something only an administrator can set: environment variables and a user name can be set by anyone (an
    /// agent included), and plenty of everyday PCs are virtual machines (Windows 365, Dev Box, Parallels).
    /// Windows Sandbox is recognized by its container execution service; any other VM by the HKLM marker, which
    /// the registry pack writes only after a yes (it's a hazard). Release builds accept only Windows Sandbox, where
    /// Invoke-RoundTrips.ps1 -Release checks the release programs themselves before a tag.
    /// </summary>
    public static string? WhyNotDisposable(string? userName = null, Func<bool>? isVirtual = null, Func<bool>? hasSandboxService = null, Func<bool>? isMarked = null, bool? release = null)
    {
        userName ??= Environment.UserName;
        isVirtual ??= IsVirtualMachine;
        hasSandboxService ??= HasSandboxService;
        isMarked ??= IsMarkedDisposable;
        release ??= ReleaseBuild;

        var why = release.Value
            ? "Round trips and scenarios change Windows for real (network, services, registry, power settings), so a release build runs them only in Windows Sandbox: use tests/sandbox/Invoke-RoundTrips.ps1 -Release <zip>."
            : "Round trips and scenarios change Windows for real (network, services, registry, power settings), so they run only in Windows Sandbox, or in a virtual machine an administrator marked disposable (HKLM\\SOFTWARE\\JumpBag\\Testing, DisposableMachine = 1; CI's workflow sets it on its hosted runner). Use tests/sandbox/Invoke-RoundTrips.ps1 to run them in Windows Sandbox.";
        if (!isVirtual())
            return why + " This PC isn't a virtual machine.";
        if (userName.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase) && hasSandboxService())
            return null; // Windows Sandbox: thrown away when its window closes
        if (!release.Value && isMarked())
            return null;
        return why;
    }

    /// <summary>A release zip's build (build/Publish-Release.ps1): only the Windows Sandbox path is open.</summary>
    public const bool ReleaseBuild =
#if JUMPBAG_RELEASE
        true;
#else
        false;
#endif

    private static bool IsMarkedDisposable()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(MarkerKey);
        return key?.GetValue(MarkerValue) is int marked && marked == 1;
    }

    /// <summary>Windows Sandbox and hosted runners report "Virtual Machine" (Hyper-V); other hypervisors their own name.</summary>
    private static bool IsVirtualMachine()
    {
        var notes = new List<string>();
        var system = Wmi.Query(Wmi.Cimv2, "SELECT Manufacturer, Model FROM Win32_ComputerSystem", notes, "Computer").FirstOrDefault();
        if (system is null)
            return false;
        var text = $"{Wmi.Str(system, "Manufacturer")} {Wmi.Str(system, "Model")}";
        return new[] { "Virtual Machine", "VMware", "VirtualBox", "QEMU", "KVM", "Xen", "Parallels" }.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The Container Execution Agent runs inside Windows Sandbox, not on the PC that hosts it.</summary>
    private static bool HasSandboxService()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\CExecSvc");
        return key is not null;
    }

    public static List<RoundTripResult> Run(string packsRoot, string? pack, string? onlyAction, TextWriter progress)
    {
        var catalog = ActionCatalog.Load(packsRoot);
        foreach (var problem in catalog.Problems)
            progress.WriteLine($"pack problem: {problem}");

        var scratch = Path.Combine(Path.GetTempPath(), "jumpbag-roundtrip-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(scratch, "data"));
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var engine = new TransactionEngine(catalog, journal, new EngineOptions
        {
            // A restore point per Confirm-tier action would take minutes each, and the machine is thrown away.
            CreateRestorePoint = _ => new CheckResult(false, "skipped: round trip on a disposable machine"),
        });
        var placeholders = new Dictionary<string, string>
        {
            ["{scratch}"] = Path.Combine(scratch, "data"),
            ["{profile}"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["{adapter}"] = PrimaryAdapter() ?? "Ethernet",
        };

        var results = new List<RoundTripResult>();
        foreach (var group in catalog.Actions.Where(a => pack is null || a.PackName == pack).GroupBy(a => a.PackName).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var file = RoundTripFile.Load(Path.GetDirectoryName(group.First().ActionsDirectory)!) ?? new RoundTripFile();
            foreach (var action in group.OrderBy(a => a.Id, StringComparer.Ordinal).Where(a => onlyAction is null || a.Id == onlyAction))
            {
                var manifest = action.Manifest;
                var cases = file.Cases.Where(c => c.Action == action.Id).ToList();
                RoundTripResult[] outcome;
                if (manifest.Irreversible)
                    outcome = [new(action.Id, Skipped, "irreversible: there's nothing to undo", 0)];
                else if (file.Skip.FirstOrDefault(s => s.Action == action.Id) is { } skip)
                    outcome = [new(action.Id, Skipped, skip.Reason, 0)];
                else if (cases.Count > 0)
                    outcome = [.. cases.Select(c => Case(engine, c, placeholders))];
                else if (manifest.Params.Values.Any(p => p.Required))
                    outcome = [new(action.Id, Skipped, "needs parameters and has no case in tests/roundtrip.yaml", 0)];
                else
                    outcome = [Case(engine, new RoundTripCase { Action = action.Id }, placeholders)];

                // A failed rollback sets the safety stop, which would refuse every later action. On this disposable
                // machine the action that set it is reported as failed, and the run goes on.
                if (journal.SafetyStop is { } stop)
                {
                    outcome = [.. outcome.Select(r => r.Result == Failed ? r : r with { Result = Failed, Detail = $"{r.Detail} (left a safety stop: {stop})" })];
                    journal.ClearSafetyStop();
                }

                foreach (var r in outcome)
                {
                    progress.WriteLine($"{r.Result,-15} {r.Action,-42} {r.Seconds,5:0.0}s  {r.Detail}");
                    results.Add(r);
                }
            }
        }

        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The machine is disposable; leftovers don't matter.
        }

        return results;
    }

    private static RoundTripResult Case(TransactionEngine engine, RoundTripCase c, Dictionary<string, string> placeholders)
    {
        var timer = Stopwatch.StartNew();
        var setUp = new List<JournalEntry>();
        try
        {
            foreach (var step in c.With)
            {
                var prepared = engine.Run(step.Action, Resolve(step.Params, placeholders), Approved());
                if (prepared.Outcome != Outcomes.Committed)
                    return new(c.Action, NotApplicable, $"setting up with {step.Action} didn't work ({prepared.Outcome}): {prepared.Error}", timer.Elapsed.TotalSeconds);
                setUp.Add(prepared);
            }

            var parameters = Resolve(c.Params, placeholders);
            var plan = engine.Plan(c.Action, parameters);
            if (!plan.CanRun)
                return new(c.Action, NotApplicable, string.Join(" ", plan.Problems), timer.Elapsed.TotalSeconds);

            var entry = engine.Run(c.Action, parameters, Approved());
            switch (entry.Outcome)
            {
                case Outcomes.PreconditionFailed or Outcomes.Refused:
                    return new(c.Action, NotApplicable, entry.Error ?? entry.Outcome, timer.Elapsed.TotalSeconds);
                case Outcomes.Committed:
                    var undo = engine.Undo(entry.Id, Approved());
                    return undo.Outcome == Outcomes.Undone
                        ? new(c.Action, Passed, "applied, verified, undone, and the saved state matched", timer.Elapsed.TotalSeconds)
                        : new(c.Action, Failed, $"applied, but undo ended {undo.Outcome}: {undo.Error}", timer.Elapsed.TotalSeconds);
                default:
                    return new(c.Action, Failed, $"{entry.Outcome}: {entry.Error}", timer.Elapsed.TotalSeconds);
            }
        }
        catch (Exception ex) when (ex is EngineException or InvalidOperationException)
        {
            return new(c.Action, Failed, ex.Message, timer.Elapsed.TotalSeconds);
        }
        finally
        {
            for (var i = setUp.Count - 1; i >= 0; i--)
            {
                try
                {
                    engine.Undo(setUp[i].Id, Approved());
                }
                catch (EngineException)
                {
                    // Disposable machine: a set-up step left behind doesn't matter.
                }
            }
        }
    }

    private static RunRequest Approved() => new(Approved: true, RequestedBy: "roundtrip", Reason: "round trip on a disposable machine");

    internal static Dictionary<string, string> Resolve(Dictionary<string, string> parameters, Dictionary<string, string> placeholders) =>
        parameters.ToDictionary(p => p.Key, p => placeholders.Aggregate(p.Value, (value, ph) => value.Replace(ph.Key, ph.Value, StringComparison.Ordinal)), StringComparer.Ordinal);

    /// <summary>The adapter carrying the default route: up, with a gateway, not a tunnel or loopback.</summary>
    private static string? PrimaryAdapter() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .FirstOrDefault(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))?.Name;
}
