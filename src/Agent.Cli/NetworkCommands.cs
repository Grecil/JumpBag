using System.Globalization;
using Agent.Core.Insight;
using Agent.Core.Network;

/// <summary>agent network diagnose | wifi | connections. All read-only.</summary>
internal static class NetworkCommands
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            stderr.WriteLine("Usage: agent network diagnose [--deep] | wifi [--no-scan] [--days N] | connections [--top N] | capture [--seconds N] --consent");
            return 2;
        }

        var redact = !args.Contains("--no-redact");
        var options = args.Skip(1).Where(a => a != "--no-redact").ToArray();
        switch (args[0])
        {
            case "diagnose":
                if (options.Any(o => o != "--deep"))
                    return Unknown(options.First(o => o != "--deep"), stderr);
                stdout.WriteLine(InsightJson.Serialize(NetworkDiagnoser.Run(deep: options.Contains("--deep")), redact));
                return 0;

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

    private static int Unknown(string option, TextWriter stderr)
    {
        stderr.WriteLine($"Unknown network option: {option}");
        return 2;
    }
}
