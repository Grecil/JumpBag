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
    private readonly HashSet<string> importedModules = new(StringComparer.OrdinalIgnoreCase);

    public ScriptSession()
    {
        runspace = RunspaceFactory.CreateRunspace(CreateState());
        runspace.Open();
        runspace.SessionStateProxy.LanguageMode = PSLanguageMode.ConstrainedLanguage;
    }

    /// <summary>
    /// The session's starting state. Module auto-loading is off: a command name a pack calls can never
    /// pull in a module from PSModulePath, which includes folders a normal user can write (Documents),
    /// so an elevated run can't be made to load someone's planted module. Packs use built-in cmdlets,
    /// the engine's own, and the Windows modules imported from System32 by full path.
    /// </summary>
    public static InitialSessionState CreateState()
    {
        var state = InitialSessionState.CreateDefault();
        state.Variables.Add(new SessionStateVariableEntry("ErrorActionPreference", ActionPreference.Stop, "Stop on the first error so the engine can roll back."));
        state.Variables.Add(new SessionStateVariableEntry("PSModuleAutoLoadingPreference", PSModuleAutoLoadingPreference.None, "Never load modules by command name."));

        // Engine-provided cmdlets; a script still has to list them in its manifest's commands to call them.
        state.Commands.Add(new SessionStateCmdletEntry("Invoke-WslManagement", typeof(WslManagementCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Edit-PathVariable", typeof(PathVariableCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Set-ItemSecurity", typeof(ItemSecurityCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-ItemSecurity", typeof(GetItemSecurityCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-DriverInventory", typeof(DriverInventoryCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Edit-KeyboardLayout", typeof(KeyboardLayoutCommand), null));
        return state;
    }

    public IReadOnlyList<object?> Invoke(string scriptPath, string function, IDictionary<string, object?> parameters, IEnumerable<string> allowedCommands)
    {
        var commands = allowedCommands.ToList();
        var problems = ScriptHost.Inspect(scriptPath, commands, function);
        if (problems.Count > 0)
            throw new ScriptFailedException(string.Join(" ", problems));

        ImportTrustedModules(commands);

        // Scripts run as text, so $PSScriptRoot is empty; $PackFolder names the pack's own folder (for its data files).
        runspace.SessionStateProxy.SetVariable("PackFolder", Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(scriptPath))));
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

    /// <summary>
    /// Windows' own network modules are CDXML modules, which can't load in ConstrainedLanguage. The ones
    /// an action's commands need are imported from System32 by full path (never from PSModulePath, which
    /// a user could write to) while the session briefly allows it. Their functions keep running as the
    /// trusted code they are; pack scripts, loaded afterwards, stay constrained.
    /// </summary>
    private void ImportTrustedModules(IEnumerable<string> commands)
    {
        var needed = commands.Select(ScriptHost.TrustedModuleFor).OfType<string>().Where(m => !importedModules.Contains(m)).Distinct().ToList();
        if (needed.Count == 0)
            return;

        runspace.SessionStateProxy.LanguageMode = PSLanguageMode.FullLanguage;
        try
        {
            foreach (var module in needed)
            {
                var manifest = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules", module, $"{module}.psd1");
                using var shell = PowerShell.Create(runspace);
                shell.AddCommand("Import-Module").AddParameter("Name", manifest).AddParameter("Global").AddParameter("SkipEditionCheck");
                ScriptHost.Run(shell, $"importing Windows module {module}");
                importedModules.Add(module);
            }
        }
        finally
        {
            runspace.SessionStateProxy.LanguageMode = PSLanguageMode.ConstrainedLanguage;
        }
    }
}

/// <summary>
/// Runs pack scripts. Two layers keep a script to what its manifest declares:
/// 1. Before running, the script is parsed and every command it calls must be in the manifest's
///    commands list (or a function the script defines). Commands called by a computed name are refused.
/// 2. It runs in PowerShell's ConstrainedLanguage mode, which blocks arbitrary .NET calls,
///    Add-Type and other ways around the list.
/// </summary>
public static partial class ScriptHost
{
    /// <summary>
    /// Checks the code that can run: top-level statements, plus <paramref name="entry"/> and every
    /// function it calls (all functions when no entry is given). Several actions can share one script
    /// file, each with its own commands list.
    /// </summary>
    public static List<string> Inspect(string scriptPath, IEnumerable<string> allowedCommands, string? entry = null)
    {
        var (problems, reachable, defined) = Analyze(scriptPath, entry);
        var allowed = new HashSet<string>(allowedCommands.Select(Normalize), StringComparer.OrdinalIgnoreCase);

        foreach (var command in reachable)
        {
            var line = command.Extent.StartLineNumber;
            var name = command.GetCommandName();
            if (name is null)
                problems.Add($"{Path.GetFileName(scriptPath)}:{line}: calls a command by a computed name, which is not allowed.");
            else if (!allowed.Contains(Normalize(name)) && !defined.Contains(name))
                problems.Add($"{Path.GetFileName(scriptPath)}:{line}: uses '{name}', which is not in the action's commands list.");

            // Literal registry paths are checked against the protected list here, before anything runs.
            if (name is not null && (PropertyWriters.Contains(name) || ItemWriters.Contains(name))
                && PathArgument(command) is { Literal: true, Path: { } path } target
                && IsRegistryPath(path)
                && ProtectedRegistry.Check(path, target.Name) is { } refused)
            {
                problems.Add($"{Path.GetFileName(scriptPath)}:{line}: {refused}");
            }
        }

        var lines = File.ReadAllLines(scriptPath);
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var rule in NeverList.Match(lines[i]))
                problems.Add($"{Path.GetFileName(scriptPath)}:{i + 1}: uses an operation on the Never list: {rule.Description}.");
        }

        return problems;
    }

    /// <summary>
    /// True when the reachable code writes the registry at a path computed at run time: registry values
    /// (Set-ItemProperty and the like) at any computed path, and keys (New-Item, Remove-Item and the
    /// like) at a computed path that starts with a registry drive. Such actions must declare a
    /// registry_write_allowed precondition, because the path can't be checked against the protected
    /// list ahead of time.
    /// </summary>
    public static bool WritesComputedRegistryPaths(string scriptPath, string? entry)
    {
        var (_, reachable, _) = Analyze(scriptPath, entry);
        return reachable.Any(command =>
            command.GetCommandName() is { } name
            && PathArgument(command) is { Literal: false } target
            && (PropertyWriters.Contains(name) || (ItemWriters.Contains(name) && target.Text is { } text && RegistryPrefix().IsMatch(text))));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[""']?(HK(LM|CU|CR|U|CC):|HKEY_|Registry::)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RegistryPrefix();

    /// <summary>The in-box Windows module a command comes from, for the modules packs may use; null for others.</summary>
    internal static string? TrustedModuleFor(string command)
    {
        var noun = command.Split('-', 2) is [_, var n] ? n : "";
        if (noun.StartsWith("DnsClient", StringComparison.OrdinalIgnoreCase) || command.Equals("Resolve-DnsName", StringComparison.OrdinalIgnoreCase))
            return "DnsClient";
        if (noun.StartsWith("NetFirewall", StringComparison.OrdinalIgnoreCase))
            return "NetSecurity";
        if (noun.StartsWith("NetAdapter", StringComparison.OrdinalIgnoreCase))
            return "NetAdapter";
        if (noun.Equals("NetConnectionProfile", StringComparison.OrdinalIgnoreCase))
            return "NetConnection";
        if (noun.Equals("WinUserLanguageList", StringComparison.OrdinalIgnoreCase))
            return "International";
        if (noun is "CimInstance" or "CimMethod" or "CimClass" or "CimSession" or "CimAssociatedInstance")
            return "CimCmdlets";
        if (noun.StartsWith("Appx", StringComparison.OrdinalIgnoreCase))
            return "Appx";
        if (noun is "PrintJob" or "Printer" or "PrinterPort" or "PrinterDriver" or "PrintConfiguration" or "PrinterProperty")
            return "PrintManagement";
        if (noun is "NetIPAddress" or "NetIPInterface" or "NetRoute" or "NetIPConfiguration" or "NetNeighbor" or "NetTCPConnection" or "NetUDPEndpoint"
            || command.Equals("Test-NetConnection", StringComparison.OrdinalIgnoreCase))
        {
            return "NetTCPIP";
        }

        return null;
    }

    private static readonly HashSet<string> PropertyWriters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-ItemProperty", "New-ItemProperty", "Remove-ItemProperty", "Rename-ItemProperty", "Clear-ItemProperty",
    };

    private static readonly HashSet<string> ItemWriters = new(StringComparer.OrdinalIgnoreCase)
    {
        "New-Item", "Remove-Item", "Set-Item", "Clear-Item", "Rename-Item", "Move-Item", "Copy-Item",
    };

    // Parameters that take a value; everything else (-Force, -Recurse...) is treated as a switch.
    private static readonly HashSet<string> ValueParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Path", "LiteralPath", "Name", "Value", "Type", "PropertyType", "ErrorAction", "ItemType", "Destination", "NewName", "Filter", "Include", "Exclude",
    };

    private static bool IsRegistryPath(string path) =>
        path.StartsWith("HK", StringComparison.OrdinalIgnoreCase) || path.StartsWith("Registry::", StringComparison.OrdinalIgnoreCase);

    /// <summary>The -Path/-LiteralPath (or first positional) argument and the -Name argument, when written literally.</summary>
    private static (string? Path, bool Literal, string? Name, string? Text) PathArgument(CommandAst command)
    {
        CommandElementAst? pathElement = null;
        string? name = null;
        var elements = command.CommandElements;
        for (var i = 1; i < elements.Count; i++)
        {
            if (elements[i] is CommandParameterAst parameter)
            {
                var value = parameter.Argument ?? (ValueParameters.Contains(parameter.ParameterName) && i + 1 < elements.Count && elements[i + 1] is not CommandParameterAst ? elements[++i] : null);
                if (parameter.ParameterName.Equals("Path", StringComparison.OrdinalIgnoreCase) || parameter.ParameterName.Equals("LiteralPath", StringComparison.OrdinalIgnoreCase))
                    pathElement = value;
                else if (parameter.ParameterName.Equals("Name", StringComparison.OrdinalIgnoreCase))
                    name = LiteralText(value);
            }
            else
            {
                pathElement ??= elements[i];
            }
        }

        if (pathElement is null)
            return (null, false, name, null);
        var literal = LiteralText(pathElement);
        return (literal, literal is not null, name, pathElement.Extent.Text);
    }

    private static string? LiteralText(Ast? element) => element switch
    {
        StringConstantExpressionAst constant => constant.Value,
        ExpandableStringExpressionAst expandable when expandable.NestedExpressions.Count == 0 => expandable.Value,
        _ => null,
    };

    private static (List<string> Problems, List<CommandAst> Reachable, HashSet<string> Defined) Analyze(string scriptPath, string? entry)
    {
        var problems = new List<string>();
        var ast = Parser.ParseFile(scriptPath, out _, out var errors);
        foreach (var error in errors)
            problems.Add($"{Path.GetFileName(scriptPath)}:{error.Extent.StartLineNumber}: syntax error: {error.Message}");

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

        return (problems, reachable, defined);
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
        // By kind, not by TryGetValue<long>: a value built from an int (rather than parsed) doesn't convert to long.
        JsonValue value when value.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => value.GetValueKind() == System.Text.Json.JsonValueKind.True,
        JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.Number =>
            long.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? (object)number
                : double.Parse(value.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture),
        _ => node.GetValueKind() == System.Text.Json.JsonValueKind.String ? node.GetValue<string>() : node.ToString(),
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
