using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>App crashes explained by the faulting module and exception code.</summary>
public sealed class AppCrashCausesTests
{
    [Theory]
    [InlineData("game.exe", "nvwgf2umx.dll", "0xc0000005", "NVIDIA graphics driver")]
    [InlineData("game.exe", "amdxx64.dll", "0xc0000005", "AMD graphics driver")]
    [InlineData("game.exe", "RTSSHooks64.dll", "0xc0000005", "overlay")]
    [InlineData("tool.exe", "KERNELBASE.dll", "0xe0434352", "ID 1026")]
    [InlineData("tool.exe", "ntdll.dll", "0xc0000374", "Windows' core")]
    [InlineData("tool.exe", "MSVCP140.dll", "0xc0000409", "Visual C++ Redistributable")]
    [InlineData("tool.exe", "tool.exe", "0xc0000005", "the app's own code")]
    [InlineData("tool.exe", "plugin.dll", "0xdeadbeef", "exception 0xdeadbeef")]
    public void ExplainsTheModuleAndCode(string app, string module, string code, string expected)
    {
        Assert.Contains(expected, AppCrashCauses.Meaning(app, module, code), StringComparison.Ordinal);
    }

    [Fact]
    public void GroupsRepeatsAndPutsTheMostFrequentFirst()
    {
        var now = DateTime.Now;
        var causes = AppCrashCauses.Group(
        [
            ("Game.exe", "nvwgf2umx.dll", "0xc0000005", now.AddDays(-3)),
            ("game.exe", "NVWGF2UMX.DLL", "0xc0000005", now.AddDays(-1)),
            ("game.exe", "nvwgf2umx.dll", "0xc0000409", now),
            ("tool.exe", "tool.exe", "0xc0000005", now),
        ]);

        Assert.Equal(3, causes.Count);
        Assert.Equal(2, causes[0].Count); // the same app, module and code, whatever the case
        Assert.Equal(now.AddDays(-1), causes[0].Last);
    }
}
