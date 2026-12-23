using System.Diagnostics;
using System.Text;
using JumpBag.Engine;
using JumpBag.Engine.Session;

namespace JumpBag.Core.Tests;

/// <summary>exec's hazard checks and journal, and the process-tree checks a session relies on.</summary>
public sealed class SessionTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "jumpbag-session-tests", Guid.NewGuid().ToString("N"));

    public SessionTests() => Directory.CreateDirectory(scratch);

    public void Dispose() => Directory.Delete(scratch, recursive: true);

    [Theory]
    [InlineData("bcdedit.exe", new[] { "/set", "{current}", "safeboot", "minimal" }, "boot")]
    [InlineData(@"C:\Windows\System32\cmd.exe", new[] { "/c", "netsh", "advfirewall", "set", "allprofiles", "state", "off" }, "security")]
    [InlineData("powershell.exe", new[] { "-NoProfile", "-Command", "Set-MpPreference -DisableRealtimeMonitoring $true" }, "security")]
    [InlineData("pwsh", new[] { "-c", "Format-Volume -DriveLetter D" }, "disk")]
    [InlineData("powershell.exe", new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "bcdedit /set {current} safeboot minimal" }, "boot")] // options, then the command
    [InlineData("cmd.exe", new[] { "/d", "/c", "echo ok & diskpart /s wipe.txt" }, "disk")] // cmd's own switches, then a chain
    [InlineData("sc.exe", new[] { "config", "RpcSs", "start=", "disabled" }, "core-service")]
    [InlineData("sc.exe", new[] { "delete", "Dhcp" }, "core-service")]
    [InlineData("reg.exe", new[] { "add", @"HKLM\SYSTEM\CurrentControlSet\Services\RpcSs", "/v", "Start", "/t", "REG_DWORD", "/d", "4", "/f" }, "core-service")]
    [InlineData("reg.exe", new[] { "delete", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\notepad.exe", "/f" }, "sign-in")]
    [InlineData("takeown.exe", new[] { "/f", @"C:\Windows\System32\drivers" }, "system-files")]
    [InlineData("icacls.exe", new[] { @"C:\Windows\System32\drivers", "/grant", "Users:F" }, "system-files")]
    [InlineData("powershell.exe", new[] { "-Command", "sc.exe config WinDefend start= disabled" }, "core-service")] // sc inside PowerShell
    [InlineData("powershell.exe", new[] { "-Command", "Set-Service RpcSs -StartupType Disabled" }, "core-service")]
    [InlineData("powershell.exe", new[] { "-Command", "Set-Service -Name Dhcp -StartupType Manual" }, "core-service")]
    [InlineData("powershell.exe", new[] { "-Command", "Set-Service RpcSs -PassThru -StartupType Disabled" }, "core-service")] // a switch first
    [InlineData("powershell.exe", new[] { "-Command", "Set-Service -Name:RpcSs -StartupType:Disabled" }, "core-service")] // colon-bound values
    [InlineData("powershell.exe", new[] { "-Command", "if ($true) { & sc.exe config RpcSs start= disabled }" }, "core-service")] // & and a block
    [InlineData("powershell.exe", new[] { "-Command", "reg delete 'HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon' /v Shell /f" }, "sign-in")] // single quotes
    [InlineData("powershell.exe", new[] { "-Command", "cmd /c sc config RpcSs start= disabled" }, "core-service")]
    [InlineData("icacls.exe", new[] { @"C:\Windows\System32\drivers", "/remove:g", "Users" }, "system-files")]
    [InlineData("sc.exe", new[] { "config", "RpcSs", "binPath=", @"C:\x.exe" }, "core-service")]
    public void FindsHazardsInCommandLines(string program, string[] arguments, string kind) =>
        Assert.Contains(ExecRunner.FindHazards(program, arguments), h => h.Kind == kind);

    [Fact]
    public void ReadsARelativeScriptFromTheCommandsFolder()
    {
        File.WriteAllText(Path.Combine(scratch, "tweak.ps1"), "bcdedit /set {current} testsigning on");

        Assert.Contains(ExecRunner.FindHazards("powershell.exe", ["-File", @".\tweak.ps1"], scratch), h => h.Kind == "boot");
    }

    private const string RegHeader = "Windows Registry Editor Version 5.00\r\n\r\n";

    [Theory]
    [InlineData("reg.exe", new[] { "import", "tweak.reg" })]
    [InlineData("regedit.exe", new[] { "/s", "tweak.reg" })]
    [InlineData("cmd.exe", new[] { "/c", "reg import tweak.reg" })]
    [InlineData("powershell.exe", new[] { "-Command", @"reg import .\tweak.reg" })]
    [InlineData("powershell.exe", new[] { "-Command", "regedit /s tweak.reg" })]
    public void FindsHazardsInAnImportedRegFile(string program, string[] arguments)
    {
        // As regedit exports it: UTF-16 with a byte order mark.
        File.WriteAllText(Path.Combine(scratch, "tweak.reg"),
            RegHeader + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System]\r\n\"EnableLUA\"=dword:00000000\r\n", Encoding.Unicode);

        Assert.Contains(ExecRunner.FindHazards(program, arguments, scratch), h => h.Kind == "security");
    }

    [Theory]
    [InlineData("[HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Services\\RpcSs]\r\n\"Start\"=dword:00000004", "core-service")]
    [InlineData("[HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Services\\RpcSs]\r\n\"Start\"=dword:00000002", null)] // left on
    [InlineData("[-HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon]", "sign-in")] // deletes the key
    [InlineData("[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon]\r\n\"Shell\"=-", "sign-in")] // deletes the value
    [InlineData("[HKEY_CURRENT_USER\\Software\\Classes\\ms-settings\\shell\\open\\command]\r\n@=\"x.exe\"", "sign-in")] // the default value
    [InlineData("; [HKEY_LOCAL_MACHINE\\SAM]\r\n; \"x\"=\"y\"", null)] // a comment
    [InlineData("[HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced]\r\n\"HideFileExt\"=dword:00000000", null)]
    public void ReadsEachKeyAndValueOfARegFile(string content, string? kind)
    {
        File.WriteAllText(Path.Combine(scratch, "tweak.reg"), RegHeader + content + "\r\n");

        Assert.Equal(kind, ExecRunner.FindHazards("reg.exe", ["import", "tweak.reg"], scratch).SingleOrDefault()?.Kind);
    }

    [Theory]
    [InlineData("sc.exe", new[] { "config", "Fax", "start=", "disabled" })] // not a core service
    [InlineData("sc.exe", new[] { "config", "RpcSs", "start=", "auto" })] // turned back on
    [InlineData("icacls.exe", new[] { @"C:\Windows\System32\drivers" })] // only reads
    [InlineData("cmd.exe", new[] { "/c", "dir & echo done" })]
    [InlineData("powershell.exe", new[] { "-Command", "<# sc.exe config RpcSs start= disabled #> Get-Service RpcSs" })] // a comment
    [InlineData("powershell.exe", new[] { "-Command", "$note = @'\nsc.exe config RpcSs start= disabled\n'@; $note" })] // a here-string
    [InlineData("powershell.exe", new[] { "-Command", "Set-Service Fax -StartupType Disabled" })] // not a core service
    [InlineData("powershell.exe", new[] { "-Command", "Set-Service RpcSs -StartupType Automatic" })] // turned back on
    public void OrdinaryNativeCommandsHaveNone(string program, string[] arguments) => Assert.Empty(ExecRunner.FindHazards(program, arguments));

    [Fact]
    public void NothingRunsDuringASafetyStop()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        journal.SetSafetyStop("test");

        var reply = new ExecRunner(journal).Run(new SessionRequest { Op = "exec", Program = "cmd.exe", Arguments = ["/c", "echo hello"] }, _ => { });

        Assert.Equal("refused", reply.Type);
        Assert.Contains("safety stop", reply.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingRunsWhileAChangeIsInterrupted()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        journal.Save(new JournalEntry { Id = "20991231-000000-crash9", Started = DateTimeOffset.Now, ActionId = "x.y", Outcome = Outcomes.Applying });

        var reply = new ExecRunner(journal).Run(new SessionRequest { Op = "exec", Program = "cmd.exe", Arguments = ["/c", "echo hello"] }, _ => { });

        Assert.Equal("refused", reply.Type);
        Assert.Contains("interrupted", reply.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyThisProgramRunningAForwardedCommandSkipsTheJournal()
    {
        var self = Environment.ProcessPath!; // the test host: dotnet.exe or testhost.exe
        var hostedDll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";
        var underDotnet = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        List<string> Args(params string[] rest) => underDotnet ? [hostedDll, .. rest] : [.. rest];

        Assert.True(ExecRunner.IsOwnForwardedCommand(new SessionRequest { Program = self, Arguments = Args("run", "x"), Forwarded = true }));
        Assert.False(ExecRunner.IsOwnForwardedCommand(new SessionRequest { Program = self, Arguments = Args("run", "x"), Forwarded = false }));
        Assert.False(ExecRunner.IsOwnForwardedCommand(new SessionRequest { Program = self, Arguments = Args("exec", "x"), Forwarded = true })); // not a forwarded command
        Assert.False(ExecRunner.IsOwnForwardedCommand(new SessionRequest { Program = @"C:\Windows\System32\cmd.exe", Arguments = ["run"], Forwarded = true }));
        if (underDotnet)
            Assert.False(ExecRunner.IsOwnForwardedCommand(new SessionRequest { Program = self, Arguments = [@"C:\other\tool.dll", "run"], Forwarded = true })); // another DLL under the same host
    }

    [Fact]
    public void FindsHazardsInEncodedPowerShell()
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("bcdedit /set {current} testsigning on"));

        Assert.Contains(ExecRunner.FindHazards("powershell.exe", ["-EncodedCommand", encoded]), h => h.Kind == "boot");
    }

    [Theory]
    [InlineData("whoami.exe", new[] { "/groups" })]
    [InlineData("powershell.exe", new[] { "-Command", "Get-Service WinDefend" })]
    [InlineData("bcdedit.exe", new[] { "/enum" })]
    public void OrdinaryCommandsHaveNone(string program, string[] arguments) => Assert.Empty(ExecRunner.FindHazards(program, arguments));

    [Fact]
    public void AHazardDoesntRunWithoutAYes()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));

        var reply = new ExecRunner(journal).Run(new SessionRequest { Op = "exec", Program = "bcdedit.exe", Arguments = ["/set", "{current}", "safeboot", "minimal"] }, _ => { });

        Assert.Equal("refused", reply.Type);
        Assert.Contains("HAZARD", reply.Text, StringComparison.Ordinal);
        Assert.Empty(journal.List());
    }

    [Fact]
    public void JournalsTheCommandItsExitAndItsOutput()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var output = new List<string>();

        var reply = new ExecRunner(journal).Run(new SessionRequest { Op = "exec", Program = "cmd.exe", Arguments = ["/c", "echo hello& exit 3"] }, r => output.Add(r.Text!));

        Assert.Equal(3, reply.Code);
        Assert.Contains("hello", output);
        var entry = journal.Load(reply.Entry!)!;
        Assert.Equal(ExecRunner.ActionId, entry.ActionId);
        Assert.Equal(Outcomes.Failed, entry.Outcome);
        Assert.Contains(entry.Steps, s => s.Detail.Contains("hello", StringComparison.Ordinal));
        Assert.True(entry.Irreversible);
    }

    [Fact]
    public void ExecReturnsSoonWhenABackgroundChildKeepsTheOutputOpen()
    {
        var clock = Stopwatch.StartNew();

        // cmd exits at once; the ping it started keeps the output pipe open for about a minute.
        var reply = new ExecRunner(new Journal(Path.Combine(scratch, "journal"))).Run(new SessionRequest { Op = "exec", Program = "cmd.exe", Arguments = ["/c", "start /b ping -n 60 127.0.0.1"], TimeoutSeconds = 120 }, _ => { });

        Assert.Equal("exit", reply.Type);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(40), $"took {clock.Elapsed}");
    }

    [Fact]
    public void ACommandCutShortDoesntBlockLaterChanges()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        journal.Save(new JournalEntry { Id = "20991231-000000-exec01", Started = DateTimeOffset.Now, ActionId = ExecRunner.ActionId, Outcome = Outcomes.Applying });

        Assert.Empty(journal.MarkInterrupted());
    }

    [Fact]
    public void ThisProcessDescendsFromItsParentButNotFromAStranger()
    {
        var parent = ProcessTree.Parents()[Environment.ProcessId];
        var me = ProcessTree.Identify(Environment.ProcessId)!;

        Assert.True(ProcessTree.Descends(Environment.ProcessId, ProcessTree.Identify(parent)!));
        Assert.True(ProcessTree.Descends(Environment.ProcessId, me));
        Assert.False(ProcessTree.Descends(Environment.ProcessId, me with { Started = me.Started.AddMinutes(-5) })); // a reused id
        Assert.False(ProcessTree.Descends(parent, me));
    }

    [Fact]
    public void ADesktopOrServiceHostOwnsNoSession()
    {
        // The Run box and a shortcut start jumpbag from explorer, a scheduled task from svchost.
        var host = Process.GetProcessesByName("explorer").Concat(Process.GetProcessesByName("svchost"))
            .Select(p => ProcessTree.Identify(p.Id)).FirstOrDefault(p => p is not null);

        Assert.NotNull(host);
        Assert.Null(ProcessTree.Agent(host.Id));
    }

    /// <summary>The way up from the process that runs jumpbag, nearest first, and the owner's place in it (-1: none).</summary>
    [Theory]
    [InlineData("explorer", -1)] // the Run box, a shortcut
    [InlineData("Taskmgr explorer", -1)] // Task Manager's "Run new task"
    [InlineData("PowerToys.PowerLauncher PowerToys explorer", -1)] // PowerToys Run
    [InlineData("WindowsTerminal explorer", -1)] // a terminal profile that starts jumpbag itself
    [InlineData("svchost services", -1)] // a scheduled task that starts jumpbag itself
    [InlineData("pwsh WindowsTerminal explorer", 0)]
    [InlineData("bash cmd WindowsTerminal explorer", 1)] // the outermost shell
    [InlineData("powershell svchost services", 0)] // a scheduled script
    [InlineData("bash claude pwsh WindowsTerminal explorer", 1)]
    [InlineData("claude WindowsTerminal explorer", 0)]
    [InlineData("bash node cmd svchost services", 2)] // an agent run by node, from a scheduled task
    [InlineData("pwsh Code Code Code explorer", 3)] // VS Code's terminal: the main process
    [InlineData("jumpbag-mcp Claude Claude explorer", 2)] // Claude Desktop's MCP server
    [InlineData("bash claude node T3Code T3Code explorer", 1)]
    [InlineData("pwsh", 0)] // the shell's parent is gone
    public void FindsTheAgentOnTheWayUp(string names, int owner)
    {
        var (parents, processes) = Tree(names);

        Assert.Equal(owner < 0 ? null : processes[100 + owner], ProcessTree.Agent(100, Started, parents, processes.GetValueOrDefault));
    }

    [Fact]
    public void AParentThatIsGoneOrHasAReusedIdOwnsNoSession()
    {
        var (parents, processes) = Tree("claude explorer");

        // Younger than the process it would have started.
        processes[100] = processes[100] with { Started = Started.AddMinutes(1) };
        Assert.Null(ProcessTree.Agent(100, Started, parents, processes.GetValueOrDefault));

        processes.Remove(100);
        Assert.Null(ProcessTree.Agent(100, Started, parents, processes.GetValueOrDefault));

        // Higher up, the shell below the reused id is the owner, not the stranger that has the id now.
        (parents, processes) = Tree("pwsh claude explorer");
        processes[101] = processes[101] with { Started = Started.AddMinutes(1) };
        Assert.Equal(processes[100], ProcessTree.Agent(100, Started, parents, processes.GetValueOrDefault));
    }

    private static readonly DateTime Started = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Processes 100, 101 and so on, each started a minute before the one below it. The last one's parent is gone.</summary>
    private static (Dictionary<int, int> Parents, Dictionary<int, ProcessIdentity> Processes) Tree(string names)
    {
        var processes = names.Split(' ').Select((name, i) => new ProcessIdentity(100 + i, Started.AddMinutes(-1 - i), name)).ToDictionary(p => p.Id);
        return (processes.Keys.ToDictionary(id => id, id => id + 1), processes);
    }

    [Fact]
    public void FindsWhereTheWayUpToTheAgentBreaksOff()
    {
        // cmd is gone while ping still runs, like the process in between when Git Bash runs a script file.
        using var between = Process.Start(new ProcessStartInfo("cmd.exe", "/c start \"\" /b ping.exe -n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        between.WaitForExit();
        using var orphan = Process.GetProcessById(ProcessTree.Parents().Single(p => p.Value == between.Id && ProcessTree.Identify(p.Key)?.Name.Equals("ping", StringComparison.OrdinalIgnoreCase) == true).Key);
        try
        {
            Assert.Equal(orphan.Id, ProcessTree.LostAt(orphan.Id)!.Id);
        }
        finally
        {
            orphan.Kill();
        }
    }

    [Fact]
    public void ARefusedScriptHearsWhatToDoInstead()
    {
        var agent = new ProcessIdentity(22684, DateTime.UtcNow, "claude");

        Assert.Contains("script.sh", SessionBroker.WhyNotYours(agent, new(12460, DateTime.UtcNow, "bash")), StringComparison.Ordinal);
        Assert.Contains("script.sh", SessionBroker.WhyNotYours(agent, new(12460, DateTime.UtcNow, "BASH")), StringComparison.Ordinal);
        Assert.DoesNotContain("script", SessionBroker.WhyNotYours(agent, new(1, DateTime.UtcNow, "notepad")), StringComparison.Ordinal);
        Assert.DoesNotContain("script", SessionBroker.WhyNotYours(agent, null), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadOnlyCommandsAreForwardedButThoseThatFixThingsArent()
    {
        Assert.Contains("events", SessionRequest.ForwardedCommands);
        Assert.Contains("registry", SessionRequest.ForwardedCommands);
        Assert.DoesNotContain("network", SessionRequest.ForwardedCommands); // network fix changes things
        Assert.DoesNotContain("repair", SessionRequest.ForwardedCommands);
        Assert.DoesNotContain("safety-stop", SessionRequest.ForwardedCommands); // the person clears stops
        Assert.DoesNotContain("exec", SessionRequest.ForwardedCommands);
    }

    [Theory]
    [InlineData(new[] { "run", "a.b.c" }, true)]
    [InlineData(new[] { "recipe", "drift", "x" }, true)]
    [InlineData(new[] { "recipe", "apply", "x", "--yes" }, true)]
    [InlineData(new[] { "recipe", "show", "https://example.com/r.git" }, false)] // git runs as the person
    [InlineData(new[] { "recipe", "export", "x" }, false)]
    [InlineData(new[] { "recipe" }, false)]
    [InlineData(new[] { "exec", "--", "x" }, false)]
    [InlineData(new string[0], false)]
    public void OnlyRecipeDriftAndApplyGoThroughTheSession(string[] args, bool forwarded) =>
        Assert.Equal(forwarded, SessionRequest.IsForwarded(args));

    [Fact]
    public void ALeftOverSessionFileIsNoSession()
    {
        // A file whose broker isn't running (this test process's id with another start time) is ignored.
        var path = SessionState.FilePath;
        var saved = File.Exists(path) ? File.ReadAllText(path) : null;
        if (saved is not null)
            return; // a real session is open on this PC: leave it alone
        try
        {
            new SessionState { State = "ready", BrokerPid = Environment.ProcessId, BrokerStarted = DateTime.UtcNow.AddDays(-1) }.Save();
            Assert.Null(SessionState.Load());
        }
        finally
        {
            SessionState.Delete();
        }
    }

    [Theory]
    [InlineData(new[] { "-NoProfile", "-Command", "Get-Date", "-Format", "o" }, "Get-Date -Format o")]
    [InlineData(new[] { "Get-Date" }, "Get-Date")]
    [InlineData(new[] { "-NoProfile" }, null)]
    public void ReadsThePowerShellAScriptRuns(string[] arguments, string? script) => Assert.Equal(script, ExecRunner.PowerShellScript(arguments));

    [Fact]
    public void ClientDisconnectMidCommandStillFinishesAndSavesTheJournalEntry()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var calls = 0;

        var reply = new ExecRunner(journal).Run(
            new SessionRequest { Op = "exec", Program = "cmd.exe", Arguments = ["/c", "echo a& echo b& echo c"] },
            _ =>
            {
                if (Interlocked.Increment(ref calls) >= 2)
                    throw new IOException("pipe closed");
            });

        Assert.Equal("exit", reply.Type);
        var entry = journal.Load(reply.Entry!)!;
        Assert.NotEqual(Outcomes.Applying, entry.Outcome);
        Assert.NotNull(entry.Finished);
    }

    [Fact]
    public void ClientDisconnectOnTimeoutStillFinishesAndSavesTheJournalEntry()
    {
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var calls = 0;

        var reply = new ExecRunner(journal).Run(
            new SessionRequest { Op = "exec", Program = "cmd.exe", Arguments = ["/c", "echo a& ping -n 4 127.0.0.1 >nul"], TimeoutSeconds = 1 },
            _ =>
            {
                if (Interlocked.Increment(ref calls) >= 2)
                    throw new IOException("pipe closed");
            });

        Assert.Equal("exit", reply.Type);
        var entry = journal.Load(reply.Entry!)!;
        Assert.NotEqual(Outcomes.Applying, entry.Outcome);
        Assert.NotNull(entry.Finished);
    }
}
