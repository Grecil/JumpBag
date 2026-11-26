using System.Management.Automation.Language;
using JumpBag.Core.Safety;

namespace JumpBag.Engine;

/// <summary>
/// The Never list applied to parsed commands rather than lines of text. Each command is rebuilt as its
/// real name (aliases resolved) and its arguments, joined on one line however the script split them
/// (backtick continuations), with splatted hashtables (@params) expanded back into "-Name value". The
/// list's rules then run on that. Comments and strings that only mention a forbidden command no longer
/// count, and .DownloadString(...) calls are caught as calls.
/// </summary>
public static class NeverCheck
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

    /// <summary>
    /// The commands each rule is about, so its words appearing in another command's string argument
    /// (Write-Output 'never run bcdedit') don't count. A rule not listed here applies to every command.
    /// </summary>
    private static readonly Dictionary<string, string[]> RuleCommands = new(StringComparer.Ordinal)
    {
        ["boot-config"] = ["bcdedit"],
        ["defender-disable"] = ["Set-MpPreference", "Set-ItemProperty", "New-ItemProperty", "reg"],
        ["tamper-protection"] = ["Set-ItemProperty", "New-ItemProperty", "reg"],
        ["uac-disable"] = ["Set-ItemProperty", "New-ItemProperty", "reg"],
        ["firewall-disable"] = ["netsh", "Set-NetFirewallProfile"],
        ["system-files-delete"] = ["Remove-Item", "Move-Item", "Rename-Item", "Set-Content", "Add-Content", "Clear-Content", "Out-File", "cmd"],
        ["remote-code"] = ["Invoke-Expression"],
        ["execution-policy"] = ["Set-ExecutionPolicy"],
    };

    private static bool Concerns(NeverRule rule, string command)
    {
        var name = command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? command[..^4] : command;
        return !RuleCommands.TryGetValue(rule.Id, out var commands) || commands.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    public static List<string> Problems(string scriptPath)
    {
        var ast = Parser.ParseFile(scriptPath, out _, out _);
        var file = Path.GetFileName(scriptPath);
        var splats = SplattedTables(ast);
        var problems = new List<string>();

        foreach (CommandAst command in ast.FindAll(node => node is CommandAst, searchNestedScriptBlocks: true))
        {
            var text = Normalize(command, splats);
            if (text is null)
                continue; // a computed command name: refused separately
            var name = text.Split(' ', 2)[0];
            foreach (var rule in NeverList.Rules.Where(rule => Concerns(rule, name) && rule.Pattern.IsMatch(text)))
                problems.Add($"{file}:{command.Extent.StartLineNumber}: uses an operation on the Never list: {rule.Description}.");
        }

        foreach (InvokeMemberExpressionAst call in ast.FindAll(node => node is InvokeMemberExpressionAst, searchNestedScriptBlocks: true))
        {
            if (call.Member is StringConstantExpressionAst { Value: var member } && member.StartsWith("DownloadString", StringComparison.OrdinalIgnoreCase))
                problems.Add($"{file}:{call.Extent.StartLineNumber}: uses an operation on the Never list: {NeverList.Rules.First(r => r.Id == "remote-code").Description}.");
        }

        return problems;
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
