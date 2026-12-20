using System.Management;
using System.Text.RegularExpressions;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>
/// A WMI query that names one property its class doesn't have fails as a whole, and a report then only
/// says "not available on this PC". So every <c>Wmi.Query</c> in the source is checked against this PC's classes.
/// </summary>
public sealed partial class WmiQueryTests
{
    private static readonly Dictionary<string, string> Namespaces = new(StringComparer.Ordinal)
    {
        ["Wmi.Cimv2"] = Wmi.Cimv2,
        ["Wmi.Storage"] = Wmi.Storage,
        ["Wmi.Defender"] = Wmi.Defender,
        ["Wmi.SecurityCenter"] = Wmi.SecurityCenter,
        ["Wmi.Wmi32"] = Wmi.Wmi32,
        ["Wmi.Tpm"] = Wmi.Tpm,
        ["StandardCimv2"] = @"root\StandardCimv2",
    };

    [Fact]
    public void EveryQueryNamesPropertiesItsClassHas()
    {
        var queries = Queries();
        var wrong = new List<string>();
        var known = 0;
        foreach (var sameClass in queries.GroupBy(q => (q.Namespace, q.Class)))
        {
            if (Properties(sameClass.Key.Namespace, sameClass.Key.Class) is not { } properties)
                continue;
            known++;
            wrong.AddRange(
                from query in sameClass
                from name in query.Names
                where !properties.Contains(name)
                select $"{query.File}: {query.Class} has no {name}");
        }

        Assert.Empty(wrong);

        // The search itself must not go blind: the source has more than 60 queries, and Windows always has most of the classes.
        Assert.True(queries.Count > 60, $"Only {queries.Count} queries found.");
        Assert.True(known > 20, $"Only {known} classes could be read.");
    }

    private sealed record Query(string File, string Namespace, string Class, List<string> Names);

    private static List<Query> Queries()
    {
        var source = Path.Combine(RepoRoot(), "src");
        var queries = new List<Query>();
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            var calls = QueryCall().Matches(text);
            Assert.Equal(AnyCall().Count(text), calls.Count + ComputedCall().Count(text));
            foreach (Match call in calls)
            {
                var space = call.Groups["literal"].Success ? call.Groups["literal"].Value : Namespaces[call.Groups["name"].Value];
                var names = call.Groups["select"].Value.Split(',', StringSplitOptions.TrimEntries).Where(n => n != "*")
                    .Concat(Compared().Matches(Quoted().Replace(call.Groups["where"].Value, "''")).Select(m => m.Groups[1].Value));
                queries.Add(new Query(Path.GetFileName(file), space, call.Groups["class"].Value, names.ToList()));
            }
        }

        return queries;
    }

    /// <summary>Null when this PC doesn't have the class, or doesn't show it without administrator rights.</summary>
    private static HashSet<string>? Properties(string space, string name)
    {
        try
        {
            using var definition = new ManagementClass(space, name, null);
            return definition.Properties.Cast<PropertyData>().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"Wmi\.Query\(")]
    private static partial Regex AnyCall();

    /// <summary>The Defender exclusions build their list of properties from an array, and have their own tests.</summary>
    [GeneratedRegex(@"Wmi\.Query\([^;]*?""SELECT "" \+")]
    private static partial Regex ComputedCall();

    [GeneratedRegex(@"Wmi\.Query\(\s*(?:@""(?<literal>[^""]+)""|(?<name>[\w.]+)),\s*\$?""SELECT (?<select>[\w, ]+|\*) FROM (?<class>\w+)(?: WHERE (?<where>[^""]*))?""")]
    private static partial Regex QueryCall();

    [GeneratedRegex(@"'[^']*'")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\b([A-Za-z]\w*)\s*(?:=|<|>|!=|LIKE\b|IS\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Compared();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
