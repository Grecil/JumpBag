using System.Management;
using System.Text.RegularExpressions;

namespace JumpBag.Core.Insight;

public sealed record CimQueryResult
{
    public string? Error { get; init; }
    public string Namespace { get; init; } = "";
    public List<Dictionary<string, object?>> Rows { get; init; } = [];

    /// <summary>Properties left out: hardware addresses, serial numbers, Wi-Fi names, command lines and the like.</summary>
    public List<string> HiddenProperties { get; init; } = [];

    public bool Truncated { get; init; }
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Runs one WQL SELECT for the long tail no focused tool covers. WQL SELECT only reads (it can't call methods),
/// and on top of that: only allowlisted namespaces, a row, column and text cap, a timeout, properties that
/// identify hardware or people left out, and masking by the JSON layer like every other tool.
/// </summary>
public static partial class CimQuery
{
    public const int MaxRows = 200;
    private const int DefaultRows = 50;
    private const int MaxColumns = 30;
    private const int MaxText = 300;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Namespaces that describe the PC. Not root\subscription (event consumers), root\directory (LDAP) or root\default.</summary>
    internal static readonly string[] Namespaces =
    [
        @"root\cimv2",
        @"root\StandardCimv2",
        @"root\wmi",
        @"root\SecurityCenter2",
        @"root\Microsoft\Windows\Storage",
        @"root\Microsoft\Windows\Defender",
        @"root\Microsoft\Windows\DeviceGuard",
        @"root\cimv2\power",
        @"root\cimv2\Security\MicrosoftVolumeEncryption",
        @"root\cimv2\Security\MicrosoftTpm",
        @"root\Microsoft\Windows\WindowsUpdate",
    ];

    /// <summary>Classes whose values are secrets as often as not.</summary>
    private static readonly HashSet<string> RefusedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Win32_Environment", // environment variables hold tokens and passwords
        "MSFT_NetWlanProfile",
    };

    /// <summary>
    /// Properties hidden for one class only, where an ordinary name holds what is never collected. Checked against
    /// each row's own class, so querying a superclass doesn't get past it.
    /// </summary>
    private static readonly Dictionary<string, string[]> ClassHidden = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MSFT_NetConnectionProfile"] = ["Name"], // the network's name: for Wi-Fi, its SSID
    };

    /// <summary>Whether a property of a row of this class is never returned.</summary>
    internal static bool Hidden(string className, string property) =>
        Hidden(property) || (ClassHidden.TryGetValue(className, out var names) && names.Contains(property, StringComparer.OrdinalIgnoreCase));

    public static CimQueryResult Run(string wql, string? ns = null, int max = DefaultRows)
    {
        var space = Namespaces.FirstOrDefault(n => n.Equals((ns ?? @"root\cimv2").Trim().Replace('/', '\\'), StringComparison.OrdinalIgnoreCase));
        if (space is null)
            return new CimQueryResult { Error = $"Namespace '{ns}' isn't allowed. Allowed: {string.Join(", ", Namespaces)}." };
        if (Check(wql) is { } problem)
            return new CimQueryResult { Error = problem, Namespace = space };
        if (FiltersOnClassHidden(wql, space) is { } hiddenFilter)
            return new CimQueryResult { Error = hiddenFilter, Namespace = space };

        max = Math.Clamp(max, 1, MaxRows);
        var notes = new List<string>();
        var rows = new List<Dictionary<string, object?>>();
        var hidden = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;
        var filtered = WhereNames(wql);
        string? refused = null;

        var work = Task.Run(() =>
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(space), new ObjectQuery(wql),
                new System.Management.EnumerationOptions { Timeout = Timeout, ReturnImmediately = true, Rewindable = false });
            foreach (ManagementBaseObject item in searcher.Get())
            {
                using (item)
                {
                    // A row's own class decides, so a superclass query can't reach a refused class or a hidden property.
                    var className = item.ClassPath?.ClassName ?? "";
                    if (RefusedClasses.Contains(className))
                    {
                        hidden.Add($"{className} (refused class)");
                        continue;
                    }

                    if (ClassHidden.TryGetValue(className, out var classHidden) && classHidden.Any(filtered.Contains))
                    {
                        // A row coming back would confirm a guessed value of a hidden property.
                        refused = $"The query filters on a property of {className} that is never returned, so it isn't run.";
                        break;
                    }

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
                        if (Hidden(className, property.Name))
                        {
                            hidden.Add(property.Name);
                            continue;
                        }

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
                ? "Access denied: this namespace or class needs administrator rights."
                : $"The query failed: {inner.Message.Trim()}";
            return new CimQueryResult { Error = text, Namespace = space };
        }

        if (refused is not null)
            return new CimQueryResult { Error = refused, Namespace = space };
        if (truncated)
            notes.Add($"Capped at {max} rows and {MaxColumns} properties per row; select fewer properties or add a WHERE clause.");
        return new CimQueryResult { Namespace = space, Rows = rows, HiddenProperties = [.. hidden], Truncated = truncated, Notes = notes };
    }

    /// <summary>Why the query isn't allowed, or null: one SELECT, from a class that isn't refused.</summary>
    internal static string? Check(string wql)
    {
        var text = wql.Trim();
        if (!SelectQuery().IsMatch(text))
            return "Only a WQL SELECT query is allowed, such as: SELECT Name, State FROM Win32_Service WHERE StartMode = 'Disabled'.";
        if (text.Contains(';', StringComparison.Ordinal))
            return "One query at a time (no ';').";
        if (FromClass().Match(text) is { Success: true } from && RefusedClasses.Contains(from.Groups[1].Value))
            return $"{from.Groups[1].Value} isn't read: its values are often secrets.";
        // Event queries wait for something to happen instead of reading what is there.
        if (EventQuery().IsMatch(text) || FromClass().Match(text) is { Success: true } cls && IsEventClass(cls.Groups[1].Value))
            return "Event queries aren't allowed: query_cim reads what is there now. For past events, use query_event_log.";
        // Filtering on a property that is never returned would still tell whether a guess is right.
        if (WhereNames(text).FirstOrDefault(Hidden) is { } secret)
            return $"The query filters on {secret}, which is never returned, so it isn't run.";
        return null;
    }

    /// <summary>
    /// Why the query isn't run, or null: it filters on a property hidden for one class, and its FROM class is that
    /// class or one of its ancestors (whose results include it). Decided before running, since refusing only when
    /// a matching row came back would itself confirm a guess. When the ancestry can't be read, any such filter in
    /// that class's namespace is refused.
    /// </summary>
    internal static string? FiltersOnClassHidden(string wql, string space, Func<string, string, IReadOnlyList<string>?>? derivation = null)
    {
        derivation ??= Derivation;
        var filtered = WhereNames(wql);
        if (filtered.Count == 0 || FromClass().Match(wql) is not { Success: true } from)
            return null;
        var fromClass = from.Groups[1].Value;
        foreach (var (cls, names) in ClassHidden)
        {
            if (!names.Any(filtered.Contains) || !space.Equals(ClassNamespace, StringComparison.OrdinalIgnoreCase))
                continue;
            var ancestors = derivation(space, cls);
            if (ancestors is null || fromClass.Equals(cls, StringComparison.OrdinalIgnoreCase) || ancestors.Contains(fromClass, StringComparer.OrdinalIgnoreCase))
                return $"The query filters on {string.Join(", ", names)}, which {cls} never returns, so it isn't run.";
        }

        return null;
    }

    /// <summary>Where the classes with class-hidden properties live.</summary>
    private const string ClassNamespace = @"root\StandardCimv2";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<string>?> Derivations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The class's ancestors, nearest first; null when they can't be read.</summary>
    private static IReadOnlyList<string>? Derivation(string space, string cls) => Derivations.GetOrAdd($"{space}:{cls}", _ =>
    {
        try
        {
            using var mc = new ManagementClass(new ManagementScope(space), new ManagementPath(cls), null);
            mc.Get();
            return mc.Derivation.Cast<string>().ToList();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    });

    /// <summary>The identifiers in the query's WHERE clause, outside quoted strings.</summary>
    internal static HashSet<string> WhereNames(string wql)
    {
        var where = Regex.Match(wql, @"\bWHERE\b(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!where.Success)
            return new(StringComparer.OrdinalIgnoreCase);
        var unquoted = Regex.Replace(where.Groups[1].Value, @"'(?:[^'\\]|\\.)*'|""(?:[^""\\]|\\.)*""", " ");
        return Regex.Matches(unquoted, @"[A-Za-z_][A-Za-z0-9_]*").Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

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

    /// <summary>Properties that identify a device or a person, or hold secrets, are never returned.</summary>
    internal static bool Hidden(string property) => JumpBag.Core.Safety.NeverCollect.IsHiddenName(property);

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
        string[] list => list.Take(20).Select(x => Value(x)).ToArray(),
        byte[] bytes => $"(binary, {bytes.Length} bytes)",
        Array array => $"({array.Length} items)",
        DateTime or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
        _ => value.ToString(),
    };
}
