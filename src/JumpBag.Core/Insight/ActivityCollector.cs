using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

public sealed record ProcessActivity(string Name, int Pid, double CpuPercent, double ReadMBps, double WriteMBps);

public sealed record GpuActivity(string Name, int Pid, double Percent, string Engine);

public sealed record GpuMemoryUse(string Name, int Pid, double DedicatedMB);

public sealed record GpuAdapter(string Name, double? DedicatedTotalMB, double DedicatedUsedMB, double SharedUsedMB);

/// <summary>
/// What nvidia-smi says about an NVIDIA card. SlowedBy: what holds its clock back right now. The two totals count
/// the time since the driver started counting, so they also show heat from a game that has closed by now.
/// </summary>
public sealed record NvidiaReading(string Name, int? TemperatureC, double? PowerWatts, double? PowerLimitWatts, List<string> SlowedBy)
{
    public double? SecondsSlowedByHeat { get; init; }
    public double? SecondsSlowedByPowerSupply { get; init; }
}

public sealed record DiskActivity(string Disk, int ActivePercent, double QueueLength, double ReadMBps, double WriteMBps);

public sealed record ActivityReport
{
    public double SampleSeconds { get; init; }
    public double CpuPercent { get; init; }

    /// <summary>What JumpBag itself used meanwhile (this report, and any other tool the agent runs at the same time). Not in CpuPercent or the lists.</summary>
    public double JumpBagCpuPercent { get; init; }
    public List<ProcessActivity> TopCpu { get; init; } = [];
    public List<ProcessActivity> TopDisk { get; init; } = [];
    public List<DiskActivity> Disks { get; init; } = [];
    public List<GpuActivity> TopGpu { get; init; } = [];
    public List<GpuMemoryUse> TopVideoMemory { get; init; } = [];
    public List<GpuAdapter> Gpus { get; init; } = [];

    /// <summary>Temperature, power and throttling, for NVIDIA cards only: their driver comes with a program that reads them.</summary>
    public List<NvidiaReading> Nvidia { get; init; } = [];

    /// <summary>Windows' own background work running now (updates, scans, indexing), which explains a busy PC for a while.</summary>
    public List<string> BackgroundWork { get; init; } = [];

    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// What is busy right now, over a short sample: CPU and disk I/O per process, how busy each disk is, GPU
/// engines and video memory per process and adapter, and Windows' own background work. Read-only.
/// </summary>
public static partial class ActivityCollector
{
    private static readonly (string Process, string Meaning)[] Maintenance =
    [
        ("TiWorker", "Windows is installing updates or turning features on or off (TiWorker); it can keep the disk and CPU busy for a while, especially after Patch Tuesday."),
        ("TrustedInstaller", "Windows' servicing (TrustedInstaller) is running: updates or features are being applied."),
        ("MoUsoCoreWorker", "Windows Update is scanning or downloading (MoUsoCoreWorker)."),
        ("MsMpEng", "Microsoft Defender is running (MsMpEng); a scan keeps the disk and CPU busy until it finishes."),
        ("SearchIndexer", "Windows Search is indexing files (SearchIndexer); after a big copy or a Windows update it can run for hours."),
        ("SearchProtocolHost", "Windows Search is reading files to index them (SearchProtocolHost)."),
        ("CompatTelRunner", "Windows' compatibility telemetry is scanning installed programs (CompatTelRunner); it ends by itself."),
        ("Defrag", "A drive is being optimized (defrag or TRIM)."),
        ("OneDrive", "OneDrive is syncing files."),
    ];

    public static ActivityReport Collect(int sampleMs = 1000)
    {
        var notes = new List<string>();
        var first = Snapshot();
        DiskCounters(notes);
        GpuEngines(notes);
        var watch = Stopwatch.StartNew();
        Thread.Sleep(sampleMs);
        var second = Snapshot();
        var seconds = watch.Elapsed.TotalSeconds;
        var disks = DiskCounters(notes);
        var engines = GpuEngines(notes);

        var cores = Environment.ProcessorCount;
        var processes = new List<ProcessActivity>();
        foreach (var (pid, now) in second)
        {
            if (!first.TryGetValue(pid, out var before) || before.Name != now.Name)
                continue;
            processes.Add(new ProcessActivity(now.Name, pid,
                Math.Round((now.Cpu - before.Cpu).TotalSeconds / seconds / cores * 100, 1),
                Math.Round((now.Read - before.Read) / seconds / 1048576, 2),
                Math.Round((now.Write - before.Write) / seconds / 1048576, 2)));
        }

        var names = second.ToDictionary(p => p.Key, p => p.Value.Name);
        var gpu = engines
            .GroupBy(e => (e.Pid, e.Engine))
            .Select(g => new GpuActivity(names.GetValueOrDefault(g.Key.Pid, $"pid {g.Key.Pid}"), g.Key.Pid, Math.Round(g.Sum(e => e.Percent), 1), g.Key.Engine))
            .Where(g => g.Percent >= 1)
            .OrderByDescending(g => g.Percent)
            .Take(6)
            .ToList();

        var (adapters, memory) = GpuMemory(names, notes);
        // These processes often sit idle (SearchIndexer always runs; TiWorker lingers after updates), so
        // they only count when they were actually working during the sample.
        var background = Maintenance
            .Where(m => m.Meaning.Length > 0 && processes.Any(p => p.Name.Equals(m.Process, StringComparison.OrdinalIgnoreCase) && (p.CpuPercent >= 3 || p.ReadMBps + p.WriteMBps >= 2)))
            .Select(m => m.Meaning)
            .ToList();

        var own = TakeOut(processes, Environment.ProcessId, notes);
        var report = new ActivityReport
        {
            SampleSeconds = Math.Round(seconds, 1),
            CpuPercent = Math.Round(Math.Min(100, processes.Where(p => p.Pid != 0).Sum(p => p.CpuPercent)), 1),
            JumpBagCpuPercent = own,
            TopCpu = processes.Where(p => p.Pid != 0 && p.CpuPercent >= 0.5).OrderByDescending(p => p.CpuPercent).Take(8).ToList(),
            TopDisk = processes.Where(p => p.ReadMBps + p.WriteMBps >= 0.1).OrderByDescending(p => p.ReadMBps + p.WriteMBps).Take(8).ToList(),
            Disks = disks,
            TopGpu = gpu,
            TopVideoMemory = memory,
            Gpus = adapters,
            Nvidia = Nvidia(notes),
            BackgroundWork = background,
            Notes = notes,
        };
        return report with { Findings = Findings(report) };
    }

    /// <summary>Takes JumpBag's own process out of the list, and returns the processor time it used. Its other checks also load WMI, which only a note can say.</summary>
    internal static double TakeOut(List<ProcessActivity> processes, int self, List<string> notes)
    {
        var own = processes.Where(p => p.Pid == self).Sum(p => p.CpuPercent);
        processes.RemoveAll(p => p.Pid == self);
        if (own >= 5)
            notes.Add($"JumpBag itself used {own:0}% of the processor during this sample, for this check and any others running at the same time. The numbers here leave that out, but WmiPrvSE and the disk can still be busy because of it. For a clean reading, run this again when no other check is running.");
        return own;
    }

    // ----- processes -----

    private sealed record Sample(string Name, TimeSpan Cpu, ulong Read, ulong Write);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>CPU time and bytes read and written per process. Processes this account can't open are left out.</summary>
    private static Dictionary<int, Sample> Snapshot()
    {
        const int QueryLimited = 0x1000;
        var result = new Dictionary<int, Sample>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var handle = OpenProcess(QueryLimited, false, process.Id);
                if (handle == IntPtr.Zero)
                    continue;
                try
                {
                    if (GetProcessTimes(handle, out _, out _, out var kernel, out var user) && GetProcessIoCounters(handle, out var io))
                        result[process.Id] = new Sample(process.ProcessName, TimeSpan.FromTicks(kernel + user), io.ReadTransferCount, io.WriteTransferCount);
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
        }

        return result;
    }

    // ----- disks (performance counters through WMI) -----

    private static List<DiskActivity> DiskCounters(List<string> notes) =>
        Wmi.Query(Wmi.Cimv2, "SELECT Name, PercentIdleTime, AvgDiskQueueLength, DiskReadBytesPersec, DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name <> '_Total'", notes, "Disk activity")
            .Select(d => new DiskActivity(
                Wmi.Str(d, "Name") ?? "",
                Math.Clamp(100 - (Wmi.Int(d, "PercentIdleTime") ?? 100), 0, 100),
                Wmi.Long(d, "AvgDiskQueueLength") ?? 0,
                Math.Round((Wmi.Long(d, "DiskReadBytesPersec") ?? 0) / 1048576.0, 2),
                Math.Round((Wmi.Long(d, "DiskWriteBytesPersec") ?? 0) / 1048576.0, 2)))
            .ToList();

    // ----- GPU (performance counters through WMI; adapter names from DirectX's registry) -----

    [GeneratedRegex(@"^pid_(\d+)_luid_0x([0-9A-Fa-f]+)_0x([0-9A-Fa-f]+)_phys_\d+(?:_eng_\d+_engtype_(\w+))?")]
    private static partial Regex GpuInstance();

    private static List<(int Pid, string Engine, double Percent)> GpuEngines(List<string> notes)
    {
        var engines = new List<(int, string, double)>();
        foreach (var e in Wmi.Query(Wmi.Cimv2, "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine", notes, "GPU activity"))
        {
            if (GpuInstance().Match(Wmi.Str(e, "Name") ?? "") is { Success: true } m && (Wmi.Long(e, "UtilizationPercentage") ?? 0) is > 0 and var percent)
                engines.Add((int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[4].Value, percent));
        }

        return engines;
    }

    private static (List<GpuAdapter> Adapters, List<GpuMemoryUse> Processes) GpuMemory(Dictionary<int, string> names, List<string> notes)
    {
        var known = AdapterNames();
        string Adapter(string low) => known.GetValueOrDefault(Convert.ToInt64(low, 16)).Name ?? $"GPU {low}";

        var adapters = Wmi.Query(Wmi.Cimv2, "SELECT Name, DedicatedUsage, SharedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory", notes, "GPU memory")
            .Select(a => (Match: Regex.Match(Wmi.Str(a, "Name") ?? "", "luid_0x[0-9A-Fa-f]+_0x([0-9A-Fa-f]+)"), Dedicated: Wmi.Long(a, "DedicatedUsage") ?? 0, Shared: Wmi.Long(a, "SharedUsage") ?? 0))
            .Where(a => a.Match.Success)
            .Select(a =>
            {
                var luid = Convert.ToInt64(a.Match.Groups[1].Value, 16);
                var total = known.TryGetValue(luid, out var info) && info.Dedicated > 0 ? Math.Round(info.Dedicated / 1048576.0) : (double?)null;
                return new GpuAdapter(Adapter(a.Match.Groups[1].Value), total, Math.Round(a.Dedicated / 1048576.0), Math.Round(a.Shared / 1048576.0));
            })
            .Where(a => a.DedicatedTotalMB is not null || a.DedicatedUsedMB > 0)
            .ToList();

        var processes = Wmi.Query(Wmi.Cimv2, "SELECT Name, DedicatedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory", notes, "GPU memory per process")
            .Select(p => (Match: GpuInstance().Match(Wmi.Str(p, "Name") ?? ""), Dedicated: Wmi.Long(p, "DedicatedUsage") ?? 0))
            .Where(p => p.Match.Success && p.Dedicated > 50 * 1048576L)
            .GroupBy(p => int.Parse(p.Match.Groups[1].Value, CultureInfo.InvariantCulture))
            .Select(g => new GpuMemoryUse(names.GetValueOrDefault(g.Key, $"pid {g.Key}"), g.Key, Math.Round(g.Sum(p => p.Dedicated) / 1048576.0)))
            .OrderByDescending(p => p.DedicatedMB)
            .Take(6)
            .ToList();
        return (adapters, processes);
    }

    /// <summary>HKLM\SOFTWARE\Microsoft\DirectX\{adapter}: Description, AdapterLuid and DedicatedVideoMemory per GPU.</summary>
    private static Dictionary<long, (string Name, long Dedicated)> AdapterNames()
    {
        var result = new Dictionary<long, (string, long)>();
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
        foreach (var name in root?.GetSubKeyNames() ?? [])
        {
            using var key = root!.OpenSubKey(name);
            if (key?.GetValue("Description") is string description && key.GetValue("AdapterLuid") is long luid)
                result[luid & 0xFFFFFFFF] = (description, key.GetValue("DedicatedVideoMemory") is long dedicated ? dedicated : 0);
        }

        return result;
    }

    // ----- NVIDIA temperature, power and throttling -----

    private static List<NvidiaReading> Nvidia(List<string> notes)
    {
        var smi = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(smi))
            return [];

        // Older drivers don't know the counters, and one unknown field fails the whole query: hence two.
        string? Query(string fields) =>
            ProcessRunner.Run(smi, [$"--query-gpu={fields}", "--format=csv,noheader,nounits"], TimeSpan.FromSeconds(5), notes) is { Succeeded: true } result ? result.Output : null;
        return ParseNvidia(
            Query("name,temperature.gpu,power.draw,enforced.power.limit,clocks_throttle_reasons.active"),
            Query("clocks_event_reasons_counters.sw_thermal_slowdown,clocks_event_reasons_counters.hw_thermal_slowdown,clocks_event_reasons_counters.hw_power_brake_slowdown"));
    }

    /// <summary>One line for each card, in the same order in both. A value that the card doesn't have reads "[N/A]".</summary>
    internal static List<NvidiaReading> ParseNvidia(string? readings, string? counters)
    {
        static List<string[]> Lines(string? text) => [.. (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split(',', StringSplitOptions.TrimEntries))];
        static double? Number(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
        static double? Seconds(double? microseconds) => microseconds is { } value ? Math.Round(value / 1_000_000, 1) : null;

        var totals = Lines(counters).Where(c => c.Length == 3).ToList();
        var cards = Lines(readings).Where(r => r.Length == 5).ToList();
        return [.. cards.Select((r, i) =>
        {
            var reasons = long.TryParse(r[4].Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits) ? bits : 0;
            var total = totals.Count == cards.Count ? totals[i] : null;
            return new NvidiaReading(r[0], (int?)Number(r[1]), Number(r[2]), Number(r[3]), SlowedBy(reasons))
            {
                SecondsSlowedByHeat = total is null ? null : Seconds(Number(total[0]) is null && Number(total[1]) is null ? null : (Number(total[0]) ?? 0) + (Number(total[1]) ?? 0)),
                SecondsSlowedByPowerSupply = total is null ? null : Seconds(Number(total[2])),
            };
        })];
    }

    /// <summary>The bits of NVML's clocks event reasons that mean less speed than the card could give. Idle, sync and display settings are left out.</summary>
    private static List<string> SlowedBy(long bits)
    {
        var reasons = new List<string>();
        if ((bits & (0x20 | 0x40)) != 0)
            reasons.Add("heat");
        if ((bits & 0x80) != 0)
            reasons.Add("power supply");
        if ((bits & 0x8) != 0 && reasons.Count == 0)
            reasons.Add("hardware protection");
        if ((bits & 0x4) != 0)
            reasons.Add("power limit");
        return reasons;
    }

    // ----- findings -----

    internal static List<string> Findings(ActivityReport r)
    {
        var findings = new List<string>();
        foreach (var disk in r.Disks.Where(d => d.ActivePercent >= 90))
        {
            var top = r.TopDisk.Take(3).Select(p => $"{p.Name} ({p.ReadMBps + p.WriteMBps:0.#} MB/s)").ToList();
            findings.Add($"Disk {disk.Disk} is {disk.ActivePercent}% busy (queue {disk.QueueLength:0.#}). {(top.Count > 0 ? "Reading and writing most (network and files already in memory count too): " + string.Join(", ", top) + "." : "")} A disk at 100% makes everything feel slow; on a hard drive (not an SSD) that's common and an SSD is the real fix.");
        }

        if (r.CpuPercent >= 90 && r.TopCpu.Count > 0)
            findings.Add($"The processor is {r.CpuPercent:0}% busy; most of it is {string.Join(", ", r.TopCpu.Take(3).Select(p => $"{p.Name} ({p.CpuPercent:0}%)"))}.");

        foreach (var g in r.TopGpu.Where(g => g.Percent >= 90))
            findings.Add($"{g.Name} keeps the GPU's {g.Engine} engine {g.Percent:0}% busy.");

        foreach (var adapter in r.Gpus.Where(a => a.DedicatedTotalMB > 0 && a.DedicatedUsedMB / a.DedicatedTotalMB >= 0.9))
            findings.Add($"{adapter.Name}'s video memory is nearly full ({adapter.DedicatedUsedMB:0} of {adapter.DedicatedTotalMB:0} MB); games and apps then spill into slower shared memory and stutter. Biggest users: {string.Join(", ", r.TopVideoMemory.Take(3).Select(p => $"{p.Name} ({p.DedicatedMB:0} MB)"))}.");

        foreach (var card in r.Nvidia)
        {
            var temperature = card.TemperatureC is { } degrees ? $" ({degrees} °C)" : "";
            if (card.SlowedBy.Contains("heat"))
                findings.Add($"{card.Name} is too hot{temperature} and slows itself down right now. Clean its fans and vents and give it air; the graphics playbook has the steps.");
            else if (card.SecondsSlowedByHeat >= 60)
                findings.Add($"{card.Name} got too hot earlier and slowed itself down for {Duration(card.SecondsSlowedByHeat.Value)} in total. It isn't doing that now{temperature}. Clean its fans and vents and give it air, if games or long jobs get slower over time.");

            if (card.SlowedBy.Contains("power supply"))
                findings.Add($"{card.Name} slows down right now because its power supply told it to. On a desktop, check the card's power cables and whether the power supply is strong enough. On a laptop, use the charger it came with.");
            else if (card.SecondsSlowedByPowerSupply >= 60)
                findings.Add($"{card.Name} slowed down earlier for {Duration(card.SecondsSlowedByPowerSupply.Value)} in total because its power supply told it to. On a desktop, check the card's power cables and whether the power supply is strong enough. On a laptop, use the charger it came with.");
        }

        if (r.BackgroundWork.Count > 0 && (r.Disks.Any(d => d.ActivePercent >= 50) || r.CpuPercent >= 50))
            findings.Add("Some of the load is Windows' own background work (see backgroundWork); it ends by itself. Leave the PC on and plugged in for a while rather than stopping it.");

        return findings;
    }

    private static string Duration(double seconds) => seconds < 120 ? $"{seconds:0} seconds" : seconds < 7200 ? $"{seconds / 60:0} minutes" : $"{seconds / 3600:0} hours";
}
