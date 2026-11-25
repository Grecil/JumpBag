using System.Management.Automation.Language;
using Agent.Core.Safety;

namespace Agent.Engine;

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
        ["sp"] = "Set-ItemProperty", ["iex"] = "Invoke-Expression",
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
        ["system-files-delete"] = ["Remove-Item", "cmd"],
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
    internal static string? Normalize(CommandAst command, IReadOnlyDictionary<string, HashtableAst> splats)
    {
        var name = command.GetCommandName();
        if (name is null)
            return null;
        name = Aliases.GetValueOrDefault(name, name);

        var parts = new List<string> { name };
        foreach (var element in command.CommandElements.Skip(1))
        {
            if (element is VariableExpressionAst { Splatted: true } splat && splats.TryGetValue(splat.VariablePath.UserPath, out var table))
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

    /// <summary>Hashtables assigned to a variable anywhere in the script ($p = @{ ... }), by variable name.</summary>
    private static Dictionary<string, HashtableAst> SplattedTables(Ast ast)
    {
        var tables = new Dictionary<string, HashtableAst>(StringComparer.OrdinalIgnoreCase);
        foreach (AssignmentStatementAst assignment in ast.FindAll(node => node is AssignmentStatementAst, searchNestedScriptBlocks: true))
        {
            if (assignment.Left is VariableExpressionAst variable && assignment.Right is CommandExpressionAst { Expression: HashtableAst table })
                tables[variable.VariablePath.UserPath] = table;
        }

        return tables;
    }
}
