using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace JumpBag.Core.Network;

public sealed record AdapterPackets(string Adapter, long Received, long Sent);

public sealed record PacketDrops(string Component, string Direction, string Reason, long Packets);

public sealed record PacketCountersReport
{
    public int Seconds { get; init; }
    public List<AdapterPackets> Adapters { get; init; } = [];
    public List<PacketDrops> Drops { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Counts packets and drops per network component with Windows' Packet Monitor (pktmon), in
/// counters-only mode: no packet contents are recorded and nothing is written to disk. Run only
/// with the user's consent, as administrator. Always stops the monitor it started.
/// </summary>
public static class PacketCounters
{
    public static PacketCountersReport Capture(int seconds)
    {
        seconds = Math.Clamp(seconds, 5, 300);
        var pktmon = Path.Combine(Environment.SystemDirectory, "pktmon.exe");
        if (!File.Exists(pktmon))
            return new PacketCountersReport { Seconds = 0, Notes = ["Packet Monitor (pktmon) is not part of this Windows version."] };

        // Ctrl+C and closing the window end the process without the finally below, and the monitor would go on counting.
        var ours = false;
        var signals = new[] { PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP }
            .Select(signal => PosixSignalRegistration.Create(signal, _ => Stop())).ToList();

        void Stop()
        {
            if (Interlocked.Exchange(ref ours, false))
                Run(pktmon, "stop");
        }

        try
        {
            return Capture(pktmon, seconds, () => ours = true);
        }
        finally
        {
            Stop();
            signals.ForEach(s => s.Dispose());
        }
    }

    private static PacketCountersReport Capture(string pktmon, int seconds, Action started)
    {
        var (exitCode, startOutput) = Run(pktmon, "start --capture --counters-only");
        if (exitCode != 0)
        {
            // Most often another capture is running. It isn't ours, so it is left alone.
            return new PacketCountersReport { Seconds = 0, Notes = [$"Packet Monitor could not start (exit code {exitCode}): {startOutput.Trim()}"] };
        }

        started();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        var (_, flows) = Run(pktmon, "counters --json");
        var (_, drops) = Run(pktmon, "counters --type drop --json");
        var report = Parse(flows, drops) with { Seconds = seconds };
        return report with { Findings = Findings(report) };
    }

    private static (int ExitCode, string Output) Run(string file, string arguments)
    {
        var result = ProcessRunner.Run(file, arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries), TimeSpan.FromSeconds(60))
            ?? throw new InvalidOperationException("pktmon did not start.");
        if (result.TimedOut)
            throw new TimeoutException($"pktmon {arguments} didn't finish within a minute and was stopped.");
        return (result.ExitCode, result.Output + result.Error);
    }

    /// <summary>Reads pktmon's JSON: groups (one per adapter), their components, and each component's counters.</summary>
    internal static PacketCountersReport Parse(string flowsJson, string dropsJson)
    {
        var notes = new List<string>();
        var adapters = new List<AdapterPackets>();
        foreach (var group in Groups(flowsJson, notes))
        {
            var name = Text(group, "Group") ?? "unknown";
            var nic = Components(group).FirstOrDefault(c => Text(c, "Name") == name);
            if (nic.ValueKind != JsonValueKind.Object)
                continue;

            // An adapter's own component shows what crossed the wire; take the busiest edge to avoid counting twice.
            var counters = Counters(nic).Where(c => Text(c, "Type")?.StartsWith("Flow", StringComparison.OrdinalIgnoreCase) == true).ToList();
            adapters.Add(new AdapterPackets(name,
                counters.Select(c => Packets(c, "Inbound")).DefaultIfEmpty(0).Max(),
                counters.Select(c => Packets(c, "Outbound")).DefaultIfEmpty(0).Max()));
        }

        var drops = new List<PacketDrops>();
        foreach (var group in Groups(dropsJson, notes))
        {
            foreach (var component in Components(group))
            {
                foreach (var counter in Counters(component))
                {
                    foreach (var direction in new[] { "Inbound", "Outbound" })
                    {
                        var packets = Packets(counter, direction);
                        if (packets <= 0)
                            continue;

                        var side = counter.TryGetProperty(direction, out var d) ? d : default;
                        var reason = Text(side, "DropReason") ?? Text(side, "Reason") ?? Text(counter, "DropReason") ?? "unknown";
                        drops.Add(new PacketDrops(Text(component, "Name") ?? "unknown", direction == "Inbound" ? "in" : "out", reason, packets));
                    }
                }
            }
        }

        return new PacketCountersReport
        {
            Adapters = adapters.Where(a => a.Received + a.Sent > 0).OrderByDescending(a => a.Received + a.Sent).ToList(),
            Drops = drops.OrderByDescending(d => d.Packets).Take(30).ToList(),
            Notes = notes,
        };
    }

    internal static List<string> Findings(PacketCountersReport report)
    {
        var findings = new List<string>();
        if (report.Adapters.Count == 0)
            findings.Add("No packets crossed any adapter during the capture. Reproduce the problem while capturing.");

        var filtered = report.Drops.Where(d => d.Component.Contains("WFP", StringComparison.OrdinalIgnoreCase) || d.Reason.Contains("filter", StringComparison.OrdinalIgnoreCase)).Sum(d => d.Packets);
        if (filtered > 0)
            findings.Add(string.Create(CultureInfo.InvariantCulture, $"{filtered} packets were dropped by the Windows Filtering Platform: a firewall rule or security software blocked them."));

        var total = report.Drops.Sum(d => d.Packets);
        if (total > filtered)
            findings.Add(string.Create(CultureInfo.InvariantCulture, $"{total - filtered} packets were dropped elsewhere in the network stack (see drops for the component and reason)."));
        if (total == 0 && report.Adapters.Count > 0)
            findings.Add("No packets were dropped: the problem is not inside this PC's network stack.");
        return findings;
    }

    private static List<JsonElement> Groups(string json, List<string> notes)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(e => e.Clone()).ToList()
                : [];
        }
        catch (JsonException)
        {
            notes.Add("Packet Monitor's counters could not be read.");
            return [];
        }
    }

    private static IEnumerable<JsonElement> Components(JsonElement group) =>
        group.ValueKind == JsonValueKind.Object && group.TryGetProperty("Components", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static IEnumerable<JsonElement> Counters(JsonElement component) =>
        component.ValueKind == JsonValueKind.Object && component.TryGetProperty("Counters", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static long Packets(JsonElement counter, string direction) =>
        counter.TryGetProperty(direction, out var side) && side.ValueKind == JsonValueKind.Object
        && side.TryGetProperty("Packets", out var packets) && packets.TryGetInt64(out var value) ? value : 0;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
