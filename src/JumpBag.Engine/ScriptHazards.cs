using System.Management.Automation.Language;
using JumpBag.Core.Safety;
using JumpBag.Engine.Session;

namespace JumpBag.Engine;

/// <summary>
/// Finds hazards in the parsed commands of a pack script or an exec command, not its lines of text. Each command is
/// rebuilt as its real name (aliases resolved) and its arguments, joined on one line however the script split them
/// (backtick continuations), with splatted hashtables (@params) expanded back into "-Name value". The hazard rules
/// then run on that, so comments and strings that only mention an operation don't count, and literal registry paths
/// are checked against the hazard list. Native commands (sc, reg, regedit, takeown, icacls, cmd /c), Set-Service and
/// Remove-Item get the checks jumpbag exec gives them. Nothing is refused: the plan shows what was found and asks for
/// approval.
/// </summary>
public static class ScriptHazards
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ri"] = "Remove-Item", ["rm"] = "Remove-Item", ["del"] = "Remove-Item", ["erase"] = "Remove-Item",
        ["rd"] = "Remove-Item", ["rmdir"] = "Remove-Item",
        ["mi"] = "Move-Item", ["move"] = "Move-Item", ["mv"] = "Move-Item",
        ["rni"] = "Rename-Item", ["ren"] = "Rename-Item",
        ["clc"] = "Clear-Content", ["ac"] = "Add-Content",
        ["si"] = "Set-Item", ["ni"] = "New-Item",
        ["sp"] = "Set-ItemProperty", ["rp"] = "Remove-ItemProperty",
        ["iex"] = "Invoke-Expression", ["icm"] = "Invoke-Command",
    };

    private static readonly HashSet<string> KeySubtreeCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Remove-Item", "Clear-Item", "Move-Item", "Rename-Item",
    };

    /// <summary>The command's real name when this one is an alias.</summary>
    internal static string CanonicalName(string name) => Aliases.GetValueOrDefault(name, name);

    /// <summary>
    /// The hazards in these commands of a script, each named with its file and line. Relative paths are read from
    /// <paramref name="directory"/>, or from the current folder.
    /// </summary>
    public static List<Hazard> Find(string file, IReadOnlyList<CommandAst> commands, string? directory = null)
    {
        var found = new List<Hazard>();
        if (commands.Count == 0)
            return found;

        var splats = SplattedTables(Root(commands[0]));
        foreach (var command in commands)
        {
            var line = command.Extent.StartLineNumber;
            if (Normalize(command, splats) is { } text)
            {
                foreach (var hazard in Hazards.Script(text))
                    found.Add(hazard with { What = $"{file}:{line}: {hazard.What}" });
            }

            if (LiteralRegistryTarget(command) is { } target)
            {
                var hazard = Hazards.Registry(target.Path, target.Name)
                    ?? (target.Name is null && target.Subtree ? Hazards.CoversProtectedKey(target.Path) : null);
                if (hazard is not null)
                    found.Add(hazard with { What = $"{file}:{line}: {hazard.What}" });
            }

            foreach (var hazard in ExecRunner.CommandHazards(command, directory))
                found.Add(hazard with { What = $"{file}:{line}: {hazard.What}" });
        }

        return found;
    }

    private static (string Path, string? Name, bool Subtree)? LiteralRegistryTarget(CommandAst command)
    {
        if (command.GetCommandName() is not { } raw)
            return null;
        var subtree = KeySubtreeCommands.Contains(CanonicalName(raw));
        if (ScriptHost.LiteralRegistryWrite(command) is { } write)
            return (write.Path, write.Name, subtree);
        if (!subtree)
            return null;

        var path = LiteralRegistryPath(command);
        return path is null ? null : (path, null, true);
    }

    private static string? LiteralRegistryPath(CommandAst command)
    {
        var elements = command.CommandElements;
        for (var i = 1; i < elements.Count; i++)
        {
            Ast? candidate = null;
            if (elements[i] is CommandParameterAst parameter)
            {
                if (parameter.ParameterName.Equals("Path", StringComparison.OrdinalIgnoreCase)
                    || parameter.ParameterName.Equals("LiteralPath", StringComparison.OrdinalIgnoreCase))
                    candidate = parameter.Argument ?? (i + 1 < elements.Count ? elements[++i] : null);
            }
            else
            {
                candidate = elements[i];
            }

            if (candidate is null)
                continue;
            var text = candidate switch
            {
                StringConstantExpressionAst constant => constant.Value,
                ExpandableStringExpressionAst expandable when expandable.NestedExpressions.Count == 0 => expandable.Value,
                _ => null,
            };
            return text is not null && RegistryPaths.Normalize(text) is not null ? text : null;
        }

        return null;
    }

    /// <summary>The hazards in a whole script file (every command, whichever function it is in).</summary>
    public static List<Hazard> Find(string scriptPath)
    {
        var ast = Parser.ParseFile(scriptPath, out _, out _);
        var commands = ast.FindAll(node => node is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>().ToList();
        return Find(Path.GetFileName(scriptPath), commands);
    }

    private static Ast Root(Ast node)
    {
        while (node.Parent is not null)
            node = node.Parent;
        return node;
    }

    /// <summary>"Canonical-Name arg arg ..." on one line; null when the command name is computed.</summary>
    internal static string? Normalize(CommandAst command, IReadOnlyDictionary<(Ast Scope, string Name), HashtableAst> splats)
    {
        var name = command.GetCommandName();
        if (name is null)
            return null;
        name = CanonicalName(name);

        var parts = new List<string> { name };
        foreach (var element in command.CommandElements.Skip(1))
        {
            if (element is VariableExpressionAst { Splatted: true } splat && Visible(splat, splats) is { } table)
            {
                foreach (var pair in table.KeyValuePairs)
                {
                    var key = pair.Item1 is StringConstantExpressionAst constant ? constant.Value : pair.Item1.Extent.Text;
                    parts.Add($"-{key} {pair.Item2.Extent.Text}");
                }
            }
            else
            {
                parts.Add(element.Extent.Text);
            }
        }

        return string.Join(' ', parts);
    }

    /// <summary>
    /// The hashtable a splat refers to: assigned in the splat's own script block (a function's body), or
    /// in one enclosing it, nearest first, as PowerShell's scopes resolve it. Another function's $p is not it.
    /// </summary>
    private static HashtableAst? Visible(VariableExpressionAst splat, IReadOnlyDictionary<(Ast Scope, string Name), HashtableAst> splats)
    {
        for (var scope = Scope(splat); scope is not null; scope = Scope(scope))
        {
            if (splats.TryGetValue((scope, splat.VariablePath.UserPath.ToUpperInvariant()), out var table))
                return table;
        }

        return null;
    }

    private static ScriptBlockAst? Scope(Ast node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is ScriptBlockAst block)
                return block;
        }

        return null;
    }

    /// <summary>Hashtables assigned to a variable ($p = @{ ... }), by the script block they're assigned in and the variable name.</summary>
    private static Dictionary<(Ast Scope, string Name), HashtableAst> SplattedTables(Ast ast)
    {
        var tables = new Dictionary<(Ast Scope, string Name), HashtableAst>();
        foreach (AssignmentStatementAst assignment in ast.FindAll(node => node is AssignmentStatementAst, searchNestedScriptBlocks: true))
        {
            if (assignment.Left is VariableExpressionAst variable && assignment.Right is CommandExpressionAst { Expression: HashtableAst table } && Scope(assignment) is { } scope)
                tables[(scope, variable.VariablePath.UserPath.ToUpperInvariant())] = table;
        }

        return tables;
    }
}
