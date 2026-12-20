using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace JumpBag.Core.Insight;

/// <summary>One pool tag: the memory drivers allocated under it, and allocations not yet freed.</summary>
public sealed record PoolTag(string Tag, long PagedMb, long NonPagedMb, long Outstanding, string? Owner)
{
    public long TotalMb => PagedMb + NonPagedMb;
}

/// <summary>A tag that grew since an earlier sample taken in the same boot.</summary>
public sealed record PoolGrowth(string Tag, long FromMb, long ToMb, double Hours, string? Owner);

public sealed record HandleHeavyProcess(string Name, int Handles);

public sealed record KernelMemoryReport
{
    public long NonPagedPoolMb { get; init; }
    public long PagedPoolMb { get; init; }
    public long RamMb { get; init; }
    public double UptimeHours { get; init; }

    /// <summary>The tags holding the most pool memory.</summary>
    public List<PoolTag> TopTags { get; init; } = [];

    /// <summary>Growth since the earliest sample saved in this boot (jumpbag kernel-memory --remember).</summary>
    public List<PoolGrowth> Growth { get; init; } = [];
    public DateTimeOffset? ComparedWith { get; init; }

    /// <summary>Event tracing sessions running, and how many Windows allows.</summary>
    public List<string> TraceSessions { get; init; } = [];
    public int TraceSessionLimit { get; init; }

    public List<HandleHeavyProcess> HandleHeavyProcesses { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Kernel memory: the paged and nonpaged pools, the pool tags using most of them (with the driver behind each
/// where it can be named), growth since a sample saved earlier in the same boot, event tracing sessions against
/// Windows' limit, and processes holding huge numbers of handles. Read-only unless asked to remember a sample.
/// </summary>
public static class KernelMemoryCollector
{
    private const int Top = 15;

    public static KernelMemoryReport Collect(bool remember = false)
    {
        var notes = new List<string>();
        var (nonPaged, paged, ram) = Totals();
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var tags = Tags(notes);
        var top = tags.OrderByDescending(t => t.Item2 + t.Item3).Take(Top)
            .Select(t => new PoolTag(t.Item1, t.Item2 / (1024 * 1024), t.Item3 / (1024 * 1024), t.Item4, Owner(t.Item1)))
            .ToList();
        NameUnknownOwners(top, notes);

        var bootTime = DateTimeOffset.Now - uptime;
        var history = Samples.Load();
        var earlier = history.Where(s => Math.Abs((s.Boot - bootTime).TotalMinutes) < 5).OrderBy(s => s.Time).FirstOrDefault();
        var growth = earlier is null ? [] : Growth(earlier, top, DateTimeOffset.Now);
        if (remember)
        {
            Samples.Save(history, new Sample(DateTimeOffset.Now, bootTime, tags.Where(t => t.Item2 + t.Item3 >= 8L * 1024 * 1024).ToDictionary(t => t.Item1, t => (t.Item2 + t.Item3) / (1024 * 1024))), notes);
        }

        var (sessions, limit) = TraceSessions(notes);
        var report = new KernelMemoryReport
        {
            NonPagedPoolMb = nonPaged,
            PagedPoolMb = paged,
            RamMb = ram,
            UptimeHours = Math.Round(uptime.TotalHours, 1),
            TopTags = top,
            Growth = growth,
            ComparedWith = earlier?.Time,
            TraceSessions = sessions,
            TraceSessionLimit = limit,
            HandleHeavyProcesses = HandleHeavy(),
            Notes = notes,
        };
        if (earlier is null)
            notes.Add("No earlier sample from this boot to compare with. A leak shows as growth: run again with remember, then again hours later.");
        return report with { Findings = Findings(report) };
    }

    // ----- totals -----

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public int Size;
        public IntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public int HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation info, int size);

    private static (long NonPaged, long Paged, long Ram) Totals()
    {
        if (!GetPerformanceInfo(out var info, Marshal.SizeOf<PerformanceInformation>()))
            return (0, 0, 0);
        long Mb(IntPtr pages) => (long)pages * (long)info.PageSize / (1024 * 1024);
        return (Mb(info.KernelNonpaged), Mb(info.KernelPaged), Mb(info.PhysicalTotal));
    }

    // ----- pool tags -----

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returned);

    /// <summary>SystemPoolTagInformation (22): per tag on x64, Tag(4) PagedAllocs(4) PagedFrees(4) pad(4) PagedUsed(8) NonPagedAllocs(4) NonPagedFrees(4) NonPagedUsed(8).</summary>
    private static List<(string, long, long, long)> Tags(List<string> notes)
    {
        var size = 1 << 20;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(22, buffer, size, out var needed);
                if (status == unchecked((int)0xC0000004)) // STATUS_INFO_LENGTH_MISMATCH
                {
                    size = Math.Max(size * 2, needed + 4096);
                    continue;
                }

                if (status != 0)
                {
                    notes.Add($"Pool tags couldn't be read (0x{status:X8}).");
                    return [];
                }

                var count = Marshal.ReadInt32(buffer);
                var tags = new List<(string, long, long, long)>(count);
                var raw = new byte[4];
                for (var i = 0; i < count; i++)
                {
                    var entry = buffer + 8 + (i * 40);
                    Marshal.Copy(entry, raw, 0, 4);
                    var outstanding = (long)(uint)Marshal.ReadInt32(entry, 24) - (uint)Marshal.ReadInt32(entry, 28);
                    tags.Add((TagText(raw), Marshal.ReadInt64(entry, 16), Marshal.ReadInt64(entry, 32), outstanding));
                }

                return tags;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        notes.Add("Pool tags couldn't be read (too many).");
        return [];
    }

    private static string TagText(byte[] raw) => new([.. raw.Select(b => b is >= 0x20 and < 0x7F ? (char)b : '?')]);

    /// <summary>The usual owners of common tags (from Microsoft's pooltag list and drivers' own docs).</summary>
    internal static string? Owner(string tag) => tag switch
    {
        "EtwB" or "EtwR" or "EtwG" => "event tracing (ETW) buffers: grows with the number of trace sessions",
        "MmSt" or "MmCa" or "MmRe" => "Windows' memory manager (file mapping and cache metadata); grows with open and recently used files",
        "NVRM" or "Nvlk" => "NVIDIA graphics driver (nvlddmkm.sys)",
        "ConT" or "Cont" => "contiguous memory drivers reserve (often graphics, network and audio drivers)",
        "FMfn" or "FMfc" or "FMsl" => "the filter manager's per-file data: antivirus, backup and sync file system filters",
        "NtfF" or "Ntff" or "NtFs" or "NtfE" => "NTFS file system structures; grows with open files",
        "Toke" => "access tokens: a process leaking handles to tokens",
        "File" or "Even" or "Proc" or "Thre" or "ObNm" => "kernel objects behind handles: a process leaking handles",
        "AfdB" or "AfdE" or "AfdC" => "network sockets (afd.sys): a program leaking connections",
        "smNp" or "SmKm" => "memory compression's store",
        "Vi54" or "Vi52" => "Hyper-V (VM and container memory)",
        "TcpE" or "TcpL" or "Tcpt" or "TcpB" => "TCP/IP connections",
        "Wfpn" or "WfpE" or "Wfpf" => "the Windows Filtering Platform: firewall, VPN and security software network filters",
        "Ddk " => "drivers that allocate without their own tag",
        "Irp " => "I/O requests in flight: a driver not completing them",
        _ => null,
    };

    /// <summary>
    /// For a big tag with no known owner, finds which driver files contain its four bytes, as Microsoft's
    /// documentation does with findstr over System32\drivers. Only for tags of 100 MB or more.
    /// </summary>
    private static void NameUnknownOwners(List<PoolTag> top, List<string> notes)
    {
        var unknown = top.Where(t => t.Owner is null && t.TotalMb >= 100 && t.Tag.All(c => c != '?')).ToList();
        if (unknown.Count == 0)
            return;

        var drivers = Path.Combine(Environment.SystemDirectory, "drivers");
        var found = new Dictionary<string, List<string>>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(drivers, "*.sys"))
            {
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var tag in unknown)
                {
                    if (bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(tag.Tag)) >= 0)
                        (found.TryGetValue(tag.Tag, out var list) ? list : found[tag.Tag] = []).Add(Path.GetFileName(file));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add("Driver files couldn't be searched for pool tags.");
            return;
        }

        for (var i = 0; i < top.Count; i++)
        {
            if (found.TryGetValue(top[i].Tag, out var files) && files.Count is > 0 and <= 5)
                top[i] = top[i] with { Owner = $"found in {string.Join(", ", files)} (a driver file containing this tag)" };
        }
    }

    // ----- growth -----

    internal sealed record Sample(DateTimeOffset Time, DateTimeOffset Boot, Dictionary<string, long> TagsMb);

    internal static List<PoolGrowth> Growth(Sample earlier, List<PoolTag> now, DateTimeOffset at)
    {
        var hours = Math.Round((at - earlier.Time).TotalHours, 1);
        return now
            .Select(t => (Tag: t, Before: earlier.TagsMb.GetValueOrDefault(t.Tag)))
            .Where(x => x.Tag.TotalMb - x.Before >= 50)
            .Select(x => new PoolGrowth(x.Tag.Tag, x.Before, x.Tag.TotalMb, hours, x.Tag.Owner))
            .OrderByDescending(g => g.ToMb - g.FromMb)
            .ToList();
    }

    private static class Samples
    {
        private static string File => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "kernel-memory-samples.json");

        public static List<Sample> Load()
        {
            try
            {
                return System.IO.File.Exists(File) ? JsonSerializer.Deserialize<List<Sample>>(System.IO.File.ReadAllText(File)) ?? [] : [];
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        /// <summary>Keeps the last 20 samples; pool sizes only, nothing about the person.</summary>
        public static void Save(List<Sample> history, Sample sample, List<string> notes)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File)!);
                System.IO.File.WriteAllText(File, JsonSerializer.Serialize(history.Append(sample).OrderBy(s => s.Time).TakeLast(20).ToList()));
                notes.Add("Saved this sample to compare with later.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add("The sample couldn't be saved.");
            }
        }
    }

    // ----- trace sessions -----

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int QueryAllTracesW(IntPtr[] properties, int count, out int sessions);

    /// <summary>
    /// Running ETW sessions (QueryAllTraces; EVENT_TRACE_PROPERTIES with the logger name at its end) and the
    /// limit: 64 unless EtwMaxLoggers raises it.
    /// </summary>
    private static (List<string> Names, int Limit) TraceSessions(List<string> notes)
    {
        const int max = 128, header = 0x78, size = header + 2048;
        var limit = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\WMI", "EtwMaxLoggers", null) is int configured ? configured : 64;
        var props = new IntPtr[max];
        try
        {
            for (var i = 0; i < max; i++)
            {
                props[i] = Marshal.AllocHGlobal(size);
                for (var b = 0; b < size; b += 8)
                    Marshal.WriteInt64(props[i], b, 0);
                Marshal.WriteInt32(props[i], 0, size); // Wnode.BufferSize
                Marshal.WriteInt32(props[i], 0x74, header); // LoggerNameOffset
                Marshal.WriteInt32(props[i], 0x70, header + 1024); // LogFileNameOffset
            }

            var rc = QueryAllTracesW(props, max, out var count);
            if (rc != 0 && rc != 234) // 234: more data
            {
                notes.Add(rc == 5 ? "Event tracing sessions need administrator rights to list." : $"Event tracing sessions couldn't be listed ({rc}).");
                return ([], limit);
            }

            var names = new List<string>();
            for (var i = 0; i < Math.Min(count, max); i++)
                names.Add(Marshal.PtrToStringUni(props[i] + header) ?? "");
            return (names, limit);
        }
        finally
        {
            foreach (var p in props.Where(p => p != IntPtr.Zero))
                Marshal.FreeHGlobal(p);
        }
    }

    private static List<HandleHeavyProcess> HandleHeavy()
    {
        var heavy = new List<HandleHeavyProcess>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.HandleCount >= 20_000 && process.Id != 4)
                        heavy.Add(new HandleHeavyProcess(process.ProcessName, process.HandleCount));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Gone, or not ours to read.
                }
            }
        }

        return [.. heavy.OrderByDescending(p => p.Handles).Take(5)];
    }

    // ----- findings -----

    internal static List<string> Findings(KernelMemoryReport r)
    {
        var findings = new List<string>();
        var biggest = r.TopTags.FirstOrDefault();
        string Who(PoolTag t) => t.Owner is null ? $"tag {t.Tag}" : $"tag {t.Tag}, {t.Owner}";

        if (r.RamMb > 0 && r.NonPagedPoolMb > Math.Max(1024, r.RamMb / 10))
            findings.Add($"Nonpaged pool, memory the kernel can never page out, is {r.NonPagedPoolMb} MB ({100 * r.NonPagedPoolMb / r.RamMb}% of RAM){(biggest is null ? "" : $"; the largest user is {Who(biggest)} with {biggest.TotalMb} MB")}. A driver leaking it makes the PC slow and eventually unstable until a restart.");
        if (r.RamMb > 0 && r.PagedPoolMb > Math.Max(4096, r.RamMb / 4))
            findings.Add($"Paged pool is {r.PagedPoolMb} MB, unusually large{(biggest is null ? "" : $"; the largest user is {Who(biggest)} with {biggest.TotalMb} MB")}.");

        foreach (var g in r.Growth)
            findings.Add($"Pool tag {g.Tag} grew from {g.FromMb} MB to {g.ToMb} MB in {g.Hours} hour(s) without a restart{(g.Owner is null ? "" : $" ({g.Owner})")}. That isn't proof of a leak: the kernel also uses more as more programs run. Compare again in a few hours. If it grows every time, while the PC does the same work, the driver behind it leaks: update or remove it. A restart only buys time.");

        // From three quarters of the limit: a few more programs starting sessions reach it.
        if (r.TraceSessionLimit > 0 && r.TraceSessions.Count * 4 >= r.TraceSessionLimit * 3)
        {
            var vendor = r.TraceSessions.Where(n => !n.StartsWith("EventLog-Microsoft", StringComparison.OrdinalIgnoreCase) && (n.Contains("Lenovo", StringComparison.OrdinalIgnoreCase) || n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || n.Contains("Intel", StringComparison.OrdinalIgnoreCase) || n.Contains("Dell", StringComparison.OrdinalIgnoreCase) || n.Contains("HP", StringComparison.Ordinal) || n.Contains("ASUS", StringComparison.OrdinalIgnoreCase) || n.Contains("PCManager", StringComparison.OrdinalIgnoreCase) || Guid.TryParse(n, out _))).ToList();
            findings.Add($"{r.TraceSessions.Count} of Windows' {r.TraceSessionLimit} event tracing sessions are running. At the limit, programs and Windows features that start tracing fail (error 1450, \"insufficient system resources\"), and each session holds kernel buffers (tag EtwB). {(vendor.Count > 0 ? $"Sessions from vendor tools include {string.Join(", ", vendor.Take(6))}; removing tools you don't use frees them." : "")}".TrimEnd());
        }

        foreach (var p in r.HandleHeavyProcesses.Where(p => p.Handles >= 50_000))
            findings.Add($"{p.Name} holds {p.Handles.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} handles. A program that keeps opening handles without closing them grows the kernel's memory (tags such as Toke, File and Even); restarting it frees them, updating it fixes it.");

        return findings;
    }
}
