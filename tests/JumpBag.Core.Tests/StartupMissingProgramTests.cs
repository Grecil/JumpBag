using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Startup entries left behind by uninstalled apps: the program they start no longer exists.</summary>
public sealed class StartupMissingProgramTests
{
    [Theory]
    [InlineData("\"C:\\Program Files\\Vendor\\app.exe\" --minimized", "C:\\Program Files\\Vendor\\app.exe")]
    [InlineData("C:\\Program Files\\Vendor\\app.exe --minimized", "C:\\Program Files\\Vendor\\app.exe")] // unquoted, with spaces
    [InlineData("C:\\Tools\\run.cmd /quiet", "C:\\Tools\\run.cmd")]
    [InlineData("ctfmon.exe", "ctfmon.exe")]
    [InlineData("", null)]
    public void FindsTheProgram(string command, string? expected) =>
        Assert.Equal(expected, StartupCollector.ProgramPath(command));

    // The Startup folder sits under "Start Menu", so an unquoted script path would be cut at the space.
    [Fact]
    public void AStartupFolderScriptKeepsItsFullPath()
    {
        const string script = @"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\sync.bat";
        Assert.Equal(script, StartupCollector.ProgramPath(StartupCollector.CommandLine(script, null)));
    }

    [Fact]
    public void CommandLineDoesNotQuoteTwice()
    {
        Assert.Equal("\"C:\\a b\\x.exe\" -y", StartupCollector.CommandLine("\"C:\\a b\\x.exe\"", "-y"));
        Assert.Equal("\"C:\\a b\\x.exe\" -y", StartupCollector.CommandLine("  \"C:\\a b\\x.exe\"", "-y"));
    }

    [Fact]
    public void CommandLineReturnsNullWhenProgramIsMissing()
    {
        Assert.Null(StartupCollector.CommandLine(null, "x"));
        Assert.Null(StartupCollector.CommandLine("   ", "x"));
    }

    [Fact]
    public void ExpandsEnvironmentVariables() =>
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe"),
            StartupCollector.ProgramPath("%SystemRoot%\\notepad.exe /x"), ignoreCase: true);

    [Fact]
    public void OnlyAnEnabledEntryWithAMissingProgramIsAFinding()
    {
        var items = new[]
        {
            new StartupItem("Gone", @"C:\Gone\gone.exe", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", Enabled: true) { ProgramMissing = true },
            new StartupItem("GoneButOff", @"C:\Gone\off.exe", @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", Enabled: false) { ProgramMissing = true },
            new StartupItem("Here", @"C:\Windows\notepad.exe", @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", Enabled: true),
        };

        var findings = StartupCollector.Findings(items, []);

        var finding = Assert.Single(findings);
        Assert.Contains("'Gone'", finding, StringComparison.Ordinal);
        Assert.Contains("startup.user-item.disable", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsOnThisPcWithoutErrors()
    {
        var report = StartupCollector.Collect();

        // Every finding names an entry that is enabled and really points at a missing file.
        Assert.All(report.Items.Where(i => i.ProgramMissing), i => Assert.False(File.Exists(StartupCollector.ProgramPath(i.Command))));
        Assert.Equal(report.Items.Count(i => i.ProgramMissing && i.Enabled) + report.ScheduledTasks.Count(t => t.ProgramMissing && t.Enabled), report.Findings.Count);
    }

    // The finding suggests turning a working entry off, so "missing" must mean Windows said not found.
    [Fact]
    public void AccessDeniedIsNotMissing() =>
        Assert.False(StartupCollector.IsMissing(@"C:\Locked\app.exe", _ => null));

    [Fact]
    public void NotFoundIsMissing() =>
        Assert.True(StartupCollector.IsMissing(@"C:\Gone\app.exe", _ => false));

    [Fact]
    public void A32BitEntryForSystem32IsFoundInSysWow64()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var wow = Path.Combine(windows, "SysWOW64", "legacy.exe");

        Assert.False(StartupCollector.IsMissing(Path.Combine(windows, "System32", "legacy.exe"), p => p.Equals(wow, StringComparison.OrdinalIgnoreCase)));
        Assert.True(StartupCollector.IsMissing(Path.Combine(windows, "System32", "legacy.exe"), _ => false));
    }

    [Fact]
    public void ARealMissingFileIsMissingAndARealFileIsNot()
    {
        Assert.True(StartupCollector.IsMissing(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "app.exe")));
        Assert.False(StartupCollector.IsMissing(Environment.ProcessPath));
    }
}
