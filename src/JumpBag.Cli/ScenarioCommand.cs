using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JumpBag.Core;
using YamlDotNet.Serialization;

/// <summary>One broken-PC scenario: a fault to plant, the command whose findings should explain it, and what they must say.</summary>
internal sealed class Scenario
{
    public string Id { get; set; } = "";
    public string Area { get; set; } = "";
    public string Question { get; set; } = "";
    public string Plant { get; set; } = "";
    public string Cleanup { get; set; } = "";
    public List<string> Check { get; set; } = [];
    public ScenarioExpectation Expect { get; set; } = new();
}

internal sealed class ScenarioExpectation
{
    /// <summary>A regular expression one finding must match, ignoring case.</summary>
    public string Finding { get; set; } = "";

    /// <summary>An action id (or id prefix) that matching finding, or one of the network diagnosis's fixes, must name.</summary>
    public string? Action { get; set; }
}

internal sealed record ScenarioResult(string Id, string Area, string Result, string Detail, double Seconds)
{
    /// <summary>With --checkup: where the expected finding ranked in the checkup (1 = first), causes included.</summary>
    public int? Rank { get; init; }
}

/// <summary>
/// jumpbag scenario run: plants each fault for real, runs the read-only command a person's question leads to,
/// and checks its findings name the cause and the fix. It changes Windows, so like round trips it runs only on a
/// disposable virtual machine.
/// </summary>
internal static class ScenarioCommand
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Error = "error";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            stderr.WriteLine("Usage: jumpbag scenario run <scenarios.yaml> [--only <id>] [--out <file>] [--checkup]");
            return 2;
        }

        string? only = null, outFile = null;
        var checkup = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--only" when i + 1 < args.Length: only = args[++i]; break;
                case "--out" when i + 1 < args.Length: outFile = args[++i]; break;
                case "--checkup": checkup = true; break;
                default:
                    stderr.WriteLine($"Unknown option: {args[i]}");
                    return 2;
            }
        }

        if (JumpBag.Engine.RoundTrip.WhyNotDisposable() is { } why)
        {
            stderr.WriteLine(why.Replace("Round trips", "Scenarios", StringComparison.Ordinal));
            return 1;
        }

        var scenarios = Load(args[0]).Where(s => only is null || s.Id == only).ToList();
        var results = new List<ScenarioResult>();

        // Checkup mode ranks each planted fault among the findings a clean machine doesn't already have.
        HashSet<string> baseline = [];
        if (checkup)
        {
            var clean = new StringWriter();
            Cli.Run(["checkup"], clean, new StringWriter());
            baseline = [.. Findings(clean.ToString()).Findings];
            stdout.WriteLine($"Baseline: the clean machine's checkup has {baseline.Count} finding(s); ranks count only new ones.");
        }
        foreach (var scenario in scenarios)
        {
            var result = RunOne(scenario, checkup, baseline);
            results.Add(result);
            stdout.WriteLine($"{result.Result,-8} {result.Id,-32} {result.Seconds,5:0.0}s  {result.Detail}");
            stdout.Flush();
        }

        var passed = results.Count(r => r.Result == Passed);
        stdout.WriteLine();
        stdout.WriteLine($"{passed} of {results.Count} scenarios passed{(checkup ? " through jumpbag checkup" : "")}.");
        if (checkup && results.Where(r => r.Rank is not null).ToList() is { Count: > 0 } ranked)
            stdout.WriteLine($"The expected finding ranked first in {ranked.Count(r => r.Rank == 1)}, in the top 3 in {ranked.Count(r => r.Rank <= 3)}, and in the top 5 in {ranked.Count(r => r.Rank <= 5)} of {ranked.Count}.");
        if (outFile is not null)
            File.WriteAllText(outFile, JsonSerializer.Serialize(new { passed, total = results.Count, results }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return passed == results.Count ? 0 : 1;
    }

    internal static List<Scenario> Load(string file) =>
        new DeserializerBuilder().WithNamingConvention(YamlDotNet.Serialization.NamingConventions.CamelCaseNamingConvention.Instance).Build()
            .Deserialize<List<Scenario>>(File.ReadAllText(file)) ?? [];

    private static ScenarioResult RunOne(Scenario scenario, bool checkup, HashSet<string> baseline)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            if (PowerShell(scenario.Plant) is { } plantError)
                return new(scenario.Id, scenario.Area, Error, $"planting the fault failed: {plantError}", clock.Elapsed.TotalSeconds);

            var output = new StringWriter();
            var errors = new StringWriter();
            Cli.Run(checkup ? ["checkup"] : [.. scenario.Check], output, errors);
            var (findings, fixes) = Findings(output.ToString());
            var (result, detail) = Judge(scenario.Expect, findings, fixes);
            int? rank = null;
            if (checkup && result == Passed)
            {
                var pattern = new Regex(scenario.Expect.Finding, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                var fresh = findings.Where(f => !baseline.Contains(f)).ToList();
                rank = fresh.FindIndex(f => pattern.IsMatch(f)) + 1;
                detail = rank > 0 ? $"#{rank} of {fresh.Count} new: {detail}" : $"(also on the clean machine) {detail}";
                if (rank == 0)
                    rank = null;
            }
            else if (checkup && JsonNode.Parse(output.ToString())?["notChecked"] is JsonArray skipped)
            {
                detail += $" | not checked: {string.Join("; ", skipped.Take(4).Select(s => s?.GetValue<string>()))}";
            }

            return new(scenario.Id, scenario.Area, result, detail, clock.Elapsed.TotalSeconds) { Rank = rank };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            return new(scenario.Id, scenario.Area, Error, ex.Message, clock.Elapsed.TotalSeconds);
        }
        finally
        {
            PowerShell(scenario.Cleanup);
        }
    }

    /// <summary>Passed when a finding matches and names the action (or a structured fix does); otherwise why not.</summary>
    internal static (string Result, string Detail) Judge(ScenarioExpectation expect, List<string> findings, List<string> fixes)
    {
        var pattern = new Regex(expect.Finding, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var matching = findings.Where(f => pattern.IsMatch(f)).ToList();
        if (matching.Count == 0)
        {
            var seen = findings.Count == 0 ? "no findings" : $"{findings.Count} other finding(s), first: {Short(findings[0])}";
            return (Failed, $"nothing matched /{expect.Finding}/ ({seen})");
        }

        if (expect.Action is { } action
            && !matching.Any(f => f.Contains(action, StringComparison.Ordinal))
            && !fixes.Any(f => f.Contains(action, StringComparison.Ordinal)))
        {
            return (Failed, $"found the cause but no fix: '{Short(matching[0])}' doesn't name {action}");
        }

        return (Passed, Short(matching[0]));
    }

    /// <summary>Every string under a "findings", "problems" or "explained" array, and every entry of a "fixes" array as JSON.</summary>
    internal static (List<string> Findings, List<string> Fixes) Findings(string json)
    {
        var findings = new List<string>();
        var fixes = new List<string>();
        Walk(JsonNode.Parse(json));
        return (findings, fixes);

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        if (key is "findings" or "problems" or "explained" && value is JsonArray list)
                            findings.AddRange(list.SelectMany(Strings));
                        else if (key == "fixes" && value is JsonArray fixList)
                            fixes.AddRange(fixList.Select(f => f?.ToJsonString() ?? ""));
                        Walk(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                        Walk(item);
                    break;
            }
        }

        static IEnumerable<string> Strings(JsonNode? node) => node switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) => [text],
            JsonObject obj when obj["text"] is JsonValue text && text.TryGetValue<string>(out var words) =>
                [obj["actions"] is JsonArray actions && actions.Count > 0 ? $"{words} [{string.Join(", ", actions)}]" : words],
            JsonObject obj => [obj.ToJsonString()],
            _ => [],
        };
    }

    private static string Short(string text) => text.Length > 140 ? text[..140] + "..." : text;

    /// <summary>Runs scenario code in Windows PowerShell; null when it succeeded, otherwise the error.</summary>
    private static string? PowerShell(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return null;
        var wrapped = "$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; try {\n" + script + "\n} catch { [Console]::Error.WriteLine($_.ToString()); exit 1 }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        var result = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded], TimeSpan.FromMinutes(2));
        return result switch
        {
            null => "PowerShell didn't start",
            { TimedOut: true } => "timed out",
            { ExitCode: 0 } => null,
            _ => (result.Error + result.Output).Trim() is { Length: > 0 } text ? Short(text) : $"exit code {result.ExitCode}",
        };
    }
}
