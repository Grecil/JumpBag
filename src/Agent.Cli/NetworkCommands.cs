using System.Globalization;
using Agent.Core.Insight;
using Agent.Core.Network;
using Agent.Engine;

/// <summary>agent network diagnose | wifi | connections | capture (read-only) and fix (guided, offline).</summary>
internal static class NetworkCommands
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            stderr.WriteLine("Usage: agent network diagnose [--deep] [--text] | fix | benchmark [--speed] [--text] [--save N] [--compare N] | wifi [--no-scan] [--days N] | connections [--top N] | capture [--seconds N] --consent");
            return 2;
        }

        var redact = !args.Contains("--no-redact");
        var options = args.Skip(1).Where(a => a != "--no-redact").ToArray();
        switch (args[0])
        {
            case "diagnose":
            {
                if (options.FirstOrDefault(o => o is not ("--deep" or "--text")) is { } unknown)
                    return Unknown(unknown, stderr);
                var diagnosis = NetworkDiagnoser.Run(deep: options.Contains("--deep"));
                if (options.Contains("--text"))
                {
                    var text = new StringWriter();
                    NetworkDoctor.WriteReport(diagnosis, text);
                    stdout.Write(redact ? Redactor.ForCurrentUser.Apply(text.ToString()) : text.ToString());
                    foreach (var fix in diagnosis.Fixes)
                        stdout.WriteLine($"Fix: {fix.Command}");
                }
                else
                {
                    stdout.WriteLine(InsightJson.Serialize(diagnosis, redact));
                }

                return 0;
            }

            case "benchmark":
            {
                var speed = false;
                var text = false;
                string? save = null;
                string? compare = null;
                for (var i = 0; i < options.Length; i++)
                {
                    if (options[i] == "--speed")
                        speed = true;
                    else if (options[i] == "--text")
                        text = true;
                    else if (options[i] == "--save" && i + 1 < options.Length)
                        save = options[++i];
                    else if (options[i] == "--compare" && i + 1 < options.Length)
                        compare = options[++i];
                    else
                        return Unknown(options[i], stderr);
                }

                foreach (var name in new[] { save, compare }.OfType<string>())
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_-]{1,40}$"))
                    {
                        stderr.WriteLine($"Benchmark names use letters, digits, - and _ only: {name}");
                        return 2;
                    }
                }

                NetworkBenchmark? before = null;
                if (compare is not null)
                {
                    var path = BenchmarkPath(compare);
                    if (!File.Exists(path))
                    {
                        stderr.WriteLine($"No saved benchmark named '{compare}'. Save one first with --save {compare}.");
                        return 2;
                    }

                    before = System.Text.Json.JsonSerializer.Deserialize<NetworkBenchmark>(File.ReadAllText(path), InsightJson.Options);
                }

                stderr.WriteLine(speed
                    ? "Measuring step by step (about a minute), including a download and upload test with Cloudflare."
                    : "Measuring step by step (about 30 seconds). Add --speed to also test speed and latency under load.");
                var result = NetworkBenchmarker.Run(speed);
                var json = InsightJson.Serialize(result, redact);
                if (save is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(BenchmarkPath(save))!);
                    File.WriteAllText(BenchmarkPath(save), json);
                    stderr.WriteLine($"Saved as '{save}'. After changing something, run: agent network benchmark{(speed ? " --speed" : "")} --compare {save}");
                }

                if (text || before is not null)
                {
                    var writer = new StringWriter();
                    NetworkBenchmarker.WriteText(result, writer);
                    if (before is not null)
                    {
                        writer.WriteLine();
                        writer.WriteLine($"Compared with '{compare}' ({before.CollectedAt:yyyy-MM-dd HH:mm}):");
                        NetworkBenchmarker.WriteComparison(NetworkBenchmarker.Compare(before, result), writer);
                    }

                    stdout.Write(redact ? Redactor.ForCurrentUser.Apply(writer.ToString()) : writer.ToString());
                }
                else
                {
                    stdout.WriteLine(json);
                }

                return 0;
            }

            case "fix":
            {
                string? packs = null;
                string? journalFolder = null;
                for (var i = 0; i < options.Length; i++)
                {
                    if (options[i] == "--packs" && i + 1 < options.Length)
                        packs = options[++i];
                    else if (options[i] == "--journal" && i + 1 < options.Length)
                        journalFolder = options[++i];
                    else
                        return Unknown(options[i], stderr);
                }

                var catalog = ActionCatalog.Load(packs ?? ActionCommands.DefaultPacksRoot());
                foreach (var problem in catalog.Problems)
                    stderr.WriteLine(problem);
                var engine = new TransactionEngine(catalog, new Journal(journalFolder ?? Journal.DefaultDirectory));
                var doctor = new NetworkDoctor(
                    () => NetworkDiagnoser.Run(),
                    fix => engine.Plan(fix.Action, fix.Parameters),
                    fix => engine.Run(fix.Action, fix.Parameters, new RunRequest(Approved: true, RequestedBy: "agent network fix", Reason: "offline network fix")),
                    Console.In,
                    stdout);
                try
                {
                    return doctor.Run();
                }
                catch (EngineException ex)
                {
                    stderr.WriteLine(ex.Message);
                    return 1;
                }
            }

            case "wifi":
            {
                var scan = true;
                var days = 7;
                for (var i = 0; i < options.Length; i++)
                {
                    if (options[i] == "--no-scan")
                        scan = false;
                    else if (options[i] == "--days" && i + 1 < options.Length && int.TryParse(options[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var d))
                        (days, i) = (Math.Clamp(d, 1, 30), i + 1);
                    else
                        return Unknown(options[i], stderr);
                }

                stdout.WriteLine(InsightJson.Serialize(WifiCollector.Collect(scan, days), redact));
                return 0;
            }

            case "connections":
            {
                var top = 20;
                for (var i = 0; i < options.Length; i++)
                {
                    if (options[i] == "--top" && i + 1 < options.Length && int.TryParse(options[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var t))
                        (top, i) = (Math.Clamp(t, 1, 100), i + 1);
                    else
                        return Unknown(options[i], stderr);
                }

                stdout.WriteLine(InsightJson.Serialize(ConnectionsCollector.Collect(top), redact));
                return 0;
            }

            case "capture":
            {
                var seconds = 30;
                var consent = false;
                for (var i = 0; i < options.Length; i++)
                {
                    if (options[i] == "--consent")
                        consent = true;
                    else if (options[i] == "--seconds" && i + 1 < options.Length && int.TryParse(options[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var s))
                        (seconds, i) = (Math.Clamp(s, 5, 300), i + 1);
                    else
                        return Unknown(options[i], stderr);
                }

                if (!consent)
                {
                    stderr.WriteLine("Packet Monitor counts packets and drops per network component while you reproduce the problem.");
                    stderr.WriteLine("It records no packet contents, and nothing leaves this PC. Ask the user first; then add --consent.");
                    return 2;
                }

                if (!Elevation.IsElevated())
                {
                    stderr.WriteLine("Packet Monitor needs administrator rights. Run this from an elevated terminal.");
                    return 2;
                }

                stderr.WriteLine($"Counting packets for {seconds} seconds. Reproduce the problem now.");
                stdout.WriteLine(InsightJson.Serialize(PacketCounters.Capture(seconds), redact));
                return 0;
            }

            default:
                return Unknown(args[0], stderr);
        }
    }

    private static string BenchmarkPath(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agent", "benchmarks", $"{name}.json");

    private static int Unknown(string option, TextWriter stderr)
    {
        stderr.WriteLine($"Unknown network option: {option}");
        return 2;
    }
}
