using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Peripherals;

public sealed record CameraDevice(string Name, string State, string? Problem, bool Infrared);

public sealed record CameraReport
{
    public List<CameraDevice> Cameras { get; init; } = [];

    /// <summary>"allowed", "off for the PC", "off for this user", or "turned off by a policy".</summary>
    public string Access { get; init; } = "";

    /// <summary>"Let desktop apps access your camera".</summary>
    public bool DesktopAppsAllowed { get; init; }

    public List<string> InUseBy { get; init; } = [];

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Cameras and why an app can't use one: the device and its driver state, the privacy switches (all apps,
/// desktop apps), a policy turning cameras off, and which app holds the camera now. Read-only.
/// </summary>
public static class CameraCollector
{
    public static CameraReport Collect()
    {
        var notes = new List<string>();
        var cameras = Wmi.Query(Wmi.Cimv2, "SELECT Name, ConfigManagerErrorCode, Status, PNPClass, Present FROM Win32_PnPEntity WHERE PNPClass = 'Camera' OR PNPClass = 'Image'", notes, "Cameras")
            .Where(d => d["Present"] is not false)
            .Select(d =>
            {
                var name = Wmi.Str(d, "Name") ?? "Camera";
                var code = d["ConfigManagerErrorCode"] is { } c ? Convert.ToInt32(c, System.Globalization.CultureInfo.InvariantCulture) : 0;
                return new CameraDevice(name, State(code), code is 0 or 22 ? null : $"device error {code}", IsInfrared(name));
            })
            .Where(c => !IsScanner(c.Name))
            .OrderBy(c => c.Infrared)
            .ToList();

        var report = new CameraReport
        {
            Cameras = cameras,
            Access = PolicyOff() ? "turned off by a policy" : CapabilityConsent.Access("webcam"),
            DesktopAppsAllowed = CapabilityConsent.DesktopAppsAllowed("webcam"),
            InUseBy = CapabilityConsent.InUseBy("webcam"),
            Notes = notes,
        };
        return report with { Problems = Problems(report), Findings = Findings(report) };
    }

    private static string State(int code) => code switch
    {
        0 => "working",
        22 => "disabled",
        _ => "problem",
    };

    /// <summary>Windows Hello face cameras show up as a second, infrared camera; apps can't use them for video.</summary>
    private static bool IsInfrared(string name) =>
        name.Contains(" IR ", StringComparison.OrdinalIgnoreCase) || name.EndsWith(" IR", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Infrared", StringComparison.OrdinalIgnoreCase) || name.Contains("Hello", StringComparison.OrdinalIgnoreCase);

    /// <summary>Scanners share the Image class with older webcams.</summary>
    private static bool IsScanner(string name) =>
        name.Contains("scan", StringComparison.OrdinalIgnoreCase) || name.Contains("WIA", StringComparison.Ordinal);

    /// <summary>Group Policy "Allow Use of Camera" set to disabled.</summary>
    private static bool PolicyOff()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Camera");
        return key?.GetValue("AllowCamera") is int allow && allow == 0;
    }

    internal static List<string> Problems(CameraReport r)
    {
        var problems = new List<string>();
        var video = r.Cameras.Where(c => !c.Infrared).ToList();
        foreach (var c in video.Where(c => c.State == "disabled"))
            problems.Add($"{c.Name} is disabled in Device Manager, so no app can use it. Enable it there (right-click, Enable device).");
        foreach (var c in video.Where(c => c.State == "problem"))
            problems.Add($"{c.Name} has a driver problem ({c.Problem}). get_devices explains the code and the drivers available.");
        return problems;
    }

    internal static List<string> Findings(CameraReport r)
    {
        var findings = new List<string>();
        var video = r.Cameras.Where(c => !c.Infrared).ToList();
        if (video.Count == 0)
        {
            findings.Add("Windows sees no camera. On a laptop, check for a privacy shutter or a camera key (often F8 or F10, a camera icon), and the camera switch in the BIOS; an external camera may need another USB port.");
        }

        if (r.Access == "turned off by a policy")
            findings.Add("A policy turns cameras off on this PC (\"Allow Use of Camera\"), set by an organisation or a privacy tool. Settings can't turn it back on while the policy is set.");
        else if (r.Access != "allowed")
            findings.Add($"Camera access is {r.Access} in privacy settings, so no app can use the camera. Settings, Privacy & security, Camera turns it back on.");
        else if (!r.DesktopAppsAllowed)
            findings.Add("\"Let desktop apps access your camera\" is off, so desktop programs (Zoom, Discord, browsers, classic Teams) see no camera while the Camera app still works. Settings, Privacy & security, Camera turns it back on.");

        if (r.InUseBy.Count > 0)
            findings.Add($"In use right now by: {string.Join(", ", r.InUseBy)}. Most webcams serve one app at a time, so others report the camera as busy (0xA00F4243). Close that app first.");
        return findings;
    }
}
