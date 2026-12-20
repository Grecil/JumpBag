using System.Buffers.Binary;
using System.Text;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Naming the drivers behind a blue screen from a small dump, without a debugger.</summary>
public sealed class TriageDumpTests
{
    private const ulong Kernel = 0xFFFFF80600000000;
    private const ulong Graphics = 0xFFFFF80610000000;
    private const ulong Vendor = 0xFFFFF80620000000;

    private static readonly Dictionary<string, string?> Makers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ntoskrnl.exe"] = "Microsoft Corporation",
        ["dxgkrnl.sys"] = "Microsoft Corporation",
        ["nvlddmkm.sys"] = "NVIDIA Corporation",
    };

    /// <summary>A minimal 64-bit triage dump: header, TRIAGE_DUMP at 0x2000, driver list, string pool and stack.</summary>
    private static byte[] Dump(uint code, ulong[] parameters, ulong[] stack, (string Name, ulong Base, uint Size)[]? drivers = null, int type = 4)
    {
        drivers ??= [("\\SystemRoot\\system32\\ntoskrnl.exe", Kernel, 0x1000000), ("dxgkrnl.sys", Graphics, 0x100000), ("nvlddmkm.sys", Vendor, 0x100000)];
        var dump = new byte[0x8000];
        "PAGEDU64"u8.CopyTo(dump);
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0x38), code);
        for (var i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(dump.AsSpan(0x40 + (8 * i)), parameters.ElementAtOrDefault(i));
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0xF98), (uint)type);

        const int list = 0x3000, pool = 0x5000, calls = 0x6000;
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0x2028), calls);
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0x202C), (uint)(stack.Length * 8));
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0x2030), list);
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0x2034), (uint)drivers.Length);

        var at = pool;
        for (var i = 0; i < drivers.Length; i++)
        {
            var entry = list + (i * 0x90);
            BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(entry), (uint)at);
            BinaryPrimitives.WriteUInt64LittleEndian(dump.AsSpan(entry + 8 + 0x30), drivers[i].Base);
            BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(entry + 8 + 0x40), drivers[i].Size);
            BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(at), (uint)drivers[i].Name.Length);
            at += 4 + Encoding.Unicode.GetBytes(drivers[i].Name, dump.AsSpan(at + 4)) + 2;
        }

        for (var i = 0; i < stack.Length; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(dump.AsSpan(calls + (8 * i)), stack[i]);
        return dump;
    }

    private static DumpAnalysis Analyse(byte[] dump) => TriageDump.Analyse(dump, n => Makers.GetValueOrDefault(n))!;

    [Fact]
    public void NamesTheFirstNonMicrosoftDriverOnTheStack()
    {
        var analysis = Analyse(Dump(0x116, [0, 0, 0, 0], [0x1234, Kernel + 0x500, Graphics + 0x40, 0xFFFFC70209E71C70, Vendor + 0x2000, Kernel + 0x900]));

        Assert.Equal(["ntoskrnl.exe", "dxgkrnl.sys", "nvlddmkm.sys"], analysis.StackDrivers.Select(d => d.Name)); // in stack order, each once, full path trimmed
        Assert.Equal("nvlddmkm.sys", analysis.ProbableCause);
        Assert.Contains("NVIDIA Corporation", analysis.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void AStopCodeParameterPointingIntoADriverWins()
    {
        // 0xD1 DRIVER_IRQL_NOT_LESS_OR_EQUAL: parameter 4 is the faulting code address.
        var analysis = Analyse(Dump(0xD1, [0x10, 2, 0, Vendor + 0x77], [Kernel + 0x10, Graphics + 0x10]));

        Assert.Equal("nvlddmkm.sys", analysis.ProbableCause);
        Assert.Contains("parameter", analysis.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void WithOnlyWindowsDriversItNamesTheArea()
    {
        var analysis = Analyse(Dump(0x1A8, [0xA, 0, 0, 0], [Kernel + 0x10, Graphics + 0x10]));

        Assert.Null(analysis.ProbableCause);
        Assert.Contains("graphics stack", analysis.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void LeavesLargeDumpsAndOtherFilesAlone()
    {
        Assert.Null(TriageDump.Analyse(Dump(0x116, [], [], type: 2), _ => null)); // a kernel memory dump: no triage data
        Assert.Null(TriageDump.Analyse(Encoding.ASCII.GetBytes("MDMP not a kernel dump".PadRight(0x3000)), _ => null));
    }

    [Fact]
    public void SurvivesACorruptDriverList()
    {
        var dump = Dump(0x116, [], [Kernel + 0x10]);
        BinaryPrimitives.WriteUInt32LittleEndian(dump.AsSpan(0x2034), 100_000); // impossible count

        Assert.Null(TriageDump.Analyse(dump, _ => null));
    }

    [Fact]
    public void TheFindingNamesTheCauseAndOtherMakersOnly()
    {
        var text = CrashCollector.Explain(new DumpAnalysis(
            [new StackDriver("ntoskrnl.exe", "Microsoft Corporation"), new StackDriver("dxgkrnl.sys", "Microsoft Corporation"), new StackDriver("nvlddmkm.sys", "NVIDIA Corporation")],
            "nvlddmkm.sys",
            "the first driver on the crashing stack not made by Microsoft (NVIDIA Corporation)"));

        Assert.Contains("the probable cause is nvlddmkm.sys", text, StringComparison.Ordinal);
        Assert.Contains("dxgkrnl.sys, nvlddmkm.sys (NVIDIA Corporation)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ntoskrnl", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsTheRealLiveKernelDumpsWhenPresent()
    {
        // Windows keeps small dumps with its kernel reports; administrators can read them.
        var wer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\WER\ReportQueue");
        string[] dumps;
        try
        {
            dumps = Directory.Exists(wer) ? Directory.GetFiles(wer, "*.dmp", SearchOption.AllDirectories) : [];
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        foreach (var dump in dumps.Where(d => new FileInfo(d).Length < 4_000_000).Take(3))
        {
            var analysis = TriageDump.Analyse(dump);
            Assert.NotNull(analysis);
            Assert.NotEmpty(analysis.StackDrivers);
            Assert.All(analysis.StackDrivers, d => Assert.DoesNotContain('\\', d.Name));
        }
    }
}
