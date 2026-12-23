using System.Diagnostics;
using System.Globalization;
using System.Text;
using JumpBag.Core;
using JumpBag.Core.Safety;
using JumpBag.Engine.Recipes;

namespace JumpBag.Engine.Session;

/// <summary>
/// Runs one command for jumpbag exec, in this process's rights (the session broker's, or an elevated terminal's):
/// names its hazards and runs it only with the person's yes, streams its output, and journals it. Nothing here can
/// undo a command: the session's checkpoint and jumpbag rollback do.
/// </summary>
public sealed partial class ExecRunner(Journal journal)
{
    public const string ActionId = "exec";
    public const int MaxTimeoutSeconds = 24 * 3600;

    /// <summary>
    /// The command's hazards. PowerShell is parsed like a pack script; cmd is split at &amp;, &amp;&amp;, || and |, and each
    /// part is checked; sc, reg, takeown and icacls get the same service, registry and ownership checks actions do.
    /// Relative paths are read from <paramref name="directory"/>, where the command will run. This finds the common
    /// hazards, not every one: a program can do anything, and a script can compute what it does while it runs.
    /// </summary>
    public static List<Hazard> FindHazards(string program, IReadOnlyList<string> arguments, string? directory = null)
    {
        var name = Path.GetFileNameWithoutExtension(program);
        if (name.Equals("powershell", StringComparison.OrdinalIgnoreCase) || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
            return PowerShellScript(arguments, directory, isPwsh: name.Equals("pwsh", StringComparison.OrdinalIgnoreCase)) is { } script ? ScriptText(script, directory) : [];
        if (name.Equals("cmd", StringComparison.OrdinalIgnoreCase))
            return CmdScript(arguments) is { } line ? Chained(line, directory) : [];
        return Command(name, arguments, directory);
    }

    /// <summary>One command: the script-operation rules, then what sc, reg, takeown, icacls and cmd's del and rd would change.</summary>
    private static List<Hazard> Command(string name, IReadOnlyList<string> arguments, string? directory)
    {
        var found = Hazards.Script(string.Join(' ', [name, .. arguments])).ToList();
        var lower = arguments.Select(a => a.ToLowerInvariant()).ToList();
        string? After(string option) => lower.IndexOf(option) is var i and >= 0 && i + 1 < arguments.Count ? arguments[i + 1] : null;

        switch (name.ToLowerInvariant())
        {
            // sc config <service> start= <type>; sc delete <service>
            case "sc" when lower.Count >= 2 && lower[0] == "config":
                var start = lower.IndexOf("start=") is var s and >= 0 && s + 1 < lower.Count ? lower[s + 1] : null;
                var type = start switch { "disabled" => "Disabled", "demand" => "Manual", "auto" => "Automatic", "delayed-auto" => "AutomaticDelayed", _ => null };
                if (start is not null && Hazards.Service(arguments[1], type, StepRunner.CurrentStartType(arguments[1])) is { } service)
                    found.Add(service);

                // Its program, account, type or dependencies changed: as risky as turning it off, whatever its start type.
                if (lower.Skip(2).Any(a => a is "binpath=" or "obj=" or "type=" or "depend=" or "group=") && Hazards.Service(arguments[1]) is { } changed)
                    found.Add(changed with { What = $"Changing how service {arguments[1]} runs (its program, account or dependencies): {changed.What}" });
                break;
            case "sc" when lower.Count >= 2 && lower[0] == "delete":
                if (Hazards.Service(arguments[1], "Disabled") is { } removed)
                    found.Add(removed with { What = $"Deleting service {arguments[1]}: {removed.What}" });
                break;

            // reg add <key> [/v name | /ve] [/d data]
            case "reg" when lower.Count >= 2 && lower[0] == "add":
                if (Hazards.Registry(arguments[1], After("/v"), After("/d")) is { } added)
                    found.Add(added);
                break;

            // reg delete <key> [/v name | /ve | /va]: without those flags it removes the whole subtree.
            case "reg" when lower.Count >= 2 && lower[0] == "delete":
                var valueOnly = lower.Skip(2).Any(a => a is "/v" or "/ve" or "/va");
                if ((Hazards.Registry(arguments[1], After("/v")) ?? (!valueOnly ? Hazards.CoversProtectedKey(arguments[1]) : null)) is { } deleted)
                    found.Add(deleted);
                break;

            // reg copy <src> <dest> [/s]: the destination changes, and /s replaces matching subkeys too.
            case "reg" when lower.Count >= 3 && lower[0] == "copy" && !arguments[2].StartsWith('/'):
                if ((Hazards.Registry(arguments[2], null) ?? (lower.Skip(3).Contains("/s") ? Hazards.CoversProtectedKey(arguments[2]) : null)) is { } copied)
                    found.Add(copied);
                break;

            // reg restore <key> <file>; reg load <key> <file>; reg unload <key>: each replaces or mounts at <key>.
            case "reg" when lower.Count >= 2 && lower[0] is "restore" or "load" or "unload":
                if ((Hazards.Registry(arguments[1], null) ?? Hazards.CoversProtectedKey(arguments[1])) is { } replaced)
                    found.Add(replaced);
                break;

            // reg import <file>; regedit [/s] <file>, but not regedit /e <file> [key], which exports
            case "reg" when lower.Count >= 2 && lower[0] == "import":
                found.AddRange(RegFile(arguments[1], directory));
                break;
            case "regedit" when !lower.Contains("/e"):
                found.AddRange(arguments.Where(a => !a.StartsWith('/')).SelectMany(file => RegFile(file, directory)));
                break;

            // takeown /f <path>; icacls <path> /grant|/setowner|/reset|/remove ...
            case "takeown":
                if (After("/f") is { } owned && Hazards.Path(owned) is { } ownership)
                    found.Add(ownership);
                break;
            case "icacls" when arguments.Count >= 2 && lower.Skip(1).Any(a => a.StartsWith("/grant", StringComparison.Ordinal) || a.StartsWith("/remove", StringComparison.Ordinal)
                || a.StartsWith("/inheritance:", StringComparison.Ordinal) || a is "/setowner" or "/reset" or "/deny" or "/restore" or "/setintegritylevel"):
                if (Hazards.Path(arguments[0]) is { } permissions)
                    found.Add(permissions);
                break;

            // del|erase [/f /q /s] <path>...; rd|rmdir [/s /q] <path>...
            case "del" or "erase" or "rd" or "rmdir":
                found.AddRange(Deletions(arguments.Where(a => !a.StartsWith('/')), directory));
                break;
        }

        return found;
    }

    /// <summary>What importing a .reg file would do: each key it deletes, and each value it sets or deletes.</summary>
    private static IEnumerable<Hazard> RegFile(string file, string? directory)
    {
        var path = Path.Combine(directory ?? Environment.CurrentDirectory, Expand(file));
        if (!File.Exists(path))
            yield break;

        var key = "";
        foreach (var line in File.ReadLines(path).Select(l => l.Trim()))
        {
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var deleted = line.StartsWith("[-", StringComparison.Ordinal);
                key = line[(deleted ? 2 : 1)..^1];
                if (deleted && (Hazards.Registry(key, null) ?? Hazards.CoversProtectedKey(key)) is { } removed)
                    yield return removed;
            }
            else if (RegValue().Match(line) is { Success: true } value)
            {
                var name = value.Groups["name"].Value.Replace(@"\\", @"\", StringComparison.Ordinal);
                if (Hazards.Registry(key, name, value.Groups["dword"] is { Success: true } dword ? "0x" + dword.Value : null) is { } written)
                    yield return written;
            }
        }
    }

    /// <summary>A value's line in a .reg file: "name"=data or @=data, with the number of a dword.</summary>
    [System.Text.RegularExpressions.GeneratedRegex("""^(?:@|"(?<name>(?:[^"\\]|\\.)*)")\s*=\s*(?:dword:(?<dword>[0-9a-f]+))?""", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RegValue();

    /// <summary>A path without its quotes, with $env:NAME and %NAME% expanded.</summary>
    private static string Expand(string path) => Environment.ExpandEnvironmentVariables(System.Text.RegularExpressions.Regex.Replace(
        path.Trim('"', '\''), @"\$env:(\w+)", m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value, System.Text.RegularExpressions.RegexOptions.IgnoreCase));

    /// <summary>A cmd line split into its commands at &amp;, &amp;&amp;, || and |, each checked on its own.</summary>
    private static List<Hazard> Chained(string line, string? directory) =>
        System.Text.RegularExpressions.Regex.Split(line, @"\s*(?:&&|\|\||&|\|)\s*")
            .Where(part => part.Trim().Length > 0)
            .SelectMany(part =>
            {
                var words = Words(part.Trim());
                return Command(Path.GetFileNameWithoutExtension(words[0]), words.Skip(1).ToList(), directory);
            })
            .DistinctBy(h => h.What)
            .ToList();

    /// <summary>A command line split into words, double quotes kept together.</summary>
    private static List<string> Words(string line) =>
        System.Text.RegularExpressions.Regex.Matches(line, "\"([^\"]*)\"|'([^']*)'|(\\S+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value).ToList();

    /// <summary>What cmd runs: everything after /c or /k, past cmd's own switches (/d, /q, /s, /e:on ...).</summary>
    internal static string? CmdScript(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i].Equals("/c", StringComparison.OrdinalIgnoreCase) || arguments[i].Equals("/k", StringComparison.OrdinalIgnoreCase))
                return string.Join(' ', arguments.Skip(i + 1));
            if (!arguments[i].StartsWith('/'))
                return null;
        }

        return null;
    }

    /// <summary>
    /// A PowerShell script's hazards, from its parse tree, as a pack script's: each command in it, wherever it is
    /// (after &amp;, in a pipeline or an if block), and never text inside comments or here-strings.
    /// </summary>
    private static List<Hazard> ScriptText(string script, string? directory)
    {
        var ast = System.Management.Automation.Language.Parser.ParseInput(script, out _, out _);
        var commands = ast.FindAll(node => node is System.Management.Automation.Language.CommandAst, searchNestedScriptBlocks: true)
            .Cast<System.Management.Automation.Language.CommandAst>().ToList();
        return ScriptHazards.Find("script", commands, directory)
            .Select(h => h with { What = h.What[(h.What.IndexOf(": ", h.What.IndexOf(':') + 1, StringComparison.Ordinal) + 2)..] })
            .DistinctBy(h => h.What).ToList();
    }

    /// <summary>
    /// What one command of a script would change: native commands (sc, reg, regedit, takeown, icacls, cmd /c) get the
    /// checks they get when run directly, Set-Service the core-service one, and Remove-Item the one for deleted paths.
    /// </summary>
    internal static IEnumerable<Hazard> CommandHazards(System.Management.Automation.Language.CommandAst command, string? directory)
    {
        if (command.GetCommandName() is not { } program)
            return []; // the name is computed at run time
        var name = Path.GetFileNameWithoutExtension(program).ToLowerInvariant();
        var arguments = command.CommandElements.Skip(1).SelectMany(Texts).ToList();
        return ScriptHazards.CanonicalName(name).ToLowerInvariant() switch
        {
            "sc" or "reg" or "regedit" or "takeown" or "icacls" => Command(name, arguments, directory),
            "cmd" => CmdScript(arguments) is { } line ? Chained(line, directory) : [],
            "set-service" => SetService(arguments),
            "remove-item" => Deletions(DeletedPaths(command, arguments), directory),
            _ => [],
        };
    }

    /// <summary>
    /// A command's arguments as text: strings without their quotes, parameters as -Name, and a colon-bound value
    /// (-StartupType:Disabled) as its own argument after its parameter, as if written with a space.
    /// </summary>
    private static IEnumerable<string> Texts(System.Management.Automation.Language.CommandElementAst element)
    {
        if (element is System.Management.Automation.Language.CommandParameterAst parameter)
        {
            yield return "-" + parameter.ParameterName;
            if (parameter.Argument is { } bound)
                yield return Value(bound);
            yield break;
        }

        yield return Value(element);
    }

    private static string Value(System.Management.Automation.Language.Ast element) => element switch
    {
        System.Management.Automation.Language.StringConstantExpressionAst constant => constant.Value,
        System.Management.Automation.Language.ExpandableStringExpressionAst expandable => expandable.Value,
        _ => element.Extent.Text,
    };

    /// <summary>
    /// What deleting each path would lose: your files, an app's data, Windows' own or another account's (caches and
    /// rebuildable folders are none). Relative paths are read from the command's folder; $env: and %NAME% variables
    /// are expanded, and a path computed any other way at run time can't be told, so it isn't checked.
    /// </summary>
    private static IEnumerable<Hazard> Deletions(IEnumerable<string> paths, string? directory)
    {
        var kinds = new JumpBag.Core.Insight.FolderKinds();
        foreach (var raw in paths.SelectMany(p => p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (RegistryPaths.Normalize(raw) is not null)
            {
                if ((Hazards.Registry(raw, null) ?? Hazards.CoversProtectedKey(raw)) is { } registry)
                    yield return registry;
                continue;
            }

            var path = Expand(raw); // before it's taken for a relative path
            if (path.Length == 0 || path.Contains('$'))
                continue;
            if (Hazards.Delete(Path.IsPathFullyQualified(path) ? path : Path.Combine(directory ?? Environment.CurrentDirectory, path), kinds) is { } hazard)
                yield return hazard;
        }
    }

    /// <summary>Remove-Item's parameters that take a value which isn't a path (its own and the common parameters).</summary>
    private static readonly HashSet<string> NotPathValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "-filter", "-include", "-exclude", "-stream", "-credential",
        "-erroraction", "-ea", "-warningaction", "-wa", "-informationaction", "-infa", "-progressaction", "-proga",
        "-errorvariable", "-ev", "-warningvariable", "-wv", "-informationvariable", "-iv", "-outvariable", "-ov",
        "-pipelinevariable", "-pv", "-outbuffer", "-ob",
        "-depth", "-attributes", // Get-ChildItem's
    };

    /// <summary>
    /// What a Remove-Item deletes: its own paths, or, when they come from the pipeline (Get-ChildItem X | Remove-Item,
    /// or ... | ForEach-Object { Remove-Item $_ }), the ones that the Get-ChildItem or Get-Item starting it lists.
    /// </summary>
    private static IEnumerable<string> DeletedPaths(System.Management.Automation.Language.CommandAst command, IReadOnlyList<string> arguments)
    {
        var own = RemoveItemPaths(arguments).ToList();
        if (own.Count > 0 && !own.Any(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"\$(_|PSItem)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            return own;

        // The nearest pipeline that feeds it: $_ is that one's, not an outer one's.
        for (System.Management.Automation.Language.Ast? node = command; node is not null; node = node.Parent)
        {
            if (node is not System.Management.Automation.Language.PipelineAst { PipelineElements.Count: > 1 } pipeline || pipeline.PipelineElements[0] == command)
                continue;
            return pipeline.PipelineElements[0] is System.Management.Automation.Language.CommandAst list
                && list.GetCommandName()?.ToLowerInvariant() is "get-childitem" or "gci" or "dir" or "ls" or "get-item" or "gi"
                    ? RemoveItemPaths(list.CommandElements.Skip(1).SelectMany(Texts).ToList()).DefaultIfEmpty(".").Take(1) // the second is its filter
                    : [];
        }

        return [];
    }

    /// <summary>Remove-Item's (or Get-ChildItem's) paths: its values, without the values of parameters that aren't paths.</summary>
    private static IEnumerable<string> RemoveItemPaths(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i].StartsWith('-'))
            {
                // -ErrorAction:Stop carries its value; -ErrorAction Stop takes the next argument.
                if (!arguments[i].Contains(':') && NotPathValues.Contains(arguments[i]))
                    i++;
                continue;
            }

            yield return arguments[i];
        }
    }

    private static bool IsParameterPrefix(string argument, string full, int minLength) =>
        argument.StartsWith('-') && argument.Length - 1 >= minLength && argument.Length - 1 <= full.Length
        && full.StartsWith(argument[1..], StringComparison.OrdinalIgnoreCase);

    private static bool IsSetServiceSwitch(string argument) =>
        IsParameterPrefix(argument, "PassThru", 2) || IsParameterPrefix(argument, "Verbose", 1)
        || IsParameterPrefix(argument, "Debug", 2) || IsParameterPrefix(argument, "WhatIf", 1)
        || IsParameterPrefix(argument, "Confirm", 2);

    /// <summary>Set-Service [-Name] X -StartupType Y: a core service or boot driver turned down is a hazard, as with sc.</summary>
    private static List<Hazard> SetService(IReadOnlyList<string> arguments)
    {
        string? name = null, startup = null;
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (IsParameterPrefix(argument, "Name", 1) && i + 1 < arguments.Count)
                name = arguments[++i];
            else if (IsParameterPrefix(argument, "StartupType", 4) && i + 1 < arguments.Count)
                startup = arguments[++i];
            else if (IsSetServiceSwitch(argument))
            {
                // A colon-bound switch (-PassThru:$false) was split into two items by Texts; skip only that boolean.
                if (i + 1 < arguments.Count && arguments[i + 1].ToLowerInvariant() is "$true" or "$false" or "true" or "false" or "0" or "1")
                    i++;
            }
            else if (argument.StartsWith('-') && i + 1 < arguments.Count && !arguments[i + 1].StartsWith('-'))
                i++; // another parameter and its value
            else if (argument.StartsWith('-'))
                continue;
            else
                name ??= argument; // the name is the first positional argument
        }

        if (name is null || startup is null)
            return [];
        var type = startup.ToLowerInvariant() switch
        {
            "disabled" => "Disabled",
            "manual" => "Manual",
            "automatic" => "Automatic",
            "automaticdelayedstart" => "AutomaticDelayed",
            _ => null,
        };
        return Hazards.Service(name, type, StepRunner.CurrentStartType(name)) is { } hazard ? [hazard] : [];
    }

    private enum PowerShellOptionKind { Switch, Value, Command, EncodedCommand, File, Help }

    private sealed record PowerShellOption(string Full, int MinLength, PowerShellOptionKind Kind, string[] Aliases, bool PwshOnly = false, bool WindowsOnly = false);

    // Windows PowerShell and PowerShell 7 accept -, -- or / and unambiguous prefixes (plus short aliases).
    // Ordered so longer prefixes such as settingsfile and configurationname match before shorter ones.
    private static readonly PowerShellOption[] PowerShellOptions =
    [
        new("command", 1, PowerShellOptionKind.Command, ["c"]),
        new("commandwithargs", 8, PowerShellOptionKind.Command, ["cwa"], PwshOnly: true),
        new("encodedarguments", 8, PowerShellOptionKind.Value, ["ea"]),
        new("encodedcommand", 2, PowerShellOptionKind.EncodedCommand, ["e", "ec"]),
        new("executionpolicy", 2, PowerShellOptionKind.Value, ["ep"]),
        new("file", 1, PowerShellOptionKind.File, ["f"]),
        new("help", 1, PowerShellOptionKind.Help, ["?"]),
        new("configurationfile", 14, PowerShellOptionKind.Value, [], PwshOnly: true),
        new("configurationname", 6, PowerShellOptionKind.Value, ["config"]),
        new("custompipename", 2, PowerShellOptionKind.Value, [], PwshOnly: true),
        new("importsystemmodules", 3, PowerShellOptionKind.Switch, [], WindowsOnly: true),
        new("interactive", 3, PowerShellOptionKind.Switch, ["i"], PwshOnly: true),
        new("inputformat", 3, PowerShellOptionKind.Value, ["if"], PwshOnly: true),
        new("inputformat", 1, PowerShellOptionKind.Value, ["if"], WindowsOnly: true),
        new("login", 1, PowerShellOptionKind.Switch, [], PwshOnly: true),
        new("mta", 1, PowerShellOptionKind.Switch, []),
        new("noexit", 3, PowerShellOptionKind.Switch, []),
        new("nologo", 3, PowerShellOptionKind.Switch, []),
        new("noninteractive", 4, PowerShellOptionKind.Switch, []),
        new("noprofileloadtime", 10, PowerShellOptionKind.Switch, [], PwshOnly: true),
        new("noprofile", 3, PowerShellOptionKind.Switch, []),
        new("outputformat", 1, PowerShellOptionKind.Value, ["of"]),
        new("psconsolefile", 13, PowerShellOptionKind.Value, [], WindowsOnly: true),
        new("settingsfile", 2, PowerShellOptionKind.Value, ["settings"], PwshOnly: true),
        new("sshservermode", 3, PowerShellOptionKind.Switch, ["sshs"], PwshOnly: true),
        new("sta", 1, PowerShellOptionKind.Switch, []),
        new("version", 1, PowerShellOptionKind.Value, [], WindowsOnly: true),
        new("workingdirectory", 2, PowerShellOptionKind.Value, ["wd"]),
        new("windowstyle", 1, PowerShellOptionKind.Value, ["w"]),
    ];

    private static string? PowerShellOptionName(string argument)
    {
        if (argument.StartsWith("--", StringComparison.Ordinal))
            return argument.Length > 2 ? argument[2..] : null;
        if (argument.Length > 1 && argument[0] is '-' or '/')
            return argument[1..];
        return null;
    }

    private static PowerShellOptionKind? MatchPowerShellOption(string name, bool isPwsh)
    {
        foreach (var option in PowerShellOptions)
        {
            if ((option.PwshOnly && !isPwsh) || (option.WindowsOnly && isPwsh))
                continue;
            if (option.Aliases.Any(alias => name.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                return option.Kind;
            if (name.Length >= option.MinLength && name.Length <= option.Full.Length && option.Full.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                return option.Kind;
        }

        return null;
    }

    /// <summary>
    /// The script a PowerShell command line runs: -Command's text, -EncodedCommand decoded, -File's contents (read
    /// from <paramref name="directory"/> when relative), or, after its options, the rest as a command.
    /// </summary>
    internal static string? PowerShellScript(IReadOnlyList<string> arguments, string? directory = null, bool isPwsh = false)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] == "--")
                return i + 1 < arguments.Count ? string.Join(' ', arguments.Skip(i + 1)) : null;

            if (PowerShellOptionName(arguments[i]) is not { } name || MatchPowerShellOption(name, isPwsh) is not { } kind)
                return string.Join(' ', arguments.Skip(i)); // the first word that isn't a known option starts the command

            switch (kind)
            {
                case PowerShellOptionKind.Command:
                    return string.Join(' ', arguments.Skip(i + 1));
                case PowerShellOptionKind.EncodedCommand:
                    if (i + 1 >= arguments.Count)
                        return null;
                    try
                    {
                        return Encoding.Unicode.GetString(Convert.FromBase64String(arguments[i + 1]));
                    }
                    catch (FormatException)
                    {
                        return arguments[i + 1]; // not base64: PowerShell refuses it, but check the text anyway
                    }
                case PowerShellOptionKind.File:
                    if (i + 1 >= arguments.Count || arguments[i + 1] == "-")
                        return null;
                    var path = Path.IsPathRooted(arguments[i + 1]) ? arguments[i + 1] : Path.Combine(directory ?? Environment.CurrentDirectory, arguments[i + 1]);
                    return File.Exists(path) ? File.ReadAllText(path) : null;
                case PowerShellOptionKind.Help:
                    return null;
                case PowerShellOptionKind.Value:
                    i++; // its value
                    break;
            }
        }

        return null;
    }

    /// <summary>Runs the request; each line of output goes to <paramref name="write"/>. Returns the exit reply.</summary>
    public SessionReply Run(SessionRequest request, Action<SessionReply> write)
    {
        if (string.IsNullOrWhiteSpace(request.Program))
            return new SessionReply { Type = "refused", Text = "Name the program to run." };

        // A forwarded jumpbag command applies the stops itself (diff and plan read, undo runs, run and rollback refuse).
        // Anything else may change something, and nothing does while a stop or an interrupted change waits for a person.
        var own = IsOwnForwardedCommand(request);
        if (!own && WhyStopped() is { } stopped)
            return new SessionReply { Type = "refused", Text = stopped };

        var hazards = FindHazards(request.Program, request.Arguments, request.Directory);
        if (hazards.Count > 0 && !request.Approved)
        {
            var lines = string.Join("\n", hazards.Select(h => $"HAZARD: {h}"));
            return new SessionReply { Type = "refused", Text = $"{lines}\nNothing was run. Tell the person what can go wrong and the way back, and run it again with --yes (approved = true in the exec tool) only after they agree." };
        }

        var journaled = !own;
        var commandLine = string.Join(' ', [RecipeStep.Quote(request.Program), .. request.Arguments.Select(RecipeStep.Quote)]);
        var now = DateTimeOffset.Now;
        var entry = new JournalEntry
        {
            Id = string.Create(CultureInfo.InvariantCulture, $"{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}"),
            Started = now,
            ActionId = ActionId,
            ActionVersion = "1.0.0",
            Title = commandLine.Length > 200 ? commandLine[..197] + "..." : commandLine,
            Tier = "exec",
            Irreversible = true,
            RequestedBy = request.RequestedBy,
            // argv is the exact program and arguments (command is for reading), so a recipe can run it again as it ran.
            Parameters = new Dictionary<string, string>
            {
                ["command"] = commandLine,
                ["directory"] = request.Directory ?? Environment.CurrentDirectory,
                ["argv"] = System.Text.Json.JsonSerializer.Serialize<List<string>>([request.Program, .. request.Arguments]),
            },
            Reason = "A command run with exec isn't undone by jumpbag undo; jumpbag diff and jumpbag rollback against a checkpoint put back what it changed.",
        };
        foreach (var hazard in hazards)
            entry.Record("hazard", hazard.Kind, true, $"approved: {hazard}");
        if (journaled)
            journal.Save(entry);

        var tail = new StringBuilder();
        var reading = true;
        void Emit(string type, string? text)
        {
            if (text is null)
                return;
            lock (tail)
            {
                if (!reading)
                    return; // a program it left running still writes, but the reply has gone and the pipe may be closed
                tail.AppendLine(text);
                if (tail.Length > 8000)
                    tail.Remove(0, tail.Length - 8000);
                try
                {
                    write(new SessionReply { Type = type, Text = text }); // under the lock, so no line can follow the reply
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    reading = false; // client disconnected: stop writing and let the command finish and journal its outcome
                }
            }
        }

        static string? Text(string? line) => line is null ? null : ProcessRunner.Decode(Encoding.Latin1.GetBytes(line));

        int code;
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(request.Program)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = Encoding.Latin1, // the bytes as they are, for Decode
                    StandardErrorEncoding = Encoding.Latin1,
                    WorkingDirectory = request.Directory ?? Environment.CurrentDirectory,
                },
            };
            ProcessRunner.StripAddedCurrentDirectoryFlag(process.StartInfo);
            foreach (var argument in request.Arguments)
                process.StartInfo.ArgumentList.Add(argument);
            process.OutputDataReceived += (_, e) => Emit("out", Text(e.Data));
            process.ErrorDataReceived += (_, e) => Emit("err", Text(e.Data));
            process.Start();
            process.StandardInput.Close(); // a command that asks for input gets end-of-input, not a hang
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!process.WaitForExit(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 1, MaxTimeoutSeconds))))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
                {
                    // it exited just now, or couldn't be stopped
                }

                ProcessRunner.DrainOutput(process, TimeSpan.FromSeconds(5));
                Emit("err", $"Stopped after {request.TimeoutSeconds} s (--timeout).");
                code = -1;
            }
            else
            {
                if (!ProcessRunner.DrainOutput(process, TimeSpan.FromSeconds(5))) // the rest of the output
                    Emit("err", $"{Path.GetFileName(request.Program)} finished, but a program it started is still running; its output is no longer read.");
                code = process.ExitCode;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Emit("err", $"Couldn't start {request.Program}: {ex.Message}");
            code = -1;
        }

        lock (tail)
            reading = false;
        entry.Record("run", "exit", code == 0, $"exit code {code}\n{tail}");
        entry.Finished = DateTimeOffset.Now;
        entry.Outcome = code == 0 ? Outcomes.Committed : Outcomes.Failed;
        if (journaled)
            journal.Save(entry);
        return new SessionReply { Type = "exit", Code = code, Entry = entry.Id };
    }

    /// <summary>Why nothing may run now: a safety stop, an interrupted change, or a change in progress. Null when clear.</summary>
    private string? WhyStopped()
    {
        if (journal.SafetyStop is { } stop)
            return $"A safety stop is active ({stop}): exec runs nothing until a person checks the system and runs 'jumpbag safety-stop clear'. Nothing was run.";
        try
        {
            // Marking interrupted changes needs the lock, as run and undo do. A change that is running
            // is waited for, as those do.
            using var held = journal.AcquireLock(journal.ChangeWait);
            if (journal.MarkInterrupted() is { Count: > 0 } interrupted)
                return $"{Journal.WhyBlocked(interrupted)} Nothing was run.";
        }
        catch (EngineException ex)
        {
            return $"{ex.Message} Nothing was run.";
        }

        return null;
    }

    /// <summary>
    /// A forwarded jumpbag command, checked from what will run rather than from the flag: this very program (under the
    /// dotnet host: dotnet.exe with this program's own DLL first), then one of the forwarded commands. Those journal
    /// themselves or change nothing. Anything else, flag or not, is journaled as an exec.
    /// </summary>
    public static bool IsOwnForwardedCommand(SessionRequest request)
    {
        if (!request.Forwarded || request.Program is null || Environment.ProcessPath is not { } self)
            return false;
        static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        if (!Same(request.Program, self))
            return false;

        var command = 0;
        if (JumpBag.Core.ProcessRunner.HostedDll(self) is { } dll)
        {
            if (request.Arguments.Count == 0 || !Same(request.Arguments[0], dll))
                return false;
            command = 1;
        }

        return SessionRequest.IsForwarded(request.Arguments, command);
    }
}
