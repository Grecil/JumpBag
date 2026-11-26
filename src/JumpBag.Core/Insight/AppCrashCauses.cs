using System.Diagnostics.Eventing.Reader;
using System.Globalization;

namespace JumpBag.Core.Insight;

/// <summary>Crashes of one app with the same faulting module and exception code, and what that combination usually means.</summary>
public sealed record AppCrashCause(string App, string Module, string ExceptionCode, int Count, DateTime Last, string Meaning);

/// <summary>
/// Why apps crash: Application Error events (ID 1000) grouped by app, faulting module and exception code.
/// Read from the event's properties, not its message, so it works in any display language.
/// </summary>
public static class AppCrashCauses
{
    public static List<AppCrashCause> Collect(int days, ICollection<string> notes)
    {
        var crashes = new List<(string App, string Module, string Code, DateTime Time)>();
        var query = new EventLogQuery("Application", PathType.LogName,
            $"*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= {(long)TimeSpan.FromDays(days).TotalMilliseconds}]]]");
        try
        {
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null && crashes.Count < 2000; record = reader.ReadEvent())
            {
                using (record)
                {
                    var p = record.Properties;
                    if (p.Count > 6 && p[0].Value is string app && p[3].Value is string module)
                        crashes.Add((app, module, Normalize(p[6].Value), record.TimeCreated ?? DateTime.MinValue));
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            notes.Add("App crash details (Application log) could not be read.");
        }

        return Group(crashes);
    }

    internal static List<AppCrashCause> Group(IEnumerable<(string App, string Module, string Code, DateTime Time)> crashes) =>
        crashes
            .GroupBy(c => (App: c.App.ToLowerInvariant(), Module: c.Module.ToLowerInvariant(), c.Code))
            .Select(g => new AppCrashCause(g.First().App, g.First().Module, g.Key.Code, g.Count(), g.Max(c => c.Time), Meaning(g.First().App, g.First().Module, g.Key.Code)))
            .OrderByDescending(c => c.Count)
            .ThenByDescending(c => c.Last)
            .Take(10)
            .ToList();

    /// <summary>Event 1000 writes the code as "c0000005" (sometimes with 0x); this always gives "0xc0000005".</summary>
    private static string Normalize(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant() ?? "";
        if (text.StartsWith("0x", StringComparison.Ordinal))
            text = text[2..];
        return "0x" + text.PadLeft(8, '0');
    }

    /// <summary>The faulting module says more than the code: a graphics driver, an overlay, a runtime, or the app itself.</summary>
    internal static string Meaning(string app, string module, string code)
    {
        var m = Path.GetFileNameWithoutExtension(module).ToLowerInvariant();
        var who =
            m.StartsWith("nvwgf2um", StringComparison.Ordinal) || m.StartsWith("nvoglv", StringComparison.Ordinal) || m.StartsWith("nvd3dum", StringComparison.Ordinal) || m.StartsWith("nvcuda", StringComparison.Ordinal) ? "the NVIDIA graphics driver: update or cleanly reinstall it (get_devices)"
            : m.StartsWith("atig6", StringComparison.Ordinal) || m.StartsWith("amdxx", StringComparison.Ordinal) || m.StartsWith("atiumd", StringComparison.Ordinal) || m.StartsWith("amdvlk", StringComparison.Ordinal) ? "the AMD graphics driver: update or cleanly reinstall it (get_devices)"
            : m.StartsWith("igd", StringComparison.Ordinal) || m.StartsWith("igc", StringComparison.Ordinal) || m.StartsWith("ig9icd", StringComparison.Ordinal) ? "the Intel graphics driver: update it (get_devices)"
            : m.StartsWith("rtsshooks", StringComparison.Ordinal) || m.Contains("overlay", StringComparison.Ordinal) || m.StartsWith("gameoverlayrenderer", StringComparison.Ordinal) || m.StartsWith("discordhook", StringComparison.Ordinal) ? "an overlay (RivaTuner, Steam, Discord or similar) injected into the app: turn the overlay off for it"
            : m is "clr" or "coreclr" or "clrjit" ? "the .NET runtime: repair or reinstall the .NET version the app needs"
            : m.StartsWith("msvcp", StringComparison.Ordinal) || m.StartsWith("vcruntime", StringComparison.Ordinal) || m == "ucrtbase" ? "the Visual C++ runtime: repair the Microsoft Visual C++ Redistributable (Settings, Apps, Installed apps)"
            : m is "ntdll" or "kernelbase" or "kernel32" ? null // Windows' own core: the code tells more
            : string.Equals(Path.GetFileNameWithoutExtension(app), m, StringComparison.OrdinalIgnoreCase) ? "the app's own code: update or reinstall it, or report it to its maker"
            : $"{module}, a part the app loads: if it belongs to another program (antivirus, overlay, plug-in), that program is the likely cause";

        var what = code switch
        {
            "0xc0000005" => "an access violation (it used memory it didn't own)",
            "0xc0000409" => "a stack buffer overrun or a deliberate fail-fast exit",
            "0xc0000374" => "heap corruption",
            "0xe0434352" => "an unhandled .NET exception (the .NET Runtime event next to it, ID 1026, names it)",
            "0xe06d7363" => "an unhandled C++ exception",
            "0xc0000417" => "an invalid argument passed to the C runtime",
            "0x80000003" => "a breakpoint, usually a deliberate abort",
            "0xc00000fd" => "a stack overflow",
            "0xc000041d" => "an exception inside a Windows callback",
            "0xc0000142" or "0xc0000135" => "a DLL that failed to load or is missing",
            _ => $"exception {code}",
        };

        return who is null
            ? $"Crashes with {what} reported in Windows' core ({module}); the cause is usually the app or something it loaded, not Windows. Update or reinstall the app."
            : $"Crashes with {what} in {who}.";
    }
}
