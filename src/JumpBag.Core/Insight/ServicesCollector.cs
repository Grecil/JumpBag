using System.Diagnostics;

namespace JumpBag.Core.Insight;

public sealed record ServiceInfo(string Name, string? DisplayName, string? State, string? StartMode, string? Path, string? Company, bool IsMicrosoft);

public sealed record ServicesReport
{
    public int Total { get; init; }
    public int Running { get; init; }
    public int AutomaticStart { get; init; }
    public int NonMicrosoft { get; init; }
    public List<ServiceInfo> Services { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public static class ServicesCollector
{
    public static ServicesReport Collect(bool includeMicrosoft = false)
    {
        var notes = new List<string>();
        var companies = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        var all = Wmi.Query(Wmi.Cimv2, "SELECT Name, DisplayName, State, StartMode, PathName FROM Win32_Service", notes, "Services")
            .Select(service =>
            {
                var path = Wmi.Str(service, "PathName");
                var exe = ExecutablePath(path);
                var company = exe is null ? null : CompanyOf(exe, companies);
                return new ServiceInfo(
                    Wmi.Str(service, "Name") ?? "",
                    Wmi.Str(service, "DisplayName"),
                    Wmi.Str(service, "State"),
                    Wmi.Str(service, "StartMode"),
                    path,
                    company,
                    company?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ?? false);
            })
            .ToList();

        if (!includeMicrosoft)
            notes.Add("Only non-Microsoft services are listed. Counts cover all services.");

        return new ServicesReport
        {
            Total = all.Count,
            Running = all.Count(s => s.State == "Running"),
            AutomaticStart = all.Count(s => s.StartMode == "Auto"),
            NonMicrosoft = all.Count(s => !s.IsMicrosoft),
            Services = all
                .Where(s => includeMicrosoft || !s.IsMicrosoft)
                .OrderBy(s => s.State == "Running" ? 0 : 1)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Notes = notes,
        };
    }

    /// <summary>Extracts the executable from a service command line such as "C:\a b\x.exe" -k arg.</summary>
    internal static string? ExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var text = Environment.ExpandEnvironmentVariables(commandLine.Trim());
        if (text.StartsWith(@"\??\", StringComparison.Ordinal))
            text = text[4..];

        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : text.Split(' ')[0];
    }

    private static string? CompanyOf(string exe, Dictionary<string, string?> cache)
    {
        if (cache.TryGetValue(exe, out var cached))
            return cached;

        string? company = null;
        try
        {
            if (File.Exists(exe))
                company = FileVersionInfo.GetVersionInfo(exe).CompanyName?.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unknown publisher.
        }

        cache[exe] = company;
        return company;
    }
}
