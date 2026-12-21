using JumpBag.Core.Devices;
using JumpBag.Core.Network;

namespace JumpBag.Engine;

/// <summary>
/// What 'jumpbag drivers fix' checks and offers, as a pure function of the read-only devices report,
/// so the same steps run with or without the model.
/// </summary>
public static class Doctors
{
    public const string DriversIntro = "Checking devices and their drivers. This works offline; nothing changes without your OK.";
    public const string DriversWorking = "Working. The device may blink off and on while its driver changes.";

    /// <summary>
    /// Devices with a problem code: roll back to the previous driver when the store still holds one (the
    /// display and network variants revert on their own if the screen or network is lost); otherwise advice.
    /// </summary>
    public static DoctorReport Drivers(DevicesReport r)
    {
        if (r.ProblemDevices.Count == 0)
            return new DoctorReport([new DoctorCheck("Devices", "ok", [])], $"All {r.DevicesChecked} devices are working.", false, []);

        var findings = r.ProblemDevices.Select(d => $"{d.Name}: {d.Problem ?? $"problem code {d.ProblemCode}"}").ToList();
        var fixes = r.ProblemDevices
            .Where(d => d.FallbackIfRemoved is not null && d.Installed is not null && d.ProblemCode is not (22 or 28)
                && DevicesCollector.IsOlder(d.FallbackIfRemoved, d.Installed))
            .Select(d => new SuggestedFix(
                d.Class switch { "Display" => "drivers.rollback-display", "Net" => "drivers.rollback-network", _ => "drivers.rollback" },
                new() { ["device"] = d.Name },
                $"Roll {d.Name} back from {DriverPackageText.Describe(d.Installed!)} to {DriverPackageText.Describe(d.FallbackIfRemoved!)} (undoable)."))
            .ToList();

        var advice = new List<string>();
        foreach (var d in r.ProblemDevices.Where(d => d.ProblemCode == 22))
            advice.Add($"{d.Name} is disabled: enable it in Device Manager (right-click, Enable device).");
        foreach (var d in r.ProblemDevices.Where(d => d.ProblemCode == 28))
            advice.Add($"{d.Name} has no driver: get one from the PC or device maker's support page, or Windows Update's optional updates.");
        foreach (var d in r.ProblemDevices.Where(d => d.ProblemCode is not (22 or 28) && d.FallbackIfRemoved is { } newer && d.Installed is not null
                     && DevicesCollector.IsOlder(d.Installed, newer)))
            advice.Add($"{d.Name} uses an older driver than one already on this PC: the newer driver ({DriverPackageText.Describe(d.FallbackIfRemoved!)}) is what a rollback would install. {(d.NewerInStore is null ? "Windows doesn't switch to it by itself. To try it, pick" : "If it arrived since the last restart, restart first. Otherwise pick")} it in Device Manager (Update driver, Browse my computer, Let me pick).");
        foreach (var d in r.ProblemDevices.Where(d => d.ProblemCode is not (22 or 28)
                     && (d.FallbackIfRemoved is not { } other || d.Installed is not null && !DevicesCollector.IsOlder(other, d.Installed) && !DevicesCollector.IsOlder(d.Installed, other))))
            advice.Add($"{d.Name} has no earlier driver to go back to: reinstall its driver from the maker, or remove the device in Device Manager and restart so Windows sets it up again.");

        return new DoctorReport(
            [new DoctorCheck("Devices", "failed", findings)],
            $"{r.ProblemDevices.Count} device(s) with a problem.",
            true,
            fixes,
            advice.Count > 0 ? string.Join(Environment.NewLine, advice) : null);
    }
}
