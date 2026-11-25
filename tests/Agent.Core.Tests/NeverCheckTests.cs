using Agent.Engine;

namespace Agent.Core.Tests;

/// <summary>The Never list on parsed commands: what a line-by-line text match missed, and what it wrongly flagged.</summary>
public sealed class NeverCheckTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "agent-never-tests", Guid.NewGuid().ToString("N"));

    public NeverCheckTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private List<string> Check(string script)
    {
        var path = Path.Combine(folder, "probe.ps1");
        File.WriteAllText(path, script);
        return NeverCheck.Problems(path);
    }

    [Theory]
    [InlineData("function F {\n    Set-MpPreference `\n        -DisableRealtimeMonitoring `\n        $true\n}", "turning off Microsoft Defender")] // split with backticks
    [InlineData("function F {\n    $p = @{ Path = 'HKLM:\\SOFTWARE\\x'; Name = 'EnableLUA'; Value = 0 }\n    Set-ItemProperty @p\n}", "User Account Control")] // splatted
    [InlineData("function F { ri C:\\Windows\\System32\\drivers\\x.sys }", "System32")] // alias
    [InlineData("function F { $w = $null; $w.DownloadString('https://example.com/x.ps1') }", "running code from strings")] // a method call
    [InlineData("function F { bcdedit.exe /set '{current}' safeboot minimal }", "boot configuration")]
    public void CatchesWhatTextMatchingMissed(string script, string expected)
    {
        Assert.Contains(Check(script), p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("function F {\n    # bcdedit /set would be refused\n    Write-Output 'Run bcdedit /set yourself if you must'\n}")] // comment and string
    [InlineData("function F { bcdedit /enum }")]
    [InlineData("function F { Remove-Item -LiteralPath $env:TEMP\\agent-cache -Recurse }")]
    public void LeavesHarmlessScriptsAlone(string script)
    {
        Assert.Empty(Check(script));
    }

    [Fact]
    public void EveryShippedScriptPasses()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Agent.slnx")))
            dir = dir.Parent;
        foreach (var script in Directory.GetFiles(Path.Combine(dir!.FullName, "packs"), "*.ps1", SearchOption.AllDirectories).Where(f => !f.Contains(@"\tests\", StringComparison.Ordinal)))
            Assert.Empty(NeverCheck.Problems(script));
    }
}
