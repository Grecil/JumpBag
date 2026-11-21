using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text.Json.Nodes;
using Agent.Core.Safety;

namespace Agent.Engine;

public sealed class ScriptFailedException(string message) : Exception(message);

/// <summary>
/// One ConstrainedLanguage runspace, reused for all script calls within a transaction
/// (starting a runspace takes seconds). Each script file is inspected and loaded once.
/// </summary>
public sealed class ScriptSession : IDisposable
{
    private readonly Runspace runspace;
    private readonly HashSet<string> loaded = new(StringComparer.OrdinalIgnoreCase);

    public ScriptSession()
    {
        var state = InitialSessionState.CreateDefault();
        state.LanguageMode = PSLanguageMode.ConstrainedLanguage;
        state.Variables.Add(new SessionStateVariableEntry("ErrorActionPreference", ActionPreference.Stop, "Stop on the first error so the engine can roll back."));
        runspace = RunspaceFactory.CreateRunspace(state);
        runspace.Open();
    }

    public IReadOnlyList<object?> Invoke(string scriptPath, string function, IDictionary<string, object?> parameters, IEnumerable<string> allowedCommands)
    {
        var problems = ScriptHost.Inspect(scriptPath, allowedCommands, function);
        if (problems.Count > 0)
            throw new ScriptFailedException(string.Join(" ", problems));

        using var shell = PowerShell.Create(runspace);
        if (loaded.Add(scriptPath))
        {
            // AddScript runs the text, not the file, so execution policy doesn't apply; the inspection above does.
            shell.AddScript(File.ReadAllText(scriptPath));
            ScriptHost.Run(shell, $"{Path.GetFileName(scriptPath)} (loading)");
            shell.Commands.Clear();
        }

        // Each function receives only the parameters it declares.
        var declared = ScriptHost.DeclaredParameters(scriptPath, function);
        shell.AddCommand(function);
        foreach (var (name, value) in parameters.Where(p => declared.Contains(p.Key)))
            shell.AddParameter(name, value);

        return ScriptHost.Run(shell, $"{Path.GetFileName(scriptPath)}#{function}")
            .Select(item => item?.BaseObject)
            .ToList();
    }

    public void Dispose() => runspace.Dispose();
}

/// <summary>
/// Runs pack scripts. Two layers keep a script to what its manifest declares:
/// 1. Before running, the script is parsed and every command it calls must be in the manifest's
///    commands list (or a function the script defines). Commands called by a computed name are refused.
/// 2. It runs in PowerShell's ConstrainedLanguage mode, which blocks arbitrary .NET calls,
///    Add-Type and other ways around the list.
/// </summary>
public static class ScriptHost
{
    /// <summary>
    /// Checks the code that can run: top-level statements, plus <paramref name="entry"/> and every
    /// function it calls (all functions when no entry is given). Several actions can share one script
    /// file, each with its own commands list.
    /// </summary>
    public static List<string> Inspect(string scriptPath, IEnumerable<string> allowedCommands, string? entry = null)
    {
        var problems = new List<string>();
        var ast = Parser.ParseFile(scriptPath, out _, out var errors);
        foreach (var error in errors)
            problems.Add($"{Path.GetFileName(scriptPath)}:{error.Extent.StartLineNumber}: syntax error: {error.Message}");

        var allowed = new HashSet<string>(allowedCommands.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var functions = ast.FindAll(node => node is FunctionDefinitionAst, searchNestedScriptBlocks: true)
            .Cast<FunctionDefinitionAst>()
            .GroupBy(function => function.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var defined = functions.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allCommands = ast.FindAll(node => node is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>().ToList();

        List<CommandAst> reachable;
        if (entry is null)
        {
            reachable = allCommands;
        }
        else
        {
            if (!functions.ContainsKey(entry))
                problems.Add($"{Path.GetFileName(scriptPath)}: function '{entry}' is not defined.");

            reachable = allCommands.Where(c => EnclosingFunction(c) is null).ToList();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry };
            var queue = new Queue<string>([entry]);
            while (queue.TryDequeue(out var name))
            {
                if (!functions.TryGetValue(name, out var function))
                    continue;

                foreach (var command in allCommands.Where(c => EnclosingFunction(c) == function))
                {
                    reachable.Add(command);
                    if (command.GetCommandName() is { } callee && defined.Contains(callee) && visited.Add(callee))
                        queue.Enqueue(callee);
                }
            }
        }

        foreach (var command in reachable)
        {
            var line = command.Extent.StartLineNumber;
            var name = command.GetCommandName();
            if (name is null)
                problems.Add($"{Path.GetFileName(scriptPath)}:{line}: calls a command by a computed name, which is not allowed.");
            else if (!allowed.Contains(Normalize(name)) && !defined.Contains(name))
                problems.Add($"{Path.GetFileName(scriptPath)}:{line}: uses '{name}', which is not in the action's commands list.");
        }

        var lines = File.ReadAllLines(scriptPath);
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var rule in NeverList.Match(lines[i]))
                problems.Add($"{Path.GetFileName(scriptPath)}:{i + 1}: uses an operation on the Never list: {rule.Description}.");
        }

        return problems;
    }

    /// <summary>The parameter names a script function declares, from its param block or signature.</summary>
    public static HashSet<string> DeclaredParameters(string scriptPath, string function)
    {
        var ast = Parser.ParseFile(scriptPath, out _, out _);
        var definition = ast.FindAll(node => node is FunctionDefinitionAst f && f.Name.Equals(function, StringComparison.OrdinalIgnoreCase), true)
            .Cast<FunctionDefinitionAst>()
            .FirstOrDefault();

        var parameters = (definition?.Parameters ?? Enumerable.Empty<ParameterAst>())
            .Concat(definition?.Body.ParamBlock?.Parameters ?? Enumerable.Empty<ParameterAst>());
        return parameters.Select(p => p.Name.VariablePath.UserPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Runs one function in a fresh session. The engine reuses a session per transaction instead.</summary>
    public static IReadOnlyList<object?> Invoke(string scriptPath, string function, IDictionary<string, object?> parameters, IEnumerable<string> allowedCommands)
    {
        using var session = new ScriptSession();
        return session.Invoke(scriptPath, function, parameters, allowedCommands);
    }

    internal static List<PSObject?> Run(PowerShell shell, string what)
    {
        try
        {
            // ErrorActionPreference is Stop, so real errors throw. Errors a script deliberately silences
            // (-ErrorAction SilentlyContinue) don't fail the step; results are still verified afterwards.
            return shell.Invoke().ToList()!;
        }
        catch (RuntimeException ex)
        {
            throw new ScriptFailedException($"{what} failed: {ex.Message}");
        }
    }

    private static FunctionDefinitionAst? EnclosingFunction(Ast node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is FunctionDefinitionAst function)
                return function;
        }

        return null;
    }

    private static string Normalize(string command) =>
        command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? command[..^4] : command;

    /// <summary>Converts captured JSON into the hashtables and arrays a script receives.</summary>
    public static object? ToPowerShell(JsonNode? node) => node switch
    {
        null => null,
        JsonObject obj => obj.Aggregate(new Hashtable(StringComparer.OrdinalIgnoreCase), (table, pair) =>
        {
            table[pair.Key] = ToPowerShell(pair.Value);
            return table;
        }),
        JsonArray array => array.Select(ToPowerShell).ToArray(),
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
        JsonValue value when value.TryGetValue<long>(out var number) => number,
        JsonValue value when value.TryGetValue<double>(out var real) => real,
        _ => node.ToString(),
    };

    /// <summary>Converts a script's output into JSON for the journal.</summary>
    public static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        PSObject ps => ToJson(ps.BaseObject),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int or long or short or byte or uint => JsonValue.Create(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)),
        float or double or decimal => JsonValue.Create(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)),
        IDictionary map => map.Keys.Cast<object>().Aggregate(new JsonObject(), (obj, key) =>
        {
            obj[key.ToString()!] = ToJson(map[key]);
            return obj;
        }),
        IEnumerable items => new JsonArray(items.Cast<object?>().Select(ToJson).ToArray()),
        _ => JsonValue.Create(value.ToString()),
    };
}
