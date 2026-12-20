using JumpBag.Core.Devices;
using JumpBag.Core.Insight;
using JumpBag.Core.Network;

namespace JumpBag.Engine;

/// <summary>
/// What 'jumpbag repair fix' and 'jumpbag drivers fix' check and offer, as pure functions of the read-only
/// reports, so the same steps run with or without the model.
/// </summary>
public static class Doctors
{
    public const string RepairIntro = "Checking Windows for damage and update problems. This works without the model; nothing changes without your OK.";
    public const string RepairWorking = "Working. DISM and SFC can take 10 to 30 minutes; let them finish.";
    public const string DriversIntro = "Checking devices and their drivers. This works offline; nothing changes without your OK.";
    public const string DriversWorking = "Working. The device may blink off and on while its driver changes.";

    /// <summary>Update download and cache errors that a reset of the Windows Update cache fixes.</summary>
    private static readonly HashSet<string> CacheCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "0x80070002", "0x80070003", "0x8007000D", "0x8024200D", "0x80246007",
    };

    /// <summary>
    /// In order: a pending restart (everything else waits for it), the component store (DISM), system files
    /// (SFC, which repairs from the store), then Windows Update. Only the first problem's fixes are offered:
    /// each repair changes what the next check sees.
    /// </summary>
    public static DoctorReport Repair(RepairReport r)
    {
        var checks = new List<DoctorCheck>();
        List<SuggestedFix> fixes = [];
        string? advice = null;
        var broken = false;

        void Check(string name, string status, string? finding = null, List<SuggestedFix>? offered = null, string? noFix = null)
        {
            checks.Add(new DoctorCheck(name, status, finding is null ? [] : [finding]));
            if (status != "failed" || broken)
                return;
            broken = true;
            fixes = offered ?? [];
            advice = noFix;
        }

        Check("Pending restart", r.RestartPending ? "failed" : "ok",
            r.RestartPending ? $"A restart is pending ({string.Join("; ", r.RestartReasons)})." : null,
            noFix: "Restart Windows first, then run 'jumpbag repair fix' again: repairs and updates wait for it.");

        switch (r.ComponentStore)
        {
            case "repairable":
                Check("Component store", "failed", "The store Windows repairs itself from is damaged but repairable.",
                    [new SuggestedFix("repair.dism-restorehealth", [], "Repair the component store with DISM (needs the internet: good copies come from Windows Update).")]);
                break;
            case "not repairable":
                Check("Component store", "failed", "The component store is damaged beyond DISM's repair.",
                    noFix: "An in-place upgrade (reinstalling Windows while keeping files and apps) is the fix: run the Windows 11 setup from Microsoft's download page and choose to keep everything.");
                break;
            case null:
                checks.Add(new DoctorCheck("Component store", "skipped", ["Needs administrator rights to check."]));
                break;
            default:
                Check("Component store", "ok");
                break;
        }

        if (r.SystemFiles is { UnrepairableFiles: > 0 } files)
        {
            Check("System files", "failed", $"SFC found {files.UnrepairableFiles} system file(s) it couldn't repair.",
                [new SuggestedFix("repair.sfc", [], "Check and repair system files with SFC (from the component store).")]);
        }
        else
        {
            Check("System files", r.SystemFiles is null ? "skipped" : "ok");
        }

        var disabled = r.UpdateServices.Where(s => s.Value.Contains("start Disabled", StringComparison.OrdinalIgnoreCase)).Select(s => s.Key).ToList();
        var cacheFailures = r.UpdateFailures.Where(f => CacheCodes.Contains(f.Code)).ToList();
        if (disabled.Count > 0)
        {
            // Turning a service back on to Windows' own start type isn't a hazard; "debloat" tools disable these.
            Check("Windows Update", "failed", $"Update service(s) disabled: {string.Join(", ", disabled)}.",
                [.. disabled.Select(name => new SuggestedFix("services.start-type.set",
                    new Dictionary<string, string> { ["name"] = name, ["start_type"] = JumpBag.Core.Insight.RepairCollector.UpdateServiceDefaults.GetValueOrDefault(name, "Manual") },
                    $"Turn {name} back on with Windows' own start type (undoable)."))]);
        }
        else if (cacheFailures.Count > 0)
        {
            Check("Windows Update", "failed", $"{cacheFailures.Count} update(s) failed with download or cache errors ({string.Join(", ", cacheFailures.Select(f => f.Code).Distinct())}).",
                [new SuggestedFix("repair.wu-cache.reset", [], "Set the Windows Update download cache aside and start with an empty one (undoable).")]);
        }
        else
        {
            Check("Windows Update", r.UpdateFailures.Count > 0 ? "warning" : "ok",
                r.UpdateFailures.Count > 0 ? $"{r.UpdateFailures.Count} update(s) failed recently ({string.Join(", ", r.UpdateFailures.Select(f => f.Code).Distinct().Take(4))}); see 'jumpbag repair-status' for what each code means." : null);
        }

        if (r.Recovery is { } recovery && BootPartitions.Findings(recovery) is { Count: > 0 } recoveryFindings)
            checks.Add(new DoctorCheck("Recovery environment", "warning", recoveryFindings));

        return new DoctorReport(checks, broken ? $"Problem: {checks.First(c => c.Status == "failed").Name.ToLowerInvariant()}." : "Windows looks healthy: nothing to repair.", broken, fixes, advice);
    }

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
