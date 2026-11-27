using System.Management.Automation.Language;
using JumpBag.Core.Safety;

namespace JumpBag.Engine;

/// <summary>
/// Finds hazards in a pack script's parsed commands, not its lines of text. Each command is rebuilt as its real
/// name (aliases resolved) and its arguments, joined on one line however the script split them (backtick
/// continuations), with splatted hashtables (@params) expanded back into "-Name value". The hazard rules then run
/// on that, so comments and strings that only mention an operation don't count, and literal registry paths are
/// checked against the hazard list. Nothing is refused: the plan shows what was found and asks for approval.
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

    /// <summary>The hazards in these commands of a script, each named with its file and line.</summary>
    public static List<Hazard> Find(string file, IReadOnlyList<CommandAst> commands)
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

            if (ScriptHost.LiteralRegistryWrite(command) is { } write && Hazards.Registry(write.Path, write.Name) is { } registry)
                found.Add(registry with { What = $"{file}:{line}: {registry.What}" });
        }

        return found;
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
        name = Aliases.GetValueOrDefault(name, name);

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
