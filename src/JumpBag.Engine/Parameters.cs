using System.Globalization;
using System.Net;
using JumpBag.Core.Packs;

namespace JumpBag.Engine;

public sealed class EngineException(string message) : Exception(message)
{
    /// <summary>
    /// What went wrong, for the journal and the person. The messages written for people stand alone; any other
    /// exception is named too, because its text alone ("access denied") often doesn't say what it is.
    /// </summary>
    public static string Describe(Exception ex) => ex switch
    {
        AggregateException { InnerExceptions.Count: > 0 } several => string.Join(" ", several.Flatten().InnerExceptions.Select(Describe)),
        ScriptFailedException or EngineException or System.Management.ManagementException or IOException or UnauthorizedAccessException
            or InvalidOperationException or FormatException or System.Security.SecurityException or ArgumentException => ex.Message,
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };
}

/// <summary>Turns "name=value" strings into typed values checked against the manifest's params.</summary>
public static class Parameters
{
    public static Dictionary<string, object> Bind(IReadOnlyDictionary<string, ParamSpec> specs, IReadOnlyDictionary<string, string> raw)
    {
        var problems = new List<string>();
        var bound = new Dictionary<string, object>(StringComparer.Ordinal);

        foreach (var name in raw.Keys.Where(name => !specs.ContainsKey(name)))
            problems.Add($"Unknown parameter '{name}'. Known: {(specs.Count == 0 ? "none" : string.Join(", ", specs.Keys))}.");

        foreach (var (name, spec) in specs)
        {
            if (!raw.TryGetValue(name, out var text))
            {
                if (spec.Required)
                    problems.Add($"Parameter '{name}' is required: {Expected(spec)}.");
                continue;
            }

            try
            {
                bound[name] = Convert(name, spec, text);
            }
            catch (EngineException ex)
            {
                problems.Add(ex.Message);
            }
        }

        if (problems.Count > 0)
            throw new EngineException(string.Join(" ", problems));

        return bound;
    }

    /// <summary>What a parameter takes, so that one refusal is enough to get the command right.</summary>
    private static string Expected(ParamSpec spec) => spec.Type switch
    {
        _ when spec.Type.EndsWith("[]", StringComparison.Ordinal) =>
            $"a list with commas between the items{(spec.Max is { } most ? $", at most {most}" : "")}, each {Expected(new ParamSpec { Type = spec.Type[..^2], MaxLength = spec.MaxLength })}",
        "string" when spec.Values is { Count: > 0 } choices => $"one of {string.Join(", ", choices)}",
        "int" => spec.Max is { } max ? $"a whole number up to {max}" : "a whole number",
        "bool" => "true or false",
        "ip" => "an IP address",
        "path" => "a full path",
        _ => "text",
    };

    private static object Convert(string name, ParamSpec spec, string text)
    {
        if (spec.Type.EndsWith("[]", StringComparison.Ordinal))
        {
            var items = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (spec.Max is { } max && items.Length > max)
                throw new EngineException($"Parameter '{name}' takes at most {max} items.");

            var itemSpec = new ParamSpec { Type = spec.Type[..^2], MaxLength = spec.MaxLength };
            return items.Select(item => Convert(name, itemSpec, item)).ToArray();
        }

        switch (spec.Type)
        {
            case "string":
                if (spec.MaxLength is { } maxLength && text.Length > maxLength)
                    throw new EngineException($"Parameter '{name}' is longer than {maxLength} characters.");
                if (spec.Values is { Count: > 0 } choices)
                {
                    return choices.FirstOrDefault(choice => string.Equals(choice, text, StringComparison.OrdinalIgnoreCase))
                        ?? throw new EngineException($"Parameter '{name}' must be one of: {string.Join(", ", choices)}.");
                }

                return text;

            case "int":
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    throw new EngineException($"Parameter '{name}' must be a whole number.");
                if (spec.Max is { } maxValue && number > maxValue)
                    throw new EngineException($"Parameter '{name}' must be at most {maxValue}.");
                return number;

            case "bool":
                return text.ToLowerInvariant() switch
                {
                    "true" or "yes" or "1" => true,
                    "false" or "no" or "0" => false,
                    _ => throw new EngineException($"Parameter '{name}' must be true or false."),
                };

            case "ip":
                if (!IPAddress.TryParse(text, out var address))
                    throw new EngineException($"Parameter '{name}' must be an IP address.");
                return address.ToString();

            case "path":
                if (!Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(text)) || text.IndexOfAny(['*', '?']) >= 0)
                    throw new EngineException($"Parameter '{name}' must be a full path without wildcards.");
                return text;

            default:
                throw new EngineException($"Parameter '{name}' has unsupported type '{spec.Type}'.");
        }
    }

    /// <summary>
    /// Replaces parameters in step arguments: a whole value "$name" becomes the typed parameter;
    /// "${name}" inside a longer string is replaced with its text, for example 'HKCU:\...\${list}'.
    /// </summary>
    internal static object? Substitute(object? value, IReadOnlyDictionary<string, object> parameters) => value switch
    {
        string text when text.StartsWith('$') && text.Length > 1 && !text.StartsWith("${", StringComparison.Ordinal) =>
            parameters.TryGetValue(text[1..], out var bound)
                ? bound
                : throw new EngineException($"Step refers to parameter '{text[1..]}', which was not given."),
        string text when text.Contains("${", StringComparison.Ordinal) => Interpolate(text, parameters),
        IDictionary<object, object> map => map.ToDictionary(pair => pair.Key.ToString()!, pair => Substitute(pair.Value, parameters)),
        IDictionary<string, object?> map => map.ToDictionary(pair => pair.Key, pair => Substitute(pair.Value, parameters)),
        IList<object> list => list.Select(item => Substitute(item, parameters)).ToList(),
        _ => value,
    };

    private static string Interpolate(string text, IReadOnlyDictionary<string, object> parameters) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"\$\{([a-z][a-z0-9_]*)\}", match =>
            parameters.TryGetValue(match.Groups[1].Value, out var bound)
                ? System.Convert.ToString(bound, CultureInfo.InvariantCulture) ?? ""
                : throw new EngineException($"Step refers to parameter '{match.Groups[1].Value}', which was not given."));
}
