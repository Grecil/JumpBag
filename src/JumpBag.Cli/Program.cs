using System.Reflection;
using JumpBag.Core.Insight;
using JumpBag.Core.Packs;

JumpBag.Core.ProcessRunner.DisableCurrentDirectorySearch();
return Cli.Run(args, Console.Out, Console.Error);

internal static class Cli
{
    private static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        // A copy setup didn't install (winget's, after winget upgrade) says when the clients still use another version.
        if (args is not ["setup", ..] && JumpBag.Core.Setup.InstallLayout.UpgradeNote(Version) is { } note)
            stderr.WriteLine(note);

        // Before anything runs. What follows exec's -- is another program's.
        if (args is [var command, .., "--help" or "-h"] && (command != "exec" || args.Length == 2))
            return HelpFor(command, stdout);

        // With a session open, commands that need administrator rights to see or change everything go through it:
        // the same command, run by the broker with its rights, in this folder. Another agent's session is no reason to stop.
        if (JumpBag.Engine.Session.SessionRequest.IsForwarded(args) && !Elevation.IsElevated() && JumpBag.Engine.Session.SessionClient.Open() is { } session)
        {
            if (session.WhyNotMine() is not { } why)
                return SessionCommands.Forward(args, stdout, stderr);
            stderr.WriteLine($"{why} So this command runs without administrator rights.");
        }

        (stdout, stderr) = (SuggestionWriter.For(args, stdout), SuggestionWriter.For(args, stderr));
        switch (args)
        {
            case []:
                PrintHelp(stderr);
                return 2;

            case ["help", var topic]:
                return HelpFor(topic, stdout);

            case ["help" or "--help" or "-h", ..]:
                PrintHelp(stdout);
                return 0;

            case ["version" or "--version", ..]:
                stdout.WriteLine(Version);
                return 0;

            case ["pack", "validate", .. var paths] when paths.Length > 0:
                return ValidatePacks(paths, stdout, stderr);

            case ["pack", "roundtrip", var packsRoot, .. var rest]:
                return RoundTrips(packsRoot, rest, stdout, stderr);

            case ["snapshot", .. var options]:
                return TakeSnapshot(options, stdout, stderr);

            case ["actions" or "plan" or "run" or "undo" or "journal" or "safety-stop", .. var rest]:
                return ActionCommands.Run(args[0], rest, stdout, stderr);

            case ["checkpoint" or "capture" or "diff" or "rollback", .. var rest]:
                return CheckpointCommands.Run(args[0], rest, stdout, stderr);

            case ["recipe", .. var rest]:
                return RecipeCommands.Run(rest, stdout, stderr);

            case ["session", .. var rest]:
                return SessionCommands.Session(rest, stdout, stderr);

            case ["exec", .. var rest]:
                return SessionCommands.Exec(rest, stdout, stderr);

            case ["boot", "status", .. var rest] when rest is [] or ["--journal", _]:
            {
                var journal = rest is ["--journal", var folder] ? Path.GetFullPath(folder) : JumpBag.Engine.Journal.DefaultDirectory;
                JumpBag.Engine.BootTrialState? trial;
                try
                {
                    trial = JumpBag.Engine.BootTrial.Pending(journal);
                }
                catch (InvalidOperationException ex)
                {
                    stderr.WriteLine(ex.Message);
                    return 1;
                }

                if (trial is null)
                {
                    stdout.WriteLine("No boot change is waiting for a restart.");
                    return 0;
                }

                var running = "";
                try
                {
                    running = JumpBag.Engine.BootTrial.CurrentEntry();
                }
                catch (InvalidOperationException)
                {
                }

                stdout.WriteLine(JumpBag.Engine.BootTrial.Describe(trial, running));
                return 0;
            }

            case ["boot", "settle", .. var rest] when rest is [] or ["--journal", _]:
            {
                // Run by the trial's SYSTEM task two minutes after Windows starts, or by hand.
                var journal = rest is ["--journal", var folder] ? Path.GetFullPath(folder) : JumpBag.Engine.Journal.DefaultDirectory;

                // By hand, elevated: the same check as journal settle. The task's own run (as SYSTEM) isn't checked: the
                // elevated run that armed the trial already was.
                if (ActionCommands.Elevated && !System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem
                    && JumpBag.Core.Safety.OtherWriters.Refusal(ActionCommands.DefaultPacksRoot(), journal) is { } why)
                {
                    stderr.WriteLine(why);
                    return 1;
                }

                try
                {
                    stdout.WriteLine(JumpBag.Engine.BootTrial.Settle(journal) ?? "No boot change was waiting.");
                    return 0;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JumpBag.Engine.EngineException)
                {
                    stderr.WriteLine(ex.Message);
                    return 1;
                }
            }

            case ["registry", var registryPath, .. var rest]:
            {
                string? value = null;
                int depth = 0;
                var view32 = false;
                for (var i = 0; i < rest.Length; i++)
                {
                    switch (rest[i])
                    {
                        case "--value" when i + 1 < rest.Length: value = rest[++i]; break;
                        case "--depth" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out var d): depth = d; i++; break;
                        case "--32": view32 = true; break;
                        default:
                            stderr.WriteLine($"Unknown registry option: {rest[i]}");
                            return 2;
                    }
                }

                var registry = RegistryQuery.Read(registryPath, value, depth, view32);
                stdout.WriteLine(InsightJson.Serialize(registry));
                return registry.Error is null ? 0 : 1;
            }

            case ["cim", var wql, .. var rest]:
            {
                string? space = null;
                var maxRows = 50;
                for (var i = 0; i < rest.Length; i++)
                {
                    switch (rest[i])
                    {
                        case "--namespace" when i + 1 < rest.Length: space = rest[++i]; break;
                        case "--max" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out var m): maxRows = m; i++; break;
                        default:
                            stderr.WriteLine($"Unknown cim option: {rest[i]}");
                            return 2;
                    }
                }

                var cim = CimQuery.Run(wql, space, maxRows);
                stdout.WriteLine(InsightJson.Serialize(cim));
                return cim.Error is null ? 0 : 1;
            }

            case ["checkup"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Checkup.Checkup.Run()));
                return 0;

            case ["scenario", "run", .. var rest]:
                return ScenarioCommand.Run(rest, stdout, stderr);

            case ["setup", .. var rest]:
                return SetupCommand.Run(rest, stdout, stderr);

            case ["drivers", "fix", .. var rest]:
                return DoctorCommands.Run(args[0], rest, stdout, stderr);

            case ["network", .. var rest]:
                return NetworkCommands.Run(rest, stdout, stderr);

            case ["crashes", .. var rest]:
            {
                var crashDays = 90;
                for (var i = 0; i < rest.Length; i++)
                {
                    if (rest[i] == "--days" && i + 1 < rest.Length && int.TryParse(rest[i + 1], out var d))
                        (crashDays, i) = (Math.Clamp(d, 1, 365), i + 1);
                    else
                    {
                        stderr.WriteLine($"Unknown crashes option: {rest[i]}");
                        return 2;
                    }
                }

                stdout.WriteLine(InsightJson.Serialize(CrashCollector.Collect(crashDays)));
                return 0;
            }

            case ["displays"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Peripherals.DisplayCollector.Collect()));
                return 0;

            case ["printers"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Peripherals.PrinterCollector.Collect()));
                return 0;

            case ["audio"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Peripherals.AudioCollector.Collect()));
                return 0;

            case ["wsl", .. var rest]:
            {
                string? wslError = null;
                for (var i = 0; i < rest.Length; i++)
                {
                    if (rest[i] == "--error" && i + 1 < rest.Length)
                        wslError = rest[++i];
                    else
                    {
                        stderr.WriteLine($"Unknown wsl option: {rest[i]}");
                        return 2;
                    }
                }

                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Virtualization.WslCollector.Collect(wslError)));
                return 0;
            }

            case ["events", .. var rest]:
            {
                string log = "System";
                string[]? levels = null;
                string? provider = null, contains = null;
                int[]? ids = null;
                int days = 3, max = 50;
                var group = true;
                for (var i = 0; i < rest.Length; i++)
                {
                    string Next() => i + 1 < rest.Length ? rest[++i] : throw new ArgumentException($"{rest[i]} needs a value.");
                    try
                    {
                        switch (rest[i])
                        {
                            case "--log": log = Next(); break;
                            case "--level": levels = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
                            case "--provider": provider = Next(); break;
                            case "--id": ids = Next().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray(); break;
                            case "--days": days = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                            case "--contains": contains = Next(); break;
                            case "--max": max = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                            case "--list": group = false; break;
                            default: stderr.WriteLine($"Unknown events option: {rest[i]}"); return 2;
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or FormatException)
                    {
                        stderr.WriteLine(ex.Message);
                        return 2;
                    }
                }

                try
                {
                    stdout.WriteLine(InsightJson.Serialize(EventLogCollector.Query(log, levels, provider, ids, days, contains, max, group)));
                    return 0;
                }
                catch (ArgumentException ex)
                {
                    stderr.WriteLine(ex.Message);
                    return 2;
                }
            }

            case ["permissions", var permissionsPath]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Accounts.PermissionsCollector.Collect(permissionsPath)));
                return 0;

            case ["locks", var locksPath]:
                stdout.WriteLine(InsightJson.Serialize(FileLocksCollector.Collect(locksPath)));
                return 0;

            case ["accounts"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Accounts.AccountsCollector.Collect()));
                return 0;

            case ["sharing"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Sharing.SharingCollector.Collect()));
                return 0;

            case ["watcher", "scan", .. var rest] when rest is [] || (rest is ["--days", var number] && int.TryParse(number, out _)):
            {
                var days = rest is [_, var d] ? Math.Clamp(int.Parse(d), 1, 90) : JumpBag.Core.Watcher.Watcher.HistoryDays;
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Watcher.WatcherScan.Scan(ActionCommands.DefaultPacksRoot(), days)));
                return 0;
            }

            case ["findings"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Watcher.WatcherScan.Read()));
                return 0;

            case ["activity"]:
                stdout.WriteLine(InsightJson.Serialize(ActivityCollector.Collect()));
                return 0;

            case ["power"]:
                stdout.WriteLine(InsightJson.Serialize(PowerCollector.Collect()));
                return 0;

            case ["policies", .. var rest] when rest is [] or ["--find", _]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Settings.PolicyCollector.Collect(rest.ElementAtOrDefault(1))));
                return 0;

            case ["kernel-memory", .. var rest] when rest is [] or ["--remember"]:
                stdout.WriteLine(InsightJson.Serialize(KernelMemoryCollector.Collect(rest is not [])));
                return 0;

            case ["folders"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Settings.UserFoldersCollector.Collect()));
                return 0;

            case ["disk", .. var rest]:
            {
                string? diskPath = null;
                int budget = 25, files = 15;
                for (var i = 0; i < rest.Length; i++)
                {
                    if (rest[i] == "--budget" && i + 1 < rest.Length && int.TryParse(rest[i + 1], out var b))
                        (budget, i) = (b, i + 1);
                    else if (rest[i] == "--files" && i + 1 < rest.Length && int.TryParse(rest[i + 1], out var f))
                        (files, i) = (f, i + 1);
                    else if (!rest[i].StartsWith("--", StringComparison.Ordinal) && diskPath is null)
                        diskPath = rest[i];
                    else
                    {
                        stderr.WriteLine($"Unknown disk option: {rest[i]}");
                        return 2;
                    }
                }

                stdout.WriteLine(InsightJson.Serialize(FolderUsageCollector.Collect(diskPath, budget, files)));
                return 0;
            }

            case ["bluetooth"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Peripherals.BluetoothCollector.Collect()));
                return 0;

            case ["camera"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Peripherals.CameraCollector.Collect()));
                return 0;

            case ["settings", .. var rest] when rest is [] or ["--find-layout", _]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Settings.EverydaySettingsCollector.Collect(rest.ElementAtOrDefault(1))));
                return 0;

            case ["dev"]:
                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Developer.DevEnvironmentCollector.Collect()));
                return 0;

            case ["repair-status"]:
                stdout.WriteLine(InsightJson.Serialize(RepairCollector.Collect()));
                return 0;

            case ["devices", .. var rest]:
                if (rest.FirstOrDefault(o => o is not "--windows-update") is { } unknownDevicesOption)
                {
                    stderr.WriteLine($"Unknown devices option: {unknownDevicesOption}");
                    return 2;
                }

                stdout.WriteLine(InsightJson.Serialize(JumpBag.Core.Devices.DevicesCollector.Collect(rest.Contains("--windows-update"))));
                return 0;

            default:
                stderr.WriteLine($"Unknown command: {string.Join(' ', args)}");
                stderr.WriteLine();
                PrintHelp(stderr);
                return 2;
        }
    }

    /// <summary>
    /// 'jumpbag pack roundtrip &lt;packs&gt; [--pack p] [--action id] [--out results.json]': runs actions for real and
    /// undoes them, on a disposable machine only. Exit 1 if any failed.
    /// </summary>
    private static int RoundTrips(string packsRoot, string[] options, TextWriter stdout, TextWriter stderr)
    {
        if (JumpBag.Engine.RoundTrip.WhyNotDisposable() is { } why)
        {
            stderr.WriteLine(why);
            return 2;
        }

        string? pack = null, action = null, outFile = null;
        for (var i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--pack" when i + 1 < options.Length:
                    pack = options[++i];
                    break;
                case "--action" when i + 1 < options.Length:
                    action = options[++i];
                    break;
                case "--out" when i + 1 < options.Length:
                    outFile = options[++i];
                    break;
                default:
                    stderr.WriteLine($"Unknown option: {options[i]}");
                    return 2;
            }
        }

        var results = JumpBag.Engine.RoundTrip.Run(packsRoot, pack, action, stdout);
        var counts = results.GroupBy(r => r.Result).ToDictionary(g => g.Key, g => g.Count());
        stdout.WriteLine();
        stdout.WriteLine(string.Join(", ", new[] { "passed", "failed", "not applicable", "skipped" }.Select(k => $"{counts.GetValueOrDefault(k)} {k}")));
        if (outFile is not null)
            File.WriteAllText(outFile, InsightJson.Serialize(results, redact: false));
        return counts.GetValueOrDefault(JumpBag.Engine.RoundTrip.Failed) > 0 ? 1 : 0;
    }

    private static int ValidatePacks(string[] paths, TextWriter stdout, TextWriter stderr)
    {
        var packDirs = new List<string>();
        foreach (var path in paths)
        {
            if (!Directory.Exists(path))
            {
                stderr.WriteLine($"Not a folder: {path}");
                return 2;
            }

            if (File.Exists(Path.Combine(path, "pack.yaml")))
            {
                packDirs.Add(path);
                continue;
            }

            var found = Directory.GetDirectories(path)
                .Where(dir => File.Exists(Path.Combine(dir, "pack.yaml")))
                .Order(StringComparer.Ordinal)
                .ToList();

            if (found.Count == 0)
            {
                stderr.WriteLine($"No packs found in {path}. A pack is a folder that contains pack.yaml.");
                return 2;
            }

            packDirs.AddRange(found);
        }

        var failed = 0;
        foreach (var dir in packDirs)
        {
            var report = PackValidator.Validate(dir);

            // The engine's script inspection too (syntax and missing functions), so these show up in CI and not
            // only when an action is planned, and the authoring checks that only validation runs.
            if (!report.HasErrors && report.PackName is { } packName)
            {
                var scriptIssues = JumpBag.Engine.ActionCatalog.LoadActions(report.PackDirectory, packName)
                    .SelectMany(action => JumpBag.Engine.TransactionEngine.StaticProblems(action)
                        .Concat(JumpBag.Engine.TransactionEngine.AuthoringProblems(action))
                        .Select(problem => new ValidationIssue(Severity.Error, "script", action.ManifestPath, problem)))
                    .ToList();
                if (scriptIssues.Count > 0)
                    report = report with { Issues = [.. report.Issues, .. scriptIssues] };
            }

            var name = report.PackName ?? Path.GetFileName(report.PackDirectory);
            var actions = report.ActionCount == 1 ? "1 action" : $"{report.ActionCount} actions";

            stdout.WriteLine($"{(report.HasErrors ? "FAIL" : "PASS")}  {name} ({actions})");
            foreach (var issue in report.Issues)
            {
                var kind = issue.Severity == Severity.Error ? "error" : "warning";
                var location = DisplayPath(issue.File);
                if (issue.Line is int line)
                    location += $":{line}";

                stdout.WriteLine($"      {kind} {issue.Code} at {location}");
                stdout.WriteLine($"        {issue.Message}");
            }

            if (report.HasErrors)
                failed++;
        }

        stdout.WriteLine();
        stdout.WriteLine(failed == 0
            ? $"All {packDirs.Count} pack(s) passed."
            : $"{failed} of {packDirs.Count} pack(s) failed.");

        return failed == 0 ? 0 : 1;
    }

    private static int TakeSnapshot(string[] options, TextWriter stdout, TextWriter stderr)
    {
        var sections = new List<string>();
        string? outFile = null;
        var redact = false;
        var diskBudget = 25;

        for (var i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--only" when i + 1 < options.Length:
                    sections.AddRange(options[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--out" when i + 1 < options.Length:
                    outFile = options[++i];
                    break;
                case "--disk-budget" when i + 1 < options.Length && int.TryParse(options[i + 1], out var seconds):
                    diskBudget = seconds;
                    i++;
                    break;
                case "--redact":
                    redact = true;
                    break;
                default:
                    stderr.WriteLine($"Unknown snapshot option: {options[i]}");
                    return 2;
            }
        }

        MachineSnapshot snapshot;
        try
        {
            snapshot = Snapshot.Collect(sections, diskBudget) with { Redacted = redact };
        }
        catch (ArgumentException ex)
        {
            stderr.WriteLine(ex.Message);
            return 2;
        }

        var json = InsightJson.Serialize(snapshot, redact);
        if (outFile is null)
        {
            stdout.WriteLine(json);
        }
        else
        {
            File.WriteAllText(outFile, json);
            stderr.WriteLine($"Snapshot written to {outFile}.");
        }

        if (!snapshot.RunningElevated)
            stderr.WriteLine(Elevation.AdminHint);

        return 0;
    }

    /// <summary>Relative to the current folder when the file is inside it, otherwise the full path.</summary>
    private static string DisplayPath(string path)
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }

    /// <summary>One command's part of the help, or all of it for a command it doesn't have.</summary>
    private static int HelpFor(string command, TextWriter stdout)
    {
        var all = new StringWriter();
        PrintHelp(all);
        var mine = false;
        var lines = all.ToString().Split(Environment.NewLine)
            .Where(line => line.StartsWith("  jumpbag ", StringComparison.Ordinal) ? mine = line[10..].Split(' ')[0] == command : mine = mine && line.StartsWith("   ", StringComparison.Ordinal))
            .ToList();
        stdout.WriteLine(lines.Count > 0 ? string.Join(Environment.NewLine, lines) : all.ToString().TrimEnd());
        return 0;
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine($"JumpBag {Version}");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("Changes and undo:");
        writer.WriteLine("  jumpbag plan <action> [name=value]  Show what an action would do and any hazard. Changes nothing.");
        writer.WriteLine("  jumpbag run <action> [name=value]   Run an action as a transaction (capture, apply, verify,");
        writer.WriteLine("      [--yes] [--reason <text>]     roll back on failure). --yes approves a hazard or a Confirm-tier");
        writer.WriteLine("                                    action, after the person agreed. Admin actions need a session or an elevated terminal.");
        writer.WriteLine("  jumpbag undo <entry> [--yes]        Restore the state saved before a change.");
        writer.WriteLine("  jumpbag undo --since <entry> [--yes]  Undo that change and every later one, newest first, after one approval.");
        writer.WriteLine("  jumpbag journal [entry] [--last N]  List changes, or show one in detail.");
        writer.WriteLine("  jumpbag journal resolve <entry>     Keep the state an interrupted change left.");
        writer.WriteLine("  jumpbag safety-stop [clear]         Show or clear the stop set after a failed rollback.");
        writer.WriteLine("      Common: --packs <folder>, --journal <folder>");
        writer.WriteLine("  jumpbag checkpoint [name]           Save the state tinkering changes: the registry where tweaks live, services, power");
        writer.WriteLine("      [--area a,b] [--registry K]   plans, scheduled tasks, hosts and startup files, boot configuration, features, apps,");
        writer.WriteLine("      [--file F] [--no-restore-point]  Defender exclusions. Admin rights save more. Areas: " + string.Join(",", JumpBag.Engine.Checkpoints.TimeMachine.AreaNames) + ".");
        writer.WriteLine("  jumpbag checkpoint list | delete <id>  List checkpoints (20 full ones and 20 others are kept), or delete one.");
        writer.WriteLine("  jumpbag capture <target>...         Save just these before a change by hand: a registry key, service:<name>,");
        writer.WriteLine("                                    task:<path>, or a file or folder.");
        writer.WriteLine("  jumpbag diff [checkpoint] [--area a,b] [--json]  What changed since (the newest checkpoint by default),");
        writer.WriteLine("                                    and which JumpBag action did it. Read-only.");
        writer.WriteLine("  jumpbag rollback [checkpoint] [--area a,b] [--yes]  Put back what changed. Without --yes, shows what it would do.");
        writer.WriteLine("                                    Saves the current state first, so a rollback can be rolled back.");
        writer.WriteLine("      Common: --checkpoints <folder>, --journal <folder>");
        writer.WriteLine("  jumpbag session start [--for 2h]    One UAC prompt, then an administrator session for this agent (up to 12h).");
        writer.WriteLine("                                    Takes a checkpoint first. Most JumpBag commands go through it from an");
        writer.WriteLine("                                    unelevated terminal. network, drivers fix, watcher scan and setup don't.");
        writer.WriteLine("                                    Run network capture through jumpbag exec. For admin changes, network fix,");
        writer.WriteLine("                                    drivers fix and setup need an elevated terminal.");
        writer.WriteLine("  jumpbag session status | end        Show or end the session.");
        writer.WriteLine("  jumpbag exec [--yes] [--cwd D] [--timeout S] -- <program> [arguments]   or   jumpbag exec --ps \"<script>\"");
        writer.WriteLine("                                    Run one command with administrator rights (a session, or an elevated");
        writer.WriteLine("                                    terminal). Hazards it recognizes need --yes; nothing runs during a safety stop. Journaled.");
        writer.WriteLine("  jumpbag network fix                 Find what breaks the network and fix it, step by step.");
        writer.WriteLine("                                    Works offline; asks before every change.");
        writer.WriteLine("  jumpbag drivers fix                 Devices with a problem: roll a driver back, step by step.");
        writer.WriteLine("                                    Works offline; asks before every change.");
        writer.WriteLine();
        writer.WriteLine("Find the cause:");
        writer.WriteLine("  jumpbag checkup                     The quick checks at once, causes first, and what wasn't checked. Read-only.");
        writer.WriteLine("  jumpbag snapshot [options]          Describe this PC as JSON. Read-only: changes nothing.");
        writer.WriteLine("      --only <sections>             Comma-separated: " + string.Join(",", Snapshot.Sections));
        writer.WriteLine("      --out <file>                  Write to a file instead of the console.");
        writer.WriteLine("      --disk-budget <seconds>       Time limit for the disk scan (default 25).");
        writer.WriteLine("      --redact                      Hide names, addresses, emails and serial numbers, for posting in public.");
        writer.WriteLine("  jumpbag network diagnose [--deep]   Check the network layer by layer and suggest fixes");
        writer.WriteLine("      [--text]                      (JSON, or readable text with --text).");
        writer.WriteLine("  jumpbag network benchmark [--speed] Measure Wi-Fi, latency, jitter, DNS and (with --speed)");
        writer.WriteLine("      [--text] [--save N] [--compare N]  bufferbloat; rank bottlenecks; compare before/after.");
        writer.WriteLine("  jumpbag network wifi [--no-scan]    Wi-Fi signal, channel congestion and disconnect history.");
        writer.WriteLine("      [--days N]");
        writer.WriteLine("  jumpbag network connections         Connections and listening ports by process.");
        writer.WriteLine("      [--top N]                     Network commands send test traffic but change nothing.");
        writer.WriteLine("  jumpbag network capture --consent   Count packets and drops per network component with");
        writer.WriteLine("      [--seconds N]                 Packet Monitor (admin). No packet contents are kept.");
        writer.WriteLine("  jumpbag displays                    Displays: resolution, refresh rates, scaling, HDR. Read-only.");
        writer.WriteLine("  jumpbag audio                       Playback and recording devices and defaults. Read-only.");
        writer.WriteLine("  jumpbag printers                    Printers, default, stuck jobs, spooler. Read-only.");
        writer.WriteLine("  jumpbag crashes [--days N]          Blue screens, unexpected shutdowns and crash dumps. Read-only.");
        writer.WriteLine("  jumpbag repair-status               Component store, SFC results, pending restarts, update failures.");
        writer.WriteLine("  jumpbag wsl [--error <text>]        WSL, distros, .wslconfig, virtualization and VM apps; with --error,");
        writer.WriteLine("                                    what a WSL error means here. Read-only; doesn't start WSL.");
        writer.WriteLine("  jumpbag sharing                     File sharing, network discovery, SMB and Remote Desktop. Read-only.");
        writer.WriteLine("  jumpbag power                       Sleep states, wakes, sleep blockers, power plan, throttling. Read-only.");
        writer.WriteLine("  jumpbag camera                      Cameras, camera privacy switches and which app uses the camera. Read-only.");
        writer.WriteLine("  jumpbag bluetooth                   Bluetooth adapter, on or off, paired devices, connection and battery. Read-only.");
        writer.WriteLine("  jumpbag folders                     Where Desktop, Documents and other folders live, and whether OneDrive backs them up. Read-only.");
        writer.WriteLine("  jumpbag disk [path] [--budget S]    Where a folder's space sits (the system drive by default): hotspots labeled");
        writer.WriteLine("      [--files N]                   Windows, app, cache, rebuildable, repo or personal, hidden files counted. Read-only.");
        writer.WriteLine("  jumpbag kernel-memory [--remember]  Kernel pools, top pool tags and their drivers, growth since a remembered sample,");
        writer.WriteLine("                                    trace sessions and handle leaks. --remember saves a sample (pool sizes only).");
        writer.WriteLine("  jumpbag policies [--find <text>]    Group Policy and MDM: who manages the PC, policies set and what they do. Read-only.");
        writer.WriteLine("  jumpbag settings [--find-layout X]  Update restarts, time zone and clock, keyboards, Print Screen. Read-only.");
        writer.WriteLine("  jumpbag accounts                    Accounts, admins, sign-in options, UAC and profiles. Read-only.");
        writer.WriteLine("  jumpbag permissions <path>          Owner and permissions of a file or folder. Read-only.");
        writer.WriteLine("  jumpbag locks <path>                Which programs have a file open, or a file in a folder. Read-only.");
        writer.WriteLine("  jumpbag dev                         PATH, which copy of each dev tool runs, GPU and CUDA,");
        writer.WriteLine("                                    long paths, Dev Drive. Read-only.");
        writer.WriteLine("  jumpbag devices [--windows-update]  Problem devices and drivers, with older and newer versions");
        writer.WriteLine("                                    in the driver store. Read-only.");
        writer.WriteLine("  jumpbag registry <key> [--value N] [--depth 0-5] [--32]  Read a registry key. Read-only.");
        writer.WriteLine("  jumpbag cim \"SELECT ...\" [--namespace NS] [--max N]  Run one WQL SELECT. Read-only.");
        writer.WriteLine("  jumpbag events [--log L] [--level a,b] [--provider P] [--id 1,2] [--days N] [--contains T]");
        writer.WriteLine("      [--max N] [--list]            Read any event log (Security needs admin), repeats grouped. Read-only.");
        writer.WriteLine();
        writer.WriteLine("See what changed:");
        writer.WriteLine("  jumpbag activity                    What is busy now: CPU, disk I/O, GPU and video memory per process,");
        writer.WriteLine("                                    and an NVIDIA card's temperature and throttling. Read-only.");
        writer.WriteLine("  jumpbag findings                    What the watcher service noticed, explained. Read-only.");
        writer.WriteLine("  jumpbag watcher scan [--days N]     Replay the event logs through the watcher rules. Read-only.");
        writer.WriteLine("  (See 'jumpbag diff' above for what changed in the registry, services, tasks and files since a checkpoint.)");
        writer.WriteLine();
        writer.WriteLine("Make it yours:");
        writer.WriteLine("  jumpbag recipe export <folder>      Write the journal's settings as a recipe (recipe.yaml), to share as a git repository.");
        writer.WriteLine("      [--since <checkpoint|entry>]  One-off and temporary actions and undone changes are left out; exec's commands are");
        writer.WriteLine("      [--execs] [--title T]         written commented out (--execs: as steps), since export can't tell which changed anything.");
        writer.WriteLine("  jumpbag recipe show <recipe>        Print every step and command a recipe runs. Changes nothing. A recipe is a folder,");
        writer.WriteLine("                                    its recipe.yaml, or a git URL (only show fetches it; drift and apply use what show fetched).");
        writer.WriteLine("  jumpbag recipe drift <recipe>       What on this PC no longer matches the recipe. Runs the recipe's checks (show");
        writer.WriteLine("                                    prints them), not those with a hazard; changes nothing else. [--json]");
        writer.WriteLine("  jumpbag recipe apply <recipe> --yes  Take a checkpoint, then run each step not already in place, stopping at the");
        writer.WriteLine("      [--keep-going]                first failure. Without --yes, lists what it would run. Exits 1 if a step failed or");
        writer.WriteLine("                                    was skipped (its action refused it here).");
        writer.WriteLine("  jumpbag actions                     List the actions in valid packs.");
        writer.WriteLine("  jumpbag pack validate <folder>...   Check packs against the pack checklist.");
        writer.WriteLine("                                    A folder can be one pack or a folder of packs.");
        writer.WriteLine("  jumpbag setup [<client>...] [--tray] [--service]  Install this release, put it on PATH and register it");
        writer.WriteLine("                                    with every AI client here (or those named: claude-code, claude-desktop,");
        writer.WriteLine("                                    cursor, vscode, codex). The tray icon and the watcher service are off unless");
        writer.WriteLine("                                    asked for. --remove undoes it, or with --tray or --service just those.");
        writer.WriteLine("  jumpbag boot status                 A boot change waiting for its trial restart (boot actions try changes once).");
        writer.WriteLine();
        writer.WriteLine("  jumpbag version                     Show the version.");
        writer.WriteLine("  jumpbag help                        Show this help.");
    }
}
