using System.ComponentModel;
using System.Diagnostics;

namespace JumpBag.Core.Insight;

public sealed record ProcessGroup(string Name, int Instances, long WorkingSetBytes, string WorkingSet, long PrivateBytes, double CpuPercent);

public sealed record MemoryReport
{
    public long? TotalBytes { get; init; }
    public long? AvailableBytes { get; init; }
    public double? UsedPercent { get; init; }
    public long? CommittedBytes { get; init; }
    public long? CommitLimitBytes { get; init; }
    public int ProcessCount { get; init; }
    public List<ProcessGroup> TopByMemory { get; init; } = [];
    public List<ProcessGroup> TopByCpu { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

public static class MemoryCollector
{
    /// <summary>Groups processes by name and samples CPU over <paramref name="sampleMilliseconds"/>.</summary>
    public static MemoryReport Collect(int top = 15, int sampleMilliseconds = 1000)
    {
        var notes = new List<string>();
        var os = Wmi.Query(Wmi.Cimv2, "SELECT TotalVisibleMemorySize, FreePhysicalMemory, TotalVirtualMemorySize, FreeVirtualMemory FROM Win32_OperatingSystem", notes, "Memory").FirstOrDefault();

        var before = CpuTimes();
        var started = Stopwatch.StartNew();
        Thread.Sleep(sampleMilliseconds);
        var after = Sample();
        var elapsedMs = started.Elapsed.TotalMilliseconds;

        var groups = after
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var cpuMs = group.Sum(p => before.TryGetValue(p.Id, out var earlier) && p.CpuMs >= earlier ? p.CpuMs - earlier : 0);
                var workingSet = group.Sum(p => p.WorkingSet);
                return new ProcessGroup(
                    group.Key,
                    group.Count(),
                    workingSet,
                    Bytes.Format(workingSet),
                    group.Sum(p => p.Private),
                    Math.Round(100 * cpuMs / elapsedMs / Environment.ProcessorCount, 1));
            })
            .ToList();

        long? total = os is null ? null : Wmi.Long(os, "TotalVisibleMemorySize") * 1024;
        long? free = os is null ? null : Wmi.Long(os, "FreePhysicalMemory") * 1024;
        long? virtualTotal = os is null ? null : Wmi.Long(os, "TotalVirtualMemorySize") * 1024;
        long? virtualFree = os is null ? null : Wmi.Long(os, "FreeVirtualMemory") * 1024;

        notes.Add("Working set is the memory a process is using right now, close to what Task Manager shows.");
        if (groups.Any(g => g.Name.StartsWith("vmmem", StringComparison.OrdinalIgnoreCase)))
            notes.Add("vmmem / vmmemWSL is the memory used by WSL or other virtual machines.");

        return new MemoryReport
        {
            TotalBytes = total,
            AvailableBytes = free,
            UsedPercent = total is > 0 && free is { } f ? Math.Round(100d * (total.Value - f) / total.Value, 1) : null,
            CommittedBytes = virtualTotal is { } vt && virtualFree is { } vf ? vt - vf : null,
            CommitLimitBytes = virtualTotal,
            ProcessCount = after.Count,
            TopByMemory = groups.OrderByDescending(g => g.WorkingSetBytes).Take(top).ToList(),
            TopByCpu = groups.Where(g => g.CpuPercent > 0).OrderByDescending(g => g.CpuPercent).Take(top).ToList(),
            Notes = notes,
        };
    }

    private sealed record ProcessSample(int Id, string Name, long WorkingSet, long Private, double CpuMs);

    private static Dictionary<int, double> CpuTimes() => Sample().ToDictionary(p => p.Id, p => p.CpuMs);

    private static List<ProcessSample> Sample()
    {
        var samples = new List<ProcessSample>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    double cpu;
                    try
                    {
                        cpu = process.TotalProcessorTime.TotalMilliseconds;
                    }
                    catch (Exception ex) when (ex is Win32Exception or NotSupportedException or InvalidOperationException)
                    {
                        cpu = 0; // protected processes don't expose CPU time to normal users
                    }

                    samples.Add(new ProcessSample(process.Id, process.ProcessName, process.WorkingSet64, process.PrivateMemorySize64, cpu));
                }
                catch (InvalidOperationException)
                {
                    // The process exited while we looked at it.
                }
            }
        }

        return samples;
    }
}
