using JumpBag.Core.Network;

namespace JumpBag.Engine;

/// <summary>
/// The offline network fixer behind 'jumpbag network fix': the network diagnosis ladder as a doctor's checks,
/// with the network pack's fixes. It needs no internet and no model, so it works exactly when the coding
/// agent can't be reached.
/// </summary>
public sealed class NetworkDoctor
{
    public const int MaxFixes = Doctor.MaxFixes;

    private readonly Doctor doctor;

    public NetworkDoctor(Func<NetworkDiagnosis> diagnose, Func<SuggestedFix, ActionPlan> plan, Func<SuggestedFix, JournalEntry> run, TextReader input, TextWriter output)
        : this(diagnose, plan, fix => Doctor.FromEntry(run(fix)), input, output)
    {
    }

    public NetworkDoctor(Func<NetworkDiagnosis> diagnose, Func<SuggestedFix, ActionPlan> plan, Func<SuggestedFix, FixOutcome> run, TextReader input, TextWriter output, Func<IReadOnlyList<string>, FixOutcome>? putBack = null) =>
        doctor = new Doctor(
            "Checking the network. This works offline; nothing changes without your OK.",
            "Working. Changes that could cut the connection wait a few seconds and check the network before they're kept.",
            () => Report(diagnose()),
            plan,
            run,
            input,
            output)
        {
            PutBack = putBack,
        };

    /// <summary>0 when the network works at the end, 1 otherwise.</summary>
    public int Run() => doctor.Run();

    public static DoctorReport Report(NetworkDiagnosis diagnosis) => new(
        [.. diagnosis.Layers.Select(l => new DoctorCheck(LayerName(l.Layer), l.Status, l.Findings))],
        diagnosis.Summary,
        diagnosis.FirstBrokenLayer is not null,
        diagnosis.Fixes);

    /// <summary>The ladder as plain text: one line per layer, with findings for anything not ok.</summary>
    public static void WriteReport(NetworkDiagnosis diagnosis, TextWriter output) => Doctor.WriteReport(Report(diagnosis), output);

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
