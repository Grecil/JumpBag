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
    public void FindsTheProgram(string command, string expected) =>
        Assert.Contains(expected, StartupCollector.Readings(command));

    [Fact]
    public void AnEmptyCommandHasNoProgram()
    {
        Assert.Empty(StartupCollector.Readings(""));
        Assert.Empty(StartupCollector.Readings(null));
        Assert.Empty(StartupCollector.Readings("\"\""));
    }

    // The Startup folder sits under "Start Menu", so an unquoted script path would be cut at the space.
    // Windows tries each longer part of an unquoted line, and adds .exe. So must we before saying a program is gone.
    [Theory]
    [InlineData(@"C:\Program Files\My Tool\agent -min", @"C:\Program Files\My Tool\agent.exe")]
    [InlineData(@"C:\Program Files\My Tool\agent", @"C:\Program Files\My Tool\agent.exe")]
    [InlineData(@"C:\Program Files\My Tool\start.cmd /quiet", @"C:\Program Files\My Tool\start.cmd")]
    [InlineData("\"C:\\Program Files\\My Tool\\agent\" -min", @"C:\Program Files\My Tool\agent.exe")]
    [InlineData(@"C:\Program Files\My Tool\agent.exe /log C:\temp files\a.log", @"C:\Program Files\My Tool\agent.exe")]
    public void AProgramIsMissingOnlyWhenNoReadingOfTheLineFindsIt(string command, string there)
    {
        Assert.False(StartupCollector.IsMissing(command, p => p.Equals(there, StringComparison.OrdinalIgnoreCase)));
        Assert.True(StartupCollector.IsMissing(command, _ => false));
    }

    [Fact]
    public void ArgumentsThatCantBeAPathDontHideAMissingProgram()
    {
        // Asking Windows about the whole line gives "invalid name", which is no answer.
        Assert.True(StartupCollector.IsMissing(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "app") + " /x:\"a b\" |"));
        Assert.True(StartupCollector.IsMissing(@"C:\Gone\app.exe \\server\share", p => p.Contains("server", StringComparison.Ordinal) ? null : false));
    }

    [Fact]
    public void AProgramOnADriveThatIsntThereNowMayStillExist()
    {
        // An unplugged or locked drive, or a network drive that an elevated terminal doesn't have.
        var letter = "ZYXWVUTSRQPONMLKJIHGFE".First(l => !Directory.Exists(l + @":\"));

        Assert.False(StartupCollector.IsMissing($"\"{letter}:\\Tools\\app.exe\" --minimized"));
        Assert.False(StartupCollector.IsMissing($@"{letter}:\Tools\app.exe"));
    }

    [Fact]
    public void ARunOnceEntryIsNotSuggestedForTurningOff()
    {
        // Windows removes a RunOnce entry when it runs it, and the disable actions look only in Run and the Startup folder.
        var item = new StartupItem("Cleanup", @"C:\Gone\app.exe", @"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce", true) { ProgramMissing = true };

        Assert.Empty(StartupCollector.Findings([item], []));
        Assert.Contains("startup.user-item.disable", Assert.Single(StartupCollector.Findings([item with { Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run" }], [])), StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderOnTheWayIsNotTheProgram()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "My")).FullName;
        try
        {
            Assert.True(StartupCollector.IsMissing(folder + @" Tool\app.exe"));
            Assert.False(StartupCollector.IsMissing(folder)); // an entry can open a folder
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }
    }

    [Fact]
    public void AStartupFolderScriptKeepsItsFullPath()
    {
        const string script = @"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\sync.bat";
        Assert.Equal([script], StartupCollector.Readings(StartupCollector.CommandLine(script, null)));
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
            Assert.Single(StartupCollector.Readings("%SystemRoot%\\notepad.exe /x")), ignoreCase: true);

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
        Assert.All(report.Items.Where(i => i.ProgramMissing), i => Assert.DoesNotContain(StartupCollector.Readings(i.Command), File.Exists));
        Assert.Equal(report.Items.Count(i => i.ProgramMissing && i.Enabled && !i.Location.Contains(@"\RunOnce", StringComparison.Ordinal)) + report.ScheduledTasks.Count(t => t.ProgramMissing && t.Enabled), report.Findings.Count);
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
