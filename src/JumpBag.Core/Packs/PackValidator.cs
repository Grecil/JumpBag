using System.Text.RegularExpressions;
using JumpBag.Core.Safety;

namespace JumpBag.Core.Packs;

/// <summary>
/// Checks a pack against the safety checklist in docs/SAFETY.md. CI runs this on every pack;
/// the engine will run it again before loading a pack.
/// </summary>
public static partial class PackValidator
{
    private const int MinimumWindowsBuild = 10240; // Windows 10, version 1507
    private const int MinDeadmanSeconds = 15;
    private const int MaxDeadmanSeconds = 600;


    [GeneratedRegex(@"^[a-z][a-z0-9-]*$")]
    private static partial Regex PackNameRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9-]*(\.[a-z0-9][a-z0-9-]*)+$")]
    private static partial Regex ActionIdRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVerRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9_]*$")]
    private static partial Regex ParamNameRegex();

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9]*-[A-Za-z0-9]+|[A-Za-z0-9_.-]+\.exe)$")]
    private static partial Regex CommandRegex();

    [GeneratedRegex(@"^(?<file>[A-Za-z0-9_.-]+\.ps1)#(?<function>[A-Za-z][A-Za-z0-9-]*)$")]
    private static partial Regex ScriptRefRegex();

    internal const string DuplicateKeyCode = "yaml.duplicate-key";
    private const string UnknownParameterCode = "action.unknown-parameter";
    private const string LeadingZeroCode = "action.leading-zero";

    /// <summary>
    /// Whether this error keeps a pack from loading. Round-trip coverage is how a pack is tested, not whether it's
    /// safe to run. The other three are mistakes that earlier versions didn't report, in packs that worked with them.
    /// </summary>
    public static bool KeepsFromLoading(ValidationIssue issue) =>
        issue.Severity == Severity.Error && !issue.Code.StartsWith("roundtrip.", StringComparison.Ordinal)
        && issue.Code is not (DuplicateKeyCode or UnknownParameterCode or LeadingZeroCode);

    public static ValidationReport Validate(string packDirectory)
    {
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packDirectory));
        var issues = new List<ValidationIssue>();
        var packFile = Path.Combine(dir, "pack.yaml");

        if (!File.Exists(packFile))
        {
            issues.Add(Error("pack.missing", dir, "No pack.yaml found in the pack folder."));
            return new ValidationReport(dir, null, 0, issues);
        }

        var pack = YamlLoader.Load<PackManifest>(packFile, issues);
        if (pack is null)
            return new ValidationReport(dir, null, 0, issues);

        pack.Normalize();
        ValidatePack(pack, dir, packFile, issues);

        var actionsDir = Path.Combine(dir, "actions");
        string[] actionFiles = [];
        if (Directory.Exists(actionsDir))
        {
            actionFiles = Directory.GetFiles(actionsDir, "*.yaml").Order(StringComparer.Ordinal).ToArray();
            foreach (var file in Directory.GetFiles(actionsDir, "*.yml"))
                issues.Add(Error("file.extension", file, "Use the .yaml extension for action manifests."));
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var usesScripts = false;
        var loaded = new List<ActionManifest>();
        foreach (var file in actionFiles)
        {
            var action = YamlLoader.Load<ActionManifest>(file, issues);
            if (action is null)
                continue;

            action.Normalize();
            usesScripts |= !action.IsDeclarative;
            ValidateAction(action, pack.Name, actionsDir, file, seenIds, issues);
            loaded.Add(action);
        }

        if (loaded.Count > 0)
            ValidateRoundTrips(dir, loaded, issues);

        // Watcher rules: the same checks the watcher applies when it loads them.
        var rulesDir = Path.Combine(dir, "rules");
        if (Directory.Exists(rulesDir))
        {
            var ruleIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.GetFiles(rulesDir, "*.yaml").Order(StringComparer.Ordinal))
            {
                if (YamlLoader.Load<JumpBag.Core.Watcher.WatchRule>(file, issues) is not { } rule)
                    continue;
                foreach (var problem in rule.Problems(pack.Name))
                    issues.Add(Error("rule.invalid", file, problem));
                if (!ruleIds.Add(rule.Id))
                    issues.Add(Error("rule.duplicate", file, $"The rule id {rule.Id} is used twice in this pack."));
            }
        }

        // Declarative tweaks are tested once, in the core; packs with scripts test their own scripts.
        if (usesScripts)
            ValidateTestsExist(dir, issues);

        return new ValidationReport(dir, pack.Name, actionFiles.Length, issues);
    }

    private static void ValidatePack(PackManifest pack, string dir, string file, List<ValidationIssue> issues)
    {
        var folderName = Path.GetFileName(dir);
        if (!PackNameRegex().IsMatch(pack.Name))
            issues.Add(Error("pack.name", file, $"Pack name '{pack.Name}' must be lowercase letters, digits and dashes, starting with a letter."));
        else if (!string.Equals(folderName, pack.Name, StringComparison.Ordinal))
            issues.Add(Error("pack.folder", file, $"Pack folder '{folderName}' must match the pack name '{pack.Name}'."));

        if (!SemVerRegex().IsMatch(pack.Version))
            issues.Add(Error("pack.version", file, $"Version '{pack.Version}' must be a semantic version such as 1.0.0."));

        if (string.IsNullOrWhiteSpace(pack.Title))
            issues.Add(Error("pack.title", file, "A title is required."));

        if (pack.Maintainers.Count == 0 || pack.Maintainers.Any(string.IsNullOrWhiteSpace))
            issues.Add(Error("pack.maintainers", file, "List at least one maintainer."));

        if (pack.MinWindowsBuild < MinimumWindowsBuild)
            issues.Add(Error("pack.min-build", file, $"min_windows_build must be a Windows 10 or 11 build number ({MinimumWindowsBuild} or later)."));
    }

    private static void ValidateAction(
        ActionManifest action,
        string packName,
        string actionsDir,
        string file,
        HashSet<string> seenIds,
        List<ValidationIssue> issues)
    {
        // Identity
        if (!ActionIdRegex().IsMatch(action.Id))
        {
            issues.Add(Error("action.id", file, $"Action id '{action.Id}' must be dotted lowercase segments, such as '{packName}.area.verb'."));
        }
        else if (!action.Id.StartsWith(packName + ".", StringComparison.Ordinal))
        {
            issues.Add(Error("action.id-prefix", file, $"Action id '{action.Id}' must start with the pack name '{packName}.'."));
        }
        else
        {
            var expectedFile = action.Id[(packName.Length + 1)..] + ".yaml";
            if (!string.Equals(Path.GetFileName(file), expectedFile, StringComparison.Ordinal))
                issues.Add(Error("action.file-name", file, $"The manifest for '{action.Id}' must be named '{expectedFile}'."));
        }

        if (action.Id.Length > 0 && !seenIds.Add(action.Id))
            issues.Add(Error("action.id-duplicate", file, $"Action id '{action.Id}' is used more than once in this pack."));

        if (!SemVerRegex().IsMatch(action.Version))
            issues.Add(Error("action.version", file, $"Version '{action.Version}' must be a semantic version such as 1.0.0."));

        if (string.IsNullOrWhiteSpace(action.Title))
            issues.Add(Error("action.title", file, "A title is required."));

        // Tier, elevation, reboot
        if (action.Tier == "never")
            issues.Add(Error("action.tier-never", file, "'never' isn't a tier: risky changes are hazards the engine names in the plan (see docs/SAFETY.md)."));
        else
            RequireOneOf(action.Tier, Vocabulary.Tiers, "action.tier", "tier", file, issues);

        RequireOneOf(action.Elevation, Vocabulary.Elevation, "action.elevation", "elevation", file, issues);
        RequireOneOf(action.Reboot, Vocabulary.Reboot, "action.reboot", "reboot", file, issues);

        // Areas and allowed commands
        if (action.Touches.Count == 0)
            issues.Add(Error("action.touches", file, "Declare the areas the action changes in touches."));

        foreach (var area in action.Touches.Where(area => !Vocabulary.Areas.Contains(area)))
            issues.Add(Error("action.touches", file, $"Unknown area '{area}'. Known areas: {Join(Vocabulary.Areas)}."));

        if (action.Applies is { } applies && !Vocabulary.Applies.Contains(applies))
            issues.Add(Error("action.applies", file, $"applies '{applies}' must be one of: {Join(Vocabulary.Applies)}."));

        // commands documents what the scripts run (the plan shows it); it doesn't limit them.
        foreach (var command in action.Commands.Where(command => !CommandRegex().IsMatch(command)))
            issues.Add(Error("action.commands", file, $"'{command}' is not a cmdlet name (Verb-Noun) or an .exe name."));

        // Parameters
        foreach (var (name, spec) in action.Params)
        {
            if (!ParamNameRegex().IsMatch(name))
                issues.Add(Error("action.param-name", file, $"Parameter name '{name}' must be lowercase letters, digits and underscores."));

            if (spec is null || !Vocabulary.ParamTypes.Contains(spec.Type ?? ""))
                issues.Add(Error("action.param-type", file, $"Parameter '{name}' needs a type: {Join(Vocabulary.ParamTypes)}."));
            else if (spec.Values is not null && (spec.Type != "string" || spec.Values.Count == 0))
                issues.Add(Error("action.param-values", file, $"Parameter '{name}': values lists only work on string parameters and need at least one value."));
        }

        // Steps
        ValidateSteps(action.Preconditions, Vocabulary.Preconditions, "preconditions", actionsDir, file, issues, action.Params.Keys);
        ValidateSteps(action.Warnings, Vocabulary.Warnings, "warnings", actionsDir, file, issues, action.Params.Keys);
        ValidateSteps(action.Capture, Vocabulary.CaptureProviders, "capture", actionsDir, file, issues, action.Params.Keys);
        ValidateSteps(action.Verify, Vocabulary.Checks, "verify", actionsDir, file, issues, action.Params.Keys);
        ValidateSteps(action.State, Vocabulary.Checks, "state", actionsDir, file, issues, action.Params.Keys);

        if (action.Recipe is { } recipe && !Vocabulary.RecipeKinds.Contains(recipe))
            issues.Add(Error("action.recipe", file, $"recipe '{recipe}' must be one of: {Join(Vocabulary.RecipeKinds)}."));
        if (action.State.Count > 0 && action.RecipeKind != "setting")
            issues.Add(Error("action.state", file, "state checks are for settings a recipe keeps; a one-off or temporary action has none."));
        if (action.SettingKey is { } key)
        {
            if (action.RecipeKind != "setting")
                issues.Add(Error("action.setting-key", file, "setting_key is for settings a recipe keeps; a one-off or temporary action has none."));
            foreach (var name in key.Where(k => !action.Params.ContainsKey(k)))
                issues.Add(Error("action.setting-key", file, $"setting_key names '{name}', which isn't one of the action's parameters."));
        }
        else if (action.Id.EndsWith(".set", StringComparison.Ordinal) && action.RecipeKind == "setting" && action.Params.Count > 0)
        {
            // Without it every parameter counts, the value too: a replaced value stays in a recipe, and drift reports it.
            issues.Add(Warning("action.setting-key", file, "A .set action replaces a value: say which parameters name the setting with setting_key ([] when it has one setting)."));
        }

        if (action.SetWslConfig is not null)
        {
            ValidateDeclarativeWslConfig(action, file, issues);
        }
        else if (action.SetAudioDefault is not null)
        {
            ValidateDeclarativeAudio(action, file, issues);
        }
        else if (action.SetDisplay is not null)
        {
            ValidateDeclarativeDisplay(action, file, issues);
        }
        else if (action.SetRegistry.Count > 0)
        {
            ValidateDeclarativeRegistry(action, file, issues);
        }
        else
        {
            ValidateScriptedChange(action, actionsDir, file, issues);
        }

        ValidateDeadman(action, file, issues);
        ValidateBootTrial(action, actionsDir, file, issues);
    }

    /// <summary>
    /// A change to the boot entry is tried once: its apply function must call Start-BootTrial, so the next restart
    /// falls back to the old entry if Windows doesn't start with the change.
    /// </summary>
    private static void ValidateBootTrial(ActionManifest action, string actionsDir, string file, List<ValidationIssue> issues)
    {
        if (!action.Touches.Contains("boot"))
            return;
        if (action.Apply is not { } apply || ScriptRefRegex().Match(apply) is not { Success: true } match
            || FunctionText(Path.Combine(actionsDir, match.Groups["file"].Value), match.Groups["function"].Value) is not { } body
            || !body.Contains("Start-BootTrial", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(Error("action.boot-trial", file,
                "Actions that touch boot must call Start-BootTrial in their apply function, so the change is tried once and a restart that fails falls back to the old entry. Boot menu changes (timeout, default entry) touch boot-menu instead."));
        }
    }

    /// <summary>A function's text, from its definition to the next one; null when the script or function isn't there.</summary>
    private static string? FunctionText(string scriptPath, string function)
    {
        if (!File.Exists(scriptPath))
            return null;
        var text = File.ReadAllText(scriptPath);
        var start = new Regex($@"(?im)^\s*function\s+{Regex.Escape(function)}(?=[\s{{(]|$)").Match(text);
        if (!start.Success)
            return null;
        var next = new Regex(@"(?im)^\s*function\s+").Match(text, start.Index + start.Length);
        return text[start.Index..(next.Success ? next.Index : text.Length)];
    }

    /// <summary>
    /// A declarative display change: the core captures, applies, verifies and restores. A display can go black
    /// while Windows still counts it as attached, so only a person can confirm it worked: display_confirmed.
    /// </summary>
    private static void ValidateDeclarativeDisplay(ActionManifest action, string file, List<ValidationIssue> issues)
    {
        var change = action.SetDisplay!;
        if (action.Apply is not null || action.Rollback is not null || action.Capture.Count > 0 || action.Verify.Count > 0 || action.SetRegistry.Count > 0 || action.SetWslConfig is not null)
            issues.Add(Error("action.set-display", file, "set_display does its own capture, apply, verify and rollback; don't combine it with those keys or set_registry."));
        if (action.Irreversible)
            issues.Add(Error("action.set-display", file, "set_display changes are always reversible; remove irreversible."));
        if (!action.Touches.Contains("display"))
            issues.Add(Error("action.touches", file, "Actions with set_display must list display in touches."));
        if (string.IsNullOrWhiteSpace(change.Display))
            issues.Add(Error("action.set-display", file, "set_display.display is required (usually $display)."));
        if ((change.RefreshHz is null) == (change.Hdr is null))
            issues.Add(Error("action.set-display", file, "set_display changes exactly one setting: refresh_hz or hdr."));
        if (change.Hdr is { } hdr && !hdr.StartsWith('$') && hdr is not ("on" or "off"))
            issues.Add(Error("action.set-display", file, "set_display.hdr must be on, off, or a parameter."));
        if (action.Deadman is { } deadman && deadman.Check != "display_confirmed")
            issues.Add(Error("action.deadman-check", file, "Display changes need deadman.check: display_confirmed. A display can go black while Windows still counts it as attached; only the person in front of it can tell."));
    }

    private static void ValidateDeclarativeWslConfig(ActionManifest action, string file, List<ValidationIssue> issues)
    {
        var change = action.SetWslConfig!;
        if (action.Apply is not null || action.Rollback is not null || action.Capture.Count > 0 || action.Verify.Count > 0 || action.SetRegistry.Count > 0 || action.SetDisplay is not null || action.SetAudioDefault is not null)
            issues.Add(Error("action.set-wsl-config", file, "set_wsl_config does its own capture, apply, verify and rollback; don't combine it with those keys."));
        if (action.Irreversible)
            issues.Add(Error("action.set-wsl-config", file, "set_wsl_config changes are always reversible; remove irreversible."));
        if (!action.Touches.Contains("wsl"))
            issues.Add(Error("action.touches", file, "Actions with set_wsl_config must list wsl in touches."));
        if (string.IsNullOrWhiteSpace(change.Key))
            issues.Add(Error("action.set-wsl-config", file, "set_wsl_config.key is required (usually $key)."));
        else if (!change.Key.StartsWith('$') && JumpBag.Core.Virtualization.WslConfigFile.Known.FirstOrDefault(s => s.Key.Equals(change.Key, StringComparison.OrdinalIgnoreCase)) is not { Writable: true })
            issues.Add(Error("action.set-wsl-config", file, $"set_wsl_config.key '{change.Key}' isn't a setting packs may write."));
        if (action.Applies is not "wsl-restart")
            issues.Add(Error("action.applies", file, "WSL reads .wslconfig when it starts: set applies: wsl-restart."));
    }

    private static void ValidateDeclarativeAudio(ActionManifest action, string file, List<ValidationIssue> issues)
    {
        var change = action.SetAudioDefault!;
        if (action.Apply is not null || action.Rollback is not null || action.Capture.Count > 0 || action.Verify.Count > 0 || action.SetRegistry.Count > 0 || action.SetDisplay is not null || action.SetWslConfig is not null)
            issues.Add(Error("action.set-audio-default", file, "set_audio_default does its own capture, apply, verify and rollback; don't combine it with those keys."));
        if (action.Irreversible)
            issues.Add(Error("action.set-audio-default", file, "set_audio_default changes are always reversible; remove irreversible."));
        if (!action.Touches.Contains("audio"))
            issues.Add(Error("action.touches", file, "Actions with set_audio_default must list audio in touches."));
        if (string.IsNullOrWhiteSpace(change.Device))
            issues.Add(Error("action.set-audio-default", file, "set_audio_default.device is required (usually $device)."));
        if (!change.Direction.StartsWith('$') && change.Direction is not ("playback" or "recording"))
            issues.Add(Error("action.set-audio-default", file, "set_audio_default.direction must be playback, recording, or a parameter."));
        if (!change.Role.StartsWith('$') && change.Role is not ("all" or "apps" or "calls"))
            issues.Add(Error("action.set-audio-default", file, "set_audio_default.role must be all, apps, calls, or a parameter."));
    }

    /// <summary>A declarative tweak: the core does capture, write, verify and restore, so scripts aren't allowed.</summary>
    private static void ValidateDeclarativeRegistry(ActionManifest action, string file, List<ValidationIssue> issues)
    {
        if (action.Apply is not null || action.Rollback is not null || action.Capture.Count > 0 || action.Verify.Count > 0)
            issues.Add(Error("action.set-registry", file, "set_registry does its own capture, apply, verify and rollback; don't combine it with those keys."));

        if (action.Irreversible)
            issues.Add(Error("action.set-registry", file, "set_registry tweaks are always reversible; remove irreversible."));

        if (!action.Touches.Contains("registry"))
            issues.Add(Error("action.touches", file, "Actions with set_registry must list registry in touches."));

        for (var i = 0; i < action.SetRegistry.Count; i++)
        {
            var write = action.SetRegistry[i];
            var where = $"set_registry[{i}]";
            if (write is null)
            {
                issues.Add(Error("action.set-registry", file, $"{where} is empty."));
                continue;
            }

            // A parameter's value is known only when the action is planned.
            static bool HasParameter(string? text) => text is not null && (text.StartsWith('$') || text.Contains("${", StringComparison.Ordinal));
            foreach (var text in new[] { write.Path, write.Name, write.Type, write.Value })
            {
                ValidateParameterReferences(text ?? "", where, file, issues, action.Params.Keys);
                foreach (var name in ParameterNames(text ?? "").Where(name => !action.Params.ContainsKey(name)))
                    issues.Add(Error(UnknownParameterCode, file, $"{where}: '{text}' names '{name}', which isn't a parameter of this action."));
            }

            if (RegistryPaths.Normalize(write.Path ?? "") is not { } path)
            {
                if (!HasParameter(write.Path))
                    issues.Add(Error("action.set-registry", file, $"{where}: '{write.Path}' is not a supported registry path. Use HKCU:\\... or HKLM:\\..."));
            }
            else if (path.StartsWith("HKLM", StringComparison.Ordinal) && action.Elevation != "required")
                issues.Add(Error("action.elevation", file, $"{where} writes HKLM, so elevation must be required."));
            else if ($@"{path}\".Contains(@"\Policies\", StringComparison.OrdinalIgnoreCase) && action.Elevation != "required")
                issues.Add(Error("action.elevation", file, $"{where} writes a policy key, which only administrators can write under HKCU too, so elevation must be required."));

            if (string.IsNullOrEmpty(write.Name))
                issues.Add(Error("action.set-registry", file, $"{where}: name is required (use (default) for a key's default value)."));

            if (HasParameter(write.Type))
                continue;
            if (!Vocabulary.RegistryTypes.Contains(write.Type ?? ""))
                issues.Add(Error("action.set-registry", file, $"{where}: type must be one of: {Join(Vocabulary.RegistryTypes)}."));
            else if (!HasParameter(write.Value) && !RegistryValueMatchesType(write.Type!, write.Value ?? ""))
                issues.Add(Error("action.set-registry", file, $"{where}: '{write.Value}' is not a valid {write.Type} value."));
            else if (!HasParameter(write.Value) && HasLeadingZero(write.Type!, write.Value ?? ""))
                issues.Add(Error(LeadingZeroCode, file, $"{where}: write '{write.Value}' without leading zeros."));
        }
    }

    /// <summary>The parameters a set_registry text names, read as the engine reads them when it fills them in.</summary>
    private static IEnumerable<string> ParameterNames(string text) =>
        text.Length > 1 && text[0] == '$' && text[1] != '{' ? [text[1..]] : BracedParameter().Matches(text).Select(m => m.Groups[1].Value);

    /// <summary>A number written as 007 or -0. It reads back as 7 or 0, so the check after the write would fail.</summary>
    internal static bool HasLeadingZero(string type, string value) => type is "DWord" or "QWord" or "Binary" && LeadingZero().IsMatch(value);

    [GeneratedRegex(@"(^|,)(-?0[0-9]|-0)")]
    private static partial Regex LeadingZero();

    [GeneratedRegex(@"\$\{([a-z][a-z0-9_]*)\}")]
    private static partial Regex BracedParameter();

    /// <summary>Whether a value has the form its type is written in. A plus sign isn't one: the value reads back without it.</summary>
    internal static bool RegistryValueMatchesType(string type, string value) => type switch
    {
        "DWord" or "QWord" when value.StartsWith('+') => false,
        "DWord" => int.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _),
        "QWord" => long.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _),
        "Binary" => value.Length > 0 && value.Split(',').All(b => byte.TryParse(b, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)),
        _ => true,
    };

    private static void ValidateScriptedChange(ActionManifest action, string actionsDir, string file, List<ValidationIssue> issues)
    {
        if (action.Apply is null)
            issues.Add(Error("action.apply", file, "apply is required."));
        else
            ValidateScriptRef(action.Apply, "apply", actionsDir, file, issues);

        if (action.Verify.Count == 0)
            issues.Add(Error("action.verify", file, "Declare at least one verify check. A failed check triggers rollback."));

        // Reversibility
        if (action.Irreversible)
        {
            if (string.IsNullOrWhiteSpace(action.IrreversibleReason))
                issues.Add(Error("action.irreversible-reason", file, "Irreversible actions must explain why in irreversible_reason."));

            if (action.Tier == "auto-undo")
                issues.Add(Error("action.irreversible-tier", file, "An irreversible action cannot use the auto-undo tier. Use confirm, or auto for regenerable files only."));

            if (action.Tier == "auto" && action.Touches.Any(area => !Vocabulary.RegenerableAreas.Contains(area)))
                issues.Add(Error("action.irreversible-tier", file, "Only clearing regenerable data (touches: files or caches, such as temp files or the DNS cache) can be irreversible at the auto tier."));

            if (action.Rollback is not null)
                issues.Add(Warning("action.rollback-ignored", file, "rollback is ignored for irreversible actions."));
        }
        else
        {
            if (action.Capture.Count == 0)
                issues.Add(Error("action.capture", file, "Reversible actions must capture state before apply (capture)."));

            if (action.Rollback is not null)
                ValidateScriptRef(action.Rollback, "rollback", actionsDir, file, issues);
            else if (!action.RestoredByEngine)
                issues.Add(Error("action.rollback", file, "Reversible actions need a rollback, or irreversible: true with a reason."));
        }
    }

    private static void ValidateDeadman(ActionManifest action, string file, List<ValidationIssue> issues)
    {
        var riskyAreas = action.Touches.Where(Vocabulary.DeadmanAreas.Contains).ToList();
        if (riskyAreas.Count > 0 && action.Deadman is null)
        {
            issues.Add(Error("action.deadman", file,
                $"Actions that touch {string.Join(", ", riskyAreas)} need a deadman block, so the engine reverts them on its own if the machine becomes unreachable or unusable."));
        }

        if (action.Deadman is { } deadman)
        {
            if (deadman.WindowSeconds is < MinDeadmanSeconds or > MaxDeadmanSeconds)
                issues.Add(Error("action.deadman-window", file, $"deadman.window_s must be between {MinDeadmanSeconds} and {MaxDeadmanSeconds} seconds."));

            if (!Vocabulary.DeadmanChecks.Contains(deadman.Check ?? ""))
            {
                issues.Add(Error("action.deadman-check", file,
                    $"deadman.check must be one of {string.Join(", ", Vocabulary.DeadmanChecks.Order(StringComparer.Ordinal))}: built-in checks that take no arguments, because the switch runs without pack code or the model and passes none."));
            }
        }
    }

    /// <summary>Every string in a step's arguments, however deeply nested.</summary>
    private static IEnumerable<string> Strings(object? value) => value switch
    {
        string text => [text],
        IDictionary<object, object> map => map.Values.SelectMany(Strings),
        IDictionary<string, object?> map => map.Values.SelectMany(Strings),
        System.Collections.IEnumerable list => list.Cast<object?>().SelectMany(Strings),
        _ => [],
    };

    [GeneratedRegex(@"\$(?!\{)[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex UnbracedParameter();

    [GeneratedRegex(@"^\$[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex WholeParameter();

    private static void ValidateSteps(
        List<Dictionary<string, object?>> steps,
        IReadOnlySet<string> known,
        string section,
        string actionsDir,
        string file,
        List<ValidationIssue> issues,
        IEnumerable<string> parameters)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var where = $"{section}[{i}]";

            if (step is null || step.Count != 1)
            {
                issues.Add(Error($"action.{section}", file, $"{where} must have exactly one key: the name of a built-in step, or script."));
                continue;
            }

            var (name, value) = step.First();
            foreach (var text in Strings(value))
                ValidateParameterReferences(text, where, file, issues, parameters);

            if (!known.Contains(name))
            {
                issues.Add(Error($"action.{section}", file, $"{where}: unknown name '{name}'. Known names: {Join(known)}."));
            }
            else if (name == "script")
            {
                if (value is string reference)
                    ValidateScriptRef(reference, where, actionsDir, file, issues);
                else
                    issues.Add(Error("action.script-ref", file, $"{where}: script must be a reference such as 'name.ps1#Function'."));
            }
        }
    }

    /// <summary>
    /// "$name" works only as the whole value; inside a longer string the engine replaces only "${name}", so
    /// "...\$exe" would stay as written (found in review: a plan named the hazard on the key "\$exe"). Only
    /// the action's own parameters count: C:\$Recycle.Bin or $Windows.~BT are folders, not references.
    /// </summary>
    private static void ValidateParameterReferences(string text, string where, string file, List<ValidationIssue> issues, IEnumerable<string> parameters)
    {
        if (WholeParameter().IsMatch(text))
            return;
        foreach (Match bare in UnbracedParameter().Matches(text))
        {
            if (parameters.Contains(bare.Value[1..], StringComparer.Ordinal))
                issues.Add(Error("action.parameter-reference", file, $"{where}: '{bare.Value}' inside '{text}' isn't replaced; write ${{{bare.Value[1..]}}} there."));
        }
    }

    private static void ValidateScriptRef(string reference, string field, string actionsDir, string file, List<ValidationIssue> issues)
    {
        var match = ScriptRefRegex().Match(reference);
        if (!match.Success)
        {
            issues.Add(Error("action.script-ref", file, $"{field}: '{reference}' must look like 'name.ps1#Function', with the script in the actions folder."));
            return;
        }

        var scriptName = match.Groups["file"].Value;
        var scriptPath = Path.Combine(actionsDir, scriptName);
        if (!File.Exists(scriptPath))
        {
            issues.Add(Error("action.script-missing", file, $"{field}: script '{scriptName}' was not found in the actions folder."));
            return;
        }

        var function = match.Groups["function"].Value;
        var definition = new Regex($@"(?im)^\s*function\s+{Regex.Escape(function)}(?=[\s{{(]|$)");
        if (!definition.IsMatch(File.ReadAllText(scriptPath)))
            issues.Add(Error("action.script-function", file, $"{field}: function '{function}' is not defined in {scriptName}."));
    }

    /// <summary>
    /// Every reversible action is run for real, then undone, on a disposable machine ('jumpbag pack roundtrip').
    /// Ones without required parameters run as they are; the rest need a case in tests/roundtrip.yaml, or a
    /// skip saying why they can't run there.
    /// </summary>
    private static void ValidateRoundTrips(string dir, List<ActionManifest> actions, List<ValidationIssue> issues)
    {
        var path = Path.Combine(dir, "tests", "roundtrip.yaml");
        var file = RoundTripFile.Load(dir, issues) ?? new RoundTripFile();
        var byId = actions.ToDictionary(a => a.Id, StringComparer.Ordinal);

        foreach (var c in file.Cases)
        {
            if (!byId.TryGetValue(c.Action, out var action))
            {
                issues.Add(Error("roundtrip.unknown", path, $"Case for '{c.Action}', which isn't an action in this pack."));
                continue;
            }

            foreach (var name in c.Params.Keys.Where(k => !action.Params.ContainsKey(k)))
                issues.Add(Error("roundtrip.param", path, $"{c.Action} has no parameter '{name}'."));
            foreach (var name in action.Params.Where(p => p.Value.Required && !c.Params.ContainsKey(p.Key)).Select(p => p.Key))
                issues.Add(Error("roundtrip.param", path, $"The case for {c.Action} leaves out its required parameter '{name}'."));
        }

        foreach (var s in file.Skip)
        {
            if (!byId.ContainsKey(s.Action))
                issues.Add(Error("roundtrip.unknown", path, $"Skip for '{s.Action}', which isn't an action in this pack."));
            if (string.IsNullOrWhiteSpace(s.Reason))
                issues.Add(Error("roundtrip.reason", path, $"Say why {s.Action} can't be run on a disposable machine."));
        }

        foreach (var action in actions.Where(a => !a.Irreversible && a.Params.Values.Any(p => p.Required)))
        {
            if (!file.Cases.Any(c => c.Action == action.Id) && !file.Skip.Any(s => s.Action == action.Id))
            {
                issues.Add(Error("roundtrip.missing", path,
                    $"{action.Id} needs parameters, so it isn't run for real automatically. Add a case with its parameters to tests/roundtrip.yaml, or a skip with the reason it can't run on a disposable machine."));
            }
        }
    }

    private static void ValidateTestsExist(string dir, List<ValidationIssue> issues)
    {
        var testsDir = Path.Combine(dir, "tests");
        var hasTests = Directory.Exists(testsDir)
            && Directory.EnumerateFiles(testsDir, "*.Tests.ps1", SearchOption.AllDirectories).Any();

        if (!hasTests)
            issues.Add(Error("pack.tests", dir, "Packs with actions need Pester tests (tests/*.Tests.ps1) that run apply, verify and rollback."));
    }

    private static void RequireOneOf(string value, IReadOnlySet<string> allowed, string code, string field, string file, List<ValidationIssue> issues)
    {
        if (!allowed.Contains(value))
            issues.Add(Error(code, file, $"{field} '{value}' must be one of: {Join(allowed)}."));
    }

    private static string Join(IEnumerable<string> values) => string.Join(", ", values.Order(StringComparer.Ordinal));

    private static ValidationIssue Error(string code, string file, string message) => new(Severity.Error, code, file, message);

    private static ValidationIssue Warning(string code, string file, string message) => new(Severity.Warning, code, file, message);
}
