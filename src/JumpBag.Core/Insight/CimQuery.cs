using System.Management;
using System.Text.RegularExpressions;

namespace JumpBag.Core.Insight;

public sealed record CimQueryResult
{
    public string? Error { get; init; }
    public string Namespace { get; init; } = "";
    public List<Dictionary<string, object?>> Rows { get; init; } = [];
    public bool Truncated { get; init; }
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Runs one WQL SELECT in any namespace for the long tail no focused tool covers. WQL SELECT only reads (it can't
/// call methods). Every class and property comes back as it is; only the output's size and the time are capped.
/// </summary>
public static partial class CimQuery
{
    public const int MaxRows = 5000;
    private const int DefaultRows = 50;
    private const int MaxColumns = 100;
    private const int MaxText = 2000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static CimQueryResult Run(string wql, string? ns = null, int max = DefaultRows)
    {
        var space = (ns ?? @"root\cimv2").Trim().Replace('/', '\\');
        if (space.Length == 0)
            space = @"root\cimv2";
        if (Check(wql) is { } problem)
            return new CimQueryResult { Error = problem, Namespace = space };

        max = Math.Clamp(max, 1, MaxRows);
        var notes = new List<string>();
        if (Caution(wql) is { } caution)
            notes.Add(caution);
        var rows = new List<Dictionary<string, object?>>();
        var truncated = false;

        var work = Task.Run(() =>
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(space), new ObjectQuery(wql),
                new System.Management.EnumerationOptions { Timeout = Timeout, ReturnImmediately = true, Rewindable = false });
            foreach (ManagementBaseObject item in searcher.Get())
            {
                using (item)
                {
                    if (rows.Count >= max)
                    {
                        truncated = true;
                        break;
                    }

                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var property in item.Properties)
                    {
                        if (property.Name.StartsWith("__", StringComparison.Ordinal))
                            continue;
                        if (row.Count >= MaxColumns)
                        {
                            truncated = true;
                            break;
                        }

                        row[property.Name] = property.Type == CimType.DateTime && property.Value is string dmtf && dmtf.Length >= 14
                            ? Date(dmtf)
                            : Value(property.Value);
                    }

                    rows.Add(row);
                }
            }
        });

        try
        {
            if (!work.Wait(Timeout + TimeSpan.FromSeconds(5)))
                return new CimQueryResult { Error = $"The query didn't finish within {Timeout.TotalSeconds:0} seconds.", Namespace = space };
        }
        catch (AggregateException ex) when (ex.InnerException is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            var inner = ex.InnerException!;
            var text = inner is ManagementException m && m.ErrorCode == ManagementStatus.AccessDenied
                ? "Access denied: this namespace or class needs administrator rights. Run elevated."
                : $"The query failed: {inner.Message.Trim()}";
            return new CimQueryResult { Error = text, Namespace = space };
        }

        if (truncated)
            notes.Add($"Capped at {max} rows and {MaxColumns} properties per row; raise max (up to {MaxRows}), select fewer properties or add a WHERE clause.");
        return new CimQueryResult { Namespace = space, Rows = rows, Truncated = truncated, Notes = notes };
    }

    /// <summary>Why the query isn't run, or null: one SELECT that reads what is there now.</summary>
    internal static string? Check(string wql)
    {
        var text = wql.Trim();
        if (!SelectQuery().IsMatch(text))
            return "Only a WQL SELECT query is allowed, such as: SELECT Name, State FROM Win32_Service WHERE StartMode = 'Disabled'. To change something, use an action or exec.";
        if (text.Contains(';', StringComparison.Ordinal))
            return "One query at a time (no ';').";
        // Event queries wait for something to happen instead of reading what is there.
        if (EventQuery().IsMatch(text) || FromClass().Match(text) is { Success: true } cls && IsEventClass(cls.Groups[1].Value))
            return "Event queries aren't run: query_cim reads what is there now. For past events, use query_event_log.";
        return null;
    }

    /// <summary>What to know about a query that does more than read, or null.</summary>
    internal static string? Caution(string wql) =>
        FromClass().Match(wql) is { Success: true } cls && cls.Groups[1].Value.Equals("Win32_Product", StringComparison.OrdinalIgnoreCase)
            ? "Reading Win32_Product makes Windows Installer check every installed program, and repair those it finds incomplete (MsiInstaller events 1035 in the Application log). Use get_installed_apps, or the registry's Uninstall keys: they list more programs, and reading them changes nothing."
            : null;

    [GeneratedRegex(@"^SELECT\s+.+\s+FROM\s+\w+", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SelectQuery();

    [GeneratedRegex(@"\bFROM\s+(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex FromClass();

    [GeneratedRegex(@"\b(WITHIN|HAVING)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EventQuery();

    private static bool IsEventClass(string name) =>
        name.StartsWith("__", StringComparison.Ordinal)
        || name.EndsWith("Event", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("Trace", StringComparison.OrdinalIgnoreCase);

    private static object? Date(string dmtf)
    {
        try
        {
            return ManagementDateTimeConverter.ToDateTime(dmtf);
        }
        catch (ArgumentOutOfRangeException)
        {
            return dmtf;
        }
    }

    private static object? Value(object? value) => value switch
    {
        null => null,
        string s => RegistryQuery.Text(s, MaxText),
        byte[] bytes => RegistryQuery.Hex(bytes),
        string[] list => list.Take(100).Select(x => Value(x)).ToArray(),
        Array array => array.Cast<object?>().Take(100).Select(Value).ToArray(),
        DateTime or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or char => value,
        _ => value.ToString(),
    };
}
