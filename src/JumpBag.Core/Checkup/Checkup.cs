using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using JumpBag.Core.Accounts;
using JumpBag.Core.Developer;
using JumpBag.Core.Devices;
using JumpBag.Core.Insight;
using JumpBag.Core.Network;
using JumpBag.Core.Peripherals;
using JumpBag.Core.Settings;
using JumpBag.Core.Sharing;
using JumpBag.Core.Virtualization;
using JumpBag.Core.Watcher;

namespace JumpBag.Core.Checkup;

/// <summary>One thing the checkup found: where, how bad, what, the tool for detail, and the actions it names.</summary>
public sealed record CheckupFinding(string Area, string Severity, string Text, string Tool, List<string> Actions)
{
    /// <summary>An upstream cause (from a short fixed list) that can explain other findings.</summary>
    public bool Cause { get; init; }
}

public sealed record CheckupReport
{
    public DateTimeOffset CollectedAt { get; init; }
    public double Seconds { get; init; }

    /// <summary>Causes first (safety stop, pending restart, system disk, organisation, memory), then the rest by severity.</summary>
    public List<CheckupFinding> Findings { get; init; } = [];

    /// <summary>What this checkup didn't see: needs administrator rights, timed out, failed, or isn't part of it.</summary>
    public List<string> NotChecked { get; init; } = [];

    /// <summary>Findings left out to keep the answer short (the area's tool shows them).</summary>
    public int Omitted { get; init; }
}

/// <summary>
/// The quick read-only checks at once, for broad questions ("something's wrong", "check my PC"): findings only,
/// causes before symptoms, and what wasn't checked. Each check has its own time limit, under an overall limit
/// of about 20 seconds; nothing that sends test traffic beyond a quick reachability check or samples for long.
/// </summary>
public static partial class Checkup
{
    public const string Problem = "problem";
    public const string Warning = "warning";
    public const string Info = "info";

    /// <summary>The overall limit; checks still running then are reported as not checked.</summary>
    public static readonly TimeSpan Overall = TimeSpan.FromSeconds(20);

    private const int MaxFindings = 30;
    private const int MaxNotes = 12;
    private const int MaxText = 320;

    /// <summary>A check: its area, the tool that shows the detail, and how long it may take.</summary>
    internal sealed record Source(string Area, string Tool, TimeSpan Limit, Func<object> Collect);

    internal static IReadOnlyList<Source> Sources() =>
    [
        new("repair", "get_repair_status", TimeSpan.FromSeconds(15), () => RepairCollector.Collect(30)),
        new("crashes", "get_crash_history", TimeSpan.FromSeconds(12), () => CrashCollector.Collect(30)),
        new("health", "get_hardware_health", TimeSpan.FromSeconds(12), () => HealthCollector.Collect(30)),
        new("devices", "get_devices", TimeSpan.FromSeconds(15), () => DevicesCollector.Collect()),
        new("startup", "get_startup_items", TimeSpan.FromSeconds(10), StartupCollector.Collect),
        new("memory", "get_memory_usage", TimeSpan.FromSeconds(12), () => MemoryCollector.Collect(5, 250)),
        new("kernel memory", "get_kernel_memory", TimeSpan.FromSeconds(10), () => KernelMemoryCollector.Collect()),
        new("power", "get_power_status", TimeSpan.FromSeconds(15), () => PowerCollector.Collect(7)),
        new("security", "get_security_status", TimeSpan.FromSeconds(10), SecurityCollector.Collect),
        new("policies", "get_policies", TimeSpan.FromSeconds(10), () => PolicyCollector.Collect()),
        new("network", "diagnose_network", TimeSpan.FromSeconds(18), () => NetworkDiagnoser.Run()),
        new("developer", "get_dev_environment", TimeSpan.FromSeconds(15), DevEnvironmentCollector.Collect),
        new("wsl", "get_wsl_status", TimeSpan.FromSeconds(10), () => WslCollector.Collect()),
        new("sound", "get_audio_devices", TimeSpan.FromSeconds(12), AudioCollector.Collect),
        new("displays", "get_displays", TimeSpan.FromSeconds(12), DisplayCollector.Collect),
        new("printers", "get_printers", TimeSpan.FromSeconds(8), PrinterCollector.Collect),
        new("camera", "get_camera", TimeSpan.FromSeconds(12), CameraCollector.Collect),
        new("bluetooth", "get_bluetooth", TimeSpan.FromSeconds(8), BluetoothCollector.Collect),
        new("accounts", "get_accounts", TimeSpan.FromSeconds(15), AccountsCollector.Collect),
        new("sharing", "get_sharing_status", TimeSpan.FromSeconds(8), SharingCollector.Collect),
        new("settings", "get_everyday_settings", TimeSpan.FromSeconds(8), () => EverydaySettingsCollector.Collect()),
        new("folders", "get_user_folders", TimeSpan.FromSeconds(12), UserFoldersCollector.Collect),
        new("watcher", "get_watcher_findings", TimeSpan.FromSeconds(10), () => WatcherScan.Read()),
    ];

    /// <summary>Tools a broad question may still need, which the checkup leaves out on purpose.</summary>
    private static readonly string[] Excluded =
    [
        "Network speed, jitter and bufferbloat (benchmark_network: sends test traffic for a minute)",
        "What fills the disk, folder by folder (get_disk_usage: scans for up to 25 seconds)",
        "What is busy right now (get_activity: samples for a second)",
        "Event logs beyond the watcher's rules (query_event_log)",
    ];

    public static CheckupReport Run() => Run(Sources(), Overall);

    /// <summary>Checks that outlived their limit and are still running, by area: a later checkup doesn't start another.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<JsonNode>> Running = new(StringComparer.Ordinal);

    internal static CheckupReport Run(IReadOnlyList<Source> sources, TimeSpan overall)
    {
        var clock = Stopwatch.StartNew();
        var notChecked = new List<string>();

        // Each check gets a thread of its own: on a 2-4 core laptop, the shared thread pool would start some of them
        // seconds late, and they'd be reported as not finishing. A check that times out can't be stopped, so it keeps
        // its thread until it ends; until then, a later checkup reports it instead of starting it again.
        var tasks = new List<(Source Source, Task<JsonNode> Task)>();
        foreach (var source in sources)
        {
            if (Running.TryGetValue(source.Area, out var earlier) && !earlier.IsCompleted)
            {
                notChecked.Add($"{Capitalize(source.Area)}: an earlier check is still running ({source.Tool} checks it on its own).");
                continue;
            }

            var task = Task.Factory.StartNew(() => Serialize(source.Collect()), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Running[source.Area] = task;
            tasks.Add((source, task));
        }

        var deadline = DateTime.UtcNow + overall;
        var results = new List<(Source Source, JsonNode Json)>();
        foreach (var (source, task) in tasks)
        {
            // All checks started together, so each limit counts from the start, under the overall one.
            var wait = TimeSpan.FromMilliseconds(Math.Max(0, Math.Min((deadline - DateTime.UtcNow).TotalMilliseconds, (source.Limit - clock.Elapsed).TotalMilliseconds)));
            try
            {
                if (task.Wait(wait))
                    results.Add((source, task.Result));
                else
                    notChecked.Add($"{Capitalize(source.Area)}: didn't finish within {Math.Round(Math.Min(source.Limit.TotalSeconds, overall.TotalSeconds))} seconds ({source.Tool} checks it on its own).");
            }
            catch (AggregateException ex)
            {
                notChecked.Add($"{Capitalize(source.Area)}: couldn't be read ({ex.InnerException?.Message ?? ex.Message}).");
            }
        }

        var report = Build(results, notChecked, ReadSafetyStops(), DateTimeOffset.Now, clock.Elapsed.TotalSeconds);
        return report;
    }

    /// <summary>Through the same JSON the tools return, so each check reads the same as its own tool.</summary>
    private static JsonNode Serialize(object report) => JsonNode.Parse(InsightJson.Serialize(report))!;

    /// <summary>The safety stop of this user's journal, when set.</summary>
    internal static List<string> ReadSafetyStops()
    {
        var stops = new List<string>();
        foreach (var journal in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "journal") })
        {
            try
            {
                var file = Path.Combine(journal, "SAFETY-STOP");
                if (File.Exists(file))
                    stops.Add(File.ReadAllText(file).Trim());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return stops;
    }

    /// <summary>Turns the reports into the checkup: causes first, the rest by severity, capped in size.</summary>
    internal static CheckupReport Build(List<(Source Source, JsonNode Json)> results, List<string> notChecked, List<string> safetyStops, DateTimeOffset at, double seconds)
    {
        var causes = new List<CheckupFinding>();
        var findings = new List<CheckupFinding>();

        foreach (var stop in safetyStops)
        {
            causes.Add(new("changes", Problem, Clip($"A safety stop is active after a failed rollback ({stop}): JumpBag makes no changes until it's cleared. Check the system, then jumpbag safety-stop clear."), "jumpbag journal", []) { Cause = true });
        }

        foreach (var (source, json) in results)
        {
            causes.AddRange(Causes(source, json));
            findings.AddRange(FindingsOf(source, json));
            notChecked.AddRange(UncheckedNotes(source, json));
        }

        // A cause already says what these findings say.
        findings.RemoveAll(f => f.Text.StartsWith("A restart is pending", StringComparison.Ordinal));

        var ordered = findings
            .GroupBy(f => f.Text, StringComparer.Ordinal).Select(g => g.First())
            .OrderBy(f => Rank(f.Severity))
            .ToList();
        var room = Math.Max(0, MaxFindings - causes.Count);
        var kept = ordered.Take(room).ToList();

        return new CheckupReport
        {
            CollectedAt = at,
            Seconds = Math.Round(seconds, 1),
            Findings = [.. causes, .. kept],
            NotChecked = [.. Shortened(notChecked.Distinct(StringComparer.Ordinal).ToList()), .. Excluded],
            Omitted = ordered.Count - kept.Count,
        };
    }

    private static IEnumerable<string> Shortened(List<string> notes) =>
        notes.Count <= MaxNotes ? notes : notes.Take(MaxNotes).Append($"{notes.Count - MaxNotes} more notes like these. Each area's own tool has them.");

    private static int Rank(string severity) => severity switch { Problem => 0, Warning => 1, _ => 2 };

    // ----- causes before symptoms: a short fixed list, not a rules engine -----

    private static IEnumerable<CheckupFinding> Causes(Source source, JsonNode json)
    {
        switch (source.Area)
        {
            case "repair" when json["restartPending"]?.GetValue<bool>() == true:
                var reasons = json["restartReasons"] is JsonArray r ? string.Join("; ", r.Select(x => x?.GetValue<string>())) : "";
                yield return Cause("repair", Problem, $"A restart is pending ({reasons}). Until it happens, updates, repairs and driver changes may not take effect: restart before anything else.", source.Tool);
                break;

            case "health" when json["disks"] is JsonArray disks:
                foreach (var disk in disks.OfType<JsonObject>())
                {
                    var health = disk["health"]?.GetValue<string>() ?? "";
                    var wear = disk["wearPercent"]?.GetValue<int?>();
                    // "unknown" is common for USB drives, card readers and virtual disks, so only a real warning counts.
                    if (health.Equals("warning", StringComparison.OrdinalIgnoreCase) || health.Equals("unhealthy", StringComparison.OrdinalIgnoreCase))
                        yield return Cause("health", Problem, $"Disk {disk["name"]?.GetValue<string>() ?? "?"} reports its health as {health}. Back up now; a failing disk explains crashes, freezes and failed repairs.", source.Tool);
                    else if (wear >= 90)
                        yield return Cause("health", Problem, $"Disk {disk["name"]?.GetValue<string>() ?? "?"} is {wear}% worn. Back up now and plan to replace it.", source.Tool);
                }

                foreach (var cause in SystemDriveSpace())
                    yield return cause;
                break;

            case "policies" when ByOrganisation(json):
                yield return Cause("policies", Warning, "An organisation manages this PC (domain, work or school account, or MDM). Its policies decide many settings and updates; check with its IT before changing what they manage.", source.Tool);
                break;

            case "memory":
                var used = json["usedPercent"]?.GetValue<double?>();
                var committed = json["committedBytes"]?.GetValue<long?>();
                var limit = json["commitLimitBytes"]?.GetValue<long?>();
                if (used >= 90 || (committed is { } c && limit is > 0 && c >= limit.Value * 0.9))
                    yield return Cause("memory", Problem, $"Memory is nearly full ({used:0}% of RAM in use{(committed is { } cc && limit is > 0 ? $", {100.0 * cc / limit.Value:0}% of the commit limit" : "")}). That alone makes a PC slow and apps crash; get_memory_usage shows what holds it.", source.Tool);
                break;
        }
    }

    private static bool ByOrganisation(JsonNode json) =>
        json["management"] is JsonObject management && management["byOrganisation"]?.GetValue<bool>() == true;

    private static IEnumerable<CheckupFinding> SystemDriveSpace()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        if (root is null)
            yield break;
        DriveInfo drive;
        try
        {
            drive = new DriveInfo(root);
            _ = drive.TotalSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            yield break;
        }

        var freeGb = drive.AvailableFreeSpace / 1e9;
        if (freeGb < 10 || drive.AvailableFreeSpace < drive.TotalSize * 0.05)
            yield return Cause("disk", Problem, $"The system drive ({root.TrimEnd('\\')}) has only {freeGb:0.#} GB free. Updates, repairs and apps fail without room: get_disk_usage shows what fills it.", "get_disk_usage");
    }

    private static CheckupFinding Cause(string area, string severity, string text, string tool) =>
        new(area, severity, Clip(text), tool, Actions(text)) { Cause = true };

    // ----- findings -----

    private static IEnumerable<CheckupFinding> FindingsOf(Source source, JsonNode json)
    {
        if (source.Area == "network" && json["layers"] is JsonArray layers)
        {
            // Only a layer's problems: its other findings say what was seen working. Each problem carries its own fixes,
            // and the notes that explain it.
            foreach (var problem in layers.OfType<JsonObject>().SelectMany(l => l["problems"] is JsonArray p ? p.OfType<JsonObject>() : []))
            {
                var text = string.Join(' ', Strings(problem["details"]).Prepend(problem["text"]?.GetValue<string>() ?? ""));
                var severity = problem["severity"]?.GetValue<string>() == "failed" ? Problem : Warning;
                yield return new(source.Area, severity, Clip(text), source.Tool, [.. Actions(text).Union(Strings(problem["fixes"]))]);
            }

            yield break;
        }

        if (source.Area == "watcher" && json["findings"] is JsonArray watched)
        {
            // Only the last week: older ones are history, and get_watcher_findings has them all.
            foreach (var item in watched.OfType<JsonObject>())
            {
                if (item["time"]?.GetValue<DateTime>() is { } time && time < DateTime.Now.AddDays(-7))
                    continue;
                var severity = item["severity"]?.GetValue<string>() is "critical" or "error" ? Problem : item["severity"]?.GetValue<string>() == "info" ? Info : Warning;
                var text = $"{item["title"]?.GetValue<string>()}: {item["explanation"]?.GetValue<string>()}";
                yield return new(source.Area, severity, Clip(text), source.Tool, Actions(text));
            }

            yield break;
        }

        foreach (var text in Strings(json["findings"]))
            yield return new(source.Area, Severity(text), Clip(text), source.Tool, Actions(text));
    }

    private static IEnumerable<string> Strings(JsonNode? node) =>
        node is JsonArray list ? list.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>() : [];

    /// <summary>Notes saying something couldn't be read, or only with administrator rights: not checked, so silence isn't health.</summary>
    private static IEnumerable<string> UncheckedNotes(Source source, JsonNode json) =>
        Strings(json["notes"])
            .Where(n => UncheckedWords().IsMatch(n))
            .Select(n => $"{Capitalize(source.Area)}: {Clip(n, 160)}");

    /// <summary>
    /// Findings are sentences without a severity of their own, so it's read from how they're worded: something
    /// that stops a thing working is a problem; a hint or a state worth knowing is info; the rest is a warning.
    /// </summary>
    internal static string Severity(string text)
    {
        // Information first: these mention words like "crash" or "fail" while describing something that's fine.
        if (InfoWords().IsMatch(text))
            return Info;
        if (ProblemWords().IsMatch(text))
            return Problem;
        return Warning;
    }

    [GeneratedRegex(@"administrator|admin\)|(couldn't|could not|can't) (all )?be (read|searched|listed)|couldn't (read|run|list)|didn't (finish|report)|(isn't|not) (available|reported)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UncheckedWords();

    /// <summary>Wording that means something is broken now, not that it could be.</summary>
    [GeneratedRegex(@"(can't|cannot|isn't running|is disabled|are disabled|is blocked|blocks (web|it|them|all)|damaged|no sound|nothing can|don't work|doesn't work|isn't working|is off for|failed with|keep failing|unexpected shutdown|\d+ blue screens?|no antivirus is on|stopped responding|has a (driver )?problem)", RegexOptions.IgnoreCase)]
    private static partial Regex ProblemWords();

    /// <summary>States worth knowing that nothing is broken by.</summary>
    [GeneratedRegex(@"(right now|Secure Boot is off|in use by|repeats \d+ folder|already listed|Windows recovered from|uses a driver from \d{4}|supports HDR, and it's off|keyboards are installed|woke the PC|wrote \d+ live kernel report)", RegexOptions.IgnoreCase)]
    private static partial Regex InfoWords();

    /// <summary>Pack names: an action id is pack.name[.more], and only real packs count.</summary>
    internal static readonly HashSet<string> Packs = new(StringComparer.Ordinal)
    {
        "accounts", "audio", "boot", "compatibility", "debloat", "defender", "dev", "display", "drivers", "explorer", "gaming", "keyboard", "network",
        "persistence",
        "permissions", "power", "printers", "privacy", "recovery", "registry", "repair", "services", "sharing", "startup", "storage",
        "time", "updates", "wsl",
    };

    internal static List<string> Actions(string text) =>
        [.. ActionId().Matches(text).Select(m => m.Value.TrimEnd('.', '-'))
            .Where(id => Packs.Contains(id.Split('.')[0]) && id.Contains('.', StringComparison.Ordinal) && !FileExtensions.Contains(id.Split('.')[^1]))
            .Distinct()];

    /// <summary>repair.ps1 or drivers.inf is a file a finding mentions, not an action.</summary>
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase) { "ps1", "yaml", "yml", "json", "exe", "dll", "sys", "inf", "txt", "log", "dmp" };

    [GeneratedRegex(@"\b[a-z]+(\.[a-z0-9]+(-[a-z0-9]+)*)+\b")]
    private static partial Regex ActionId();

    private static string Clip(string text, int max = MaxText) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
