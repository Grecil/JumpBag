using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text.Json.Nodes;
using JumpBag.Core.Safety;

namespace JumpBag.Engine;

public sealed class ScriptFailedException(string message) : Exception(message);

/// <summary>
/// One full-language PowerShell runspace, reused for all script calls within a transaction (starting a runspace
/// takes seconds). Each script file is loaded once. Pack scripts are the user's code and run with everything
/// PowerShell offers: any command, .NET, modules. Only Add-Type can't work (see <see cref="ScriptHost.Inspect"/>).
/// </summary>
public sealed class ScriptSession : IDisposable
{
    private readonly Runspace runspace;
    private readonly HashSet<string> loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> importedModules = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// PowerShell reports usage to Microsoft (runspaces opened, Microsoft modules loaded), hosted in another program
    /// too, where Windows' diagnostics setting allows it. It reads this once, before the first runspace.
    /// </summary>
    static ScriptSession() => Environment.SetEnvironmentVariable("POWERSHELL_TELEMETRY_OPTOUT", "1");

    public ScriptSession()
    {
        runspace = RunspaceFactory.CreateRunspace(CreateState());
        runspace.Open();
    }

    /// <summary>The session's starting state: errors stop the script (so the engine can roll back), and the engine's own cmdlets.</summary>
    public static InitialSessionState CreateState()
    {
        var state = InitialSessionState.CreateDefault();
        // For this process only; a policy set by the PC's administrator (Group Policy) still wins. Without it, Windows'
        // default (Restricted) also blocks Windows' own modules here: firewall, network, printers, Store apps.
        state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        state.Variables.Add(new SessionStateVariableEntry("ErrorActionPreference", ActionPreference.Stop, "Stop on the first error so the engine can roll back."));

        // Engine-provided cmdlets.
        state.Commands.Add(new SessionStateCmdletEntry("Invoke-WslManagement", typeof(WslManagementCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Edit-PathVariable", typeof(PathVariableCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Set-ItemSecurity", typeof(ItemSecurityCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-ItemSecurity", typeof(GetItemSecurityCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Grant-ItemOwnership", typeof(GrantItemOwnershipCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Test-ItemOwnership", typeof(TestItemOwnershipCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-DriverInventory", typeof(DriverInventoryCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Edit-KeyboardLayout", typeof(KeyboardLayoutCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-RegistryKeySecurity", typeof(GetRegistryKeySecurityCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Set-RegistryKeySecurity", typeof(SetRegistryKeySecurityCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Start-BootTrial", typeof(StartBootTrialCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-BootSetting", typeof(GetBootSettingCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Undo-BootChange", typeof(UndoBootChangeCommand), null));
        state.Commands.Add(new SessionStateCmdletEntry("Get-SessionProtocolType", typeof(GetSessionProtocolTypeCommand), null));
        return state;
    }

    public IReadOnlyList<object?> Invoke(string scriptPath, string function, IDictionary<string, object?> parameters, IEnumerable<string> commands)
    {
        var problems = ScriptHost.Inspect(scriptPath, function);
        if (problems.Count > 0)
            throw new ScriptFailedException(string.Join(" ", problems));

        ImportWindowsModules(commands);

        // Scripts run as text, so $PSScriptRoot is empty; $PackFolder names the pack's own folder (for its data files).
        runspace.SessionStateProxy.SetVariable("PackFolder", Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(scriptPath))));
        using var shell = PowerShell.Create(runspace);
        if (loaded.Add(scriptPath))
        {
            // AddScript runs the text, not the file, so execution policy doesn't apply.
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
    /// Windows' own network and system modules are imported from System32 by full path for the commands an
    /// action lists, since the engine's PowerShell doesn't find Windows PowerShell modules by itself. Scripts
    /// can import anything else they need.
    /// </summary>
    private void ImportWindowsModules(IEnumerable<string> commands)
    {
        var needed = commands.Select(ScriptHost.WindowsModuleFor).OfType<string>().Where(m => !importedModules.Contains(m)).Distinct().ToList();
        foreach (var module in needed)
        {
            var manifest = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules", module, $"{module}.psd1");
            using var shell = PowerShell.Create(runspace);
            shell.AddCommand("Import-Module").AddParameter("Name", manifest).AddParameter("Global")
                // Windows 10's Appx module doesn't run in PowerShell 7, so Windows PowerShell runs it there.
                .AddParameter(module == "Appx" && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? "UseWindowsPowerShell" : "SkipEditionCheck");
            ScriptHost.Run(shell, $"importing Windows module {module}");
            importedModules.Add(module);
        }
    }
}

/// <summary>
/// Runs pack scripts, and reads them before they run: syntax errors and missing functions stop an action, and
/// hazards (see <see cref="Hazards"/>) are found so the plan can name them and ask for approval.
/// </summary>
public static partial class ScriptHost
{
    /// <summary>
    /// Problems that stop the code from running at all: syntax errors, an entry function that isn't defined, and
    /// Add-Type. It compiles against reference files in PowerShell's own folder, and a release's single-file programs
    /// have no such folder, so even its -AssemblyName form fails there.
    /// </summary>
    public static List<string> Inspect(string scriptPath, string? entry = null)
    {
        var (problems, reachable, _) = Analyze(scriptPath, entry);
        problems.AddRange(reachable.Where(command => "Add-Type".Equals(command.GetCommandName(), StringComparison.OrdinalIgnoreCase))
            .Select(command => $"{Path.GetFileName(scriptPath)}:{command.Extent.StartLineNumber}: Add-Type doesn't work in a JumpBag release. Use a .NET class that's already there, or run the part that needs it with powershell.exe."));
        return problems;
    }

    /// <summary>
    /// The hazards in the code that can run: top-level statements, plus <paramref name="entry"/> and every
    /// function it calls (all functions when no entry is given).
    /// </summary>
    public static List<Hazard> Hazards(string scriptPath, string? entry = null) =>
        ScriptHazards.Find(Path.GetFileName(scriptPath), Analyze(scriptPath, entry).Reachable);

    /// <summary>
    /// True when the reachable code writes the registry at a path computed at run time: registry values
    /// (Set-ItemProperty and the like) at any computed path, and keys (New-Item, Remove-Item and the like) at a
    /// computed path that starts with a registry drive. The plan can only name a hazard at such a path when the
    /// action declares a registry_write_allowed precondition for it, so `jumpbag pack validate` asks for one.
    /// </summary>
    public static bool WritesComputedRegistryPaths(string scriptPath, string? entry)
    {
        var (_, reachable, _) = Analyze(scriptPath, entry);
        return reachable.Any(command =>
            command.GetCommandName() is { } raw
            && ScriptHazards.CanonicalName(raw) is var name
            && PathArgument(command) is { Literal: false } target
            && (PropertyWriters.Contains(name) || (ItemWriters.Contains(name) && target.Text is { } text && RegistryPrefix().IsMatch(text))));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[""']?(HK(LM|CU|CR|U|CC):|HKEY_|Registry::)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RegistryPrefix();

    /// <summary>A registry write (Set-ItemProperty, New-Item and the like) to a literal registry path, with its value name.</summary>
    internal static (string Path, string? Name)? LiteralRegistryWrite(CommandAst command) =>
        command.GetCommandName() is { } raw && ScriptHazards.CanonicalName(raw) is var name && (PropertyWriters.Contains(name) || ItemWriters.Contains(name))
        && PathArgument(command) is { Literal: true, Path: { } path } target && IsRegistryPath(path)
            ? (path, target.Name)
            : null;

    /// <summary>The in-box Windows module a command comes from; null for others.</summary>
    internal static string? WindowsModuleFor(string command)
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
    public static IReadOnlyList<object?> Invoke(string scriptPath, string function, IDictionary<string, object?> parameters, IEnumerable<string> commands)
    {
        using var session = new ScriptSession();
        return session.Invoke(scriptPath, function, parameters, commands);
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
