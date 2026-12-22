using System.ComponentModel;
using System.Diagnostics;
using JumpBag.Core;
using JumpBag.Core.Insight;
using JumpBag.Core.Setup;
using JumpBag.Engine;
using Microsoft.Win32;

/// <summary>
/// jumpbag setup: installs this release for the person signed in (its own folder under %LOCALAPPDATA%\JumpBag\versions,
/// with current pointing to it and on PATH), checks the MCP server answers, registers it with each client (every one
/// installed here, unless some are named) and installs the skill where the client uses one. The tray (--tray) and the
/// watcher service (--service) are off unless asked for; once on, later setups keep them.
/// skill\install.ps1 builds a release from source and runs this.
/// </summary>
internal static class SetupCommand
{
    private const string Usage = """
        Usage: jumpbag setup [<client>...] [--tray] [--service]
               jumpbag setup --remove [<client>...] [--tray] [--service]
          Installs JumpBag for you, puts it on PATH, and registers it with your AI clients: claude-code,
          claude-desktop, cursor, vscode and codex. With none named, every one installed here.
          --tray     Also start the tray icon, now and at sign-in: it shows the watcher's findings as notifications
                     and any open admin session. Off unless you ask; a later setup keeps it on.
          --service  Also install (or update) the watcher service, which turns event log events into explained
                     findings as they happen. Needs an elevated terminal. Off unless you ask.
          --remove   Unregister from those clients. With --tray or --service and no client named, remove only
                     those. With nothing named, remove everything: every client, PATH, the tray, and the service
                     (from an elevated terminal). Your journal and checkpoints stay.
        Run it from a normal terminal, not one inside an app such as Claude's. On a standard account, run
        'jumpbag setup --service' elevated (it sets up only the service), then 'jumpbag setup' from a normal terminal.
        """;

    private static string UserRoot => InstallLayout.UserRoot;

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var remove = args.Contains("--remove");
        var service = args.Contains("--service");
        var tray = args.Contains("--tray");
        var unknownOptions = args.Where(a => a.StartsWith('-') && a is not "--remove" and not "--service" and not "--tray").ToList();
        var known = McpClients.All();
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        var unknown = names.Where(n => n != "all" && known.All(c => c.Id != n)).ToList();
        if (unknownOptions.Count + unknown.Count > 0)
        {
            stderr.WriteLine($"Unknown: {string.Join(", ", unknownOptions.Concat(unknown))}");
            stderr.WriteLine(Usage);
            stderr.WriteLine("Installed here: " + string.Join(", ", known.Where(Installed).Select(c => c.Id).DefaultIfEmpty("none of them")));
            return 2;
        }

        // With no client named (or "all"), every one installed here. Removing them all also takes JumpBag off PATH and
        // removes the tray and the service; --remove with --tray or --service and no client named removes only those.
        var onlyParts = remove && (tray || service) && names.Count == 0;
        var everything = !onlyParts && (names.Count == 0 || names.Contains("all"));
        var clients = onlyParts ? [] : everything ? known.Where(Installed).ToList() : known.Where(c => names.Contains(c.Id)).ToList();

        // Inside a packaged app's terminal, new AppData folders and files would be that app's private copies.
        if (PackagedApp.PrivateLocalAppData() is { } privateCopy)
        {
            stderr.WriteLine($"This terminal runs inside an app that keeps its own copy of AppData ({privateCopy}), so what setup writes there would be visible only to that app. Run jumpbag setup from a normal terminal (Windows Terminal or PowerShell from the Start menu).");
            return 1;
        }

        if (service && !Elevation.IsElevated())
        {
            stderr.WriteLine("--service needs an elevated terminal (Run as administrator). Nothing was changed.");
            return 1;
        }

        // On a standard account, the elevated terminal runs as the administrator who typed their password: the
        // install and the client registrations would land in that administrator's profile, not this person's.
        var otherAccount = Elevation.IsElevated() && Elevation.RunsAsAnotherAccount();
        if (otherAccount && !service)
        {
            stderr.WriteLine($"This terminal runs as {Environment.UserName}, not as {Elevation.SessionUser()}, who is signed in. Run jumpbag setup from a normal terminal, so it installs for the person signed in. Nothing was changed.");
            return 1;
        }

        if (otherAccount)
        {
            // The rest is the signed-in person's: their install, clients and tray. Removing only the service leaves none.
            var rest = (remove ? " --remove" : "") + (names.Count == 0 ? "" : " " + string.Join(' ', names)) + (tray ? " --tray" : "");
            var then = onlyParts && !tray ? "" : $" Then run 'jumpbag setup{rest}' from a normal terminal, as {Elevation.SessionUser()}.";
            stdout.WriteLine($"This terminal runs as {Environment.UserName}, not as {Elevation.SessionUser()}, who is signed in: only the service is {(remove ? "removed" : "set up")} here.{then}");
            clients = [];
            everything = false;
            tray = false;
        }

        var failed = false;
        if (remove)
        {
            foreach (var client in clients)
                failed |= !Try(client.Name, () => Unregister(client, stdout, stderr), stderr);
            if (everything)
                failed |= !Try("PATH", () => TakeOffPath(stdout, stderr), stderr);
            if (everything || tray)
                failed |= !Try("The tray", () => { RemoveTray(asked: tray, stdout); return true; }, stderr);
            if (service || (everything && ServiceInstalled()))
            {
                if (Elevation.IsElevated())
                    failed |= !RemoveService(stdout, stderr);
                else
                    stdout.WriteLine("The watcher service is still installed: remove it with 'jumpbag setup --remove --service' from an elevated terminal.");
            }

            if (everything)
            {
                failed |= !RemoveSystemTasks(stdout, stderr);
                stdout.WriteLine($"The program (versions and current) and your journal and checkpoints are still in {UserRoot}: delete versions and current to remove the program too.");
            }

            return failed ? 1 : 0;
        }

        var source = AppContext.BaseDirectory;
        if (!File.Exists(Path.Combine(source, "jumpbag-mcp.exe")) || !Directory.Exists(Path.Combine(source, "packs")))
        {
            stderr.WriteLine($"{source} isn't a JumpBag release folder (no jumpbag-mcp.exe and packs beside jumpbag.exe). Run setup from the unzipped release; for a development checkout, use skill\\install.ps1.");
            return 1;
        }

        // Check before touching user files or client configs, so a refused --service run leaves everything untouched.
        if (service && JumpBag.Core.Safety.OtherWriters.Refusal([("The folder setup installs the service from", source)]) is { } why)
        {
            stderr.WriteLine(why);
            return 1;
        }

        if (otherAccount)
        {
            failed = !InstallService(source, stdout, stderr);
            stdout.WriteLine(failed ? "Setup finished with problems (above)." : "Done: the service is set up for this PC.");
            return failed ? 1 : 0;
        }

        var version = Version();
        try
        {
            InstallFiles(source, version, stdout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"Installing to {UserRoot} failed: {ex.Message}");
            return 1;
        }

        var server = Path.Combine(InstallLayout.Current, "jumpbag-mcp.exe");
        if (WhyServerDoesNotAnswer(server) is { } problem)
        {
            stderr.WriteLine($"The MCP server ({server}) {problem}. Your AI clients would start it the same way and get no tools. " +
                "If Windows blocked it: JumpBag isn't code-signed yet, and Smart App Control (Windows Security, App & browser control) blocks unsigned programs.");
            failed = true;
        }

        failed |= !Try("PATH", () => PutOnPath(stdout, stderr), stderr);
        var trayWasOn = TrayOn();
        if (tray || trayWasOn)
            failed |= !Try("The tray", () => StartTray(kept: !tray, stdout, stderr), stderr);

        foreach (var client in clients)
            failed |= !Try(client.Name, () => Register(client, server, source, stdout, stderr), stderr);
        if (clients.Count == 0)
            stdout.WriteLine($"No AI client found here ({string.Join(", ", known.Select(c => c.Name))}): install one and open it once, then run jumpbag setup again.");

        if (service)
            failed |= !InstallService(source, stdout, stderr);

        if (failed)
        {
            stdout.WriteLine("Setup finished with problems (above).");
            return 1;
        }

        stdout.WriteLine($"Done: JumpBag {version.Split('+')[0]} is installed in {InstallLayout.Current}, the same path across upgrades.");
        if (clients.Count > 0)
            stdout.WriteLine($"Restart {string.Join(", ", clients.Select(c => c.Name))} so {(clients.Count == 1 ? "it starts" : "each starts")} the server, then ask something like \"why is my PC slow?\".");
        if (!service && ServiceInstalled() && ServiceVersion() is { } running && running != FullVersion())
            stdout.WriteLine($"The watcher service is installed and runs {InstallLayout.Short(running)}: 'jumpbag setup --service' from an elevated terminal updates it, and 'jumpbag setup --remove --service' removes it.");

        var extras = new List<string>();
        if (!tray && !trayWasOn)
            extras.Add("'jumpbag setup --tray' adds a tray icon that shows the watcher's findings and any open admin session");
        if (!service && !ServiceInstalled())
            extras.Add("'jumpbag setup --service' (elevated) adds the watcher service, which notices problems as they happen");
        if (extras.Count > 0)
            stdout.WriteLine($"Optional, and off unless you ask: {string.Join("; ", extras)}.");
        return 0;
    }

    /// <summary>Runs one part of setup. A file that another program holds, or that can't be written, fails that part only.</summary>
    private static bool Try(string what, Func<bool> part, TextWriter stderr)
    {
        try
        {
            return part();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            stderr.WriteLine($"{what}: {ex.Message} Everything else went on. Run the same command again to finish this part.");
            return false;
        }
    }

    /// <summary>The full informational version, with the commit: 0.1.0+2b60719d...</summary>
    private static string FullVersion() =>
        typeof(SetupCommand).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0";

    private static string Version() => FullVersion().Split('+')[0];

    /// <summary>A client counts as installed when the folder its settings live in exists.</summary>
    private static bool Installed(McpClient client) => client.Format == McpConfigFormat.ClaudeCodeCli
        ? FindClaude() is not null
        : client.ConfigFiles.Any(f => Directory.Exists(Path.GetDirectoryName(f)));

    // ----- files -----

    /// <summary>
    /// Copies the release to its own folder under versions (unless setup runs from an installed version already),
    /// points current to it, and removes what nothing runs from any more: earlier versions, and the folders the
    /// install used before versions existed.
    /// </summary>
    private static void InstallFiles(string source, string version, TextWriter stdout)
    {
        var folder = InstalledFolder(source);
        if (folder is null)
        {
            folder = Path.Combine(InstallLayout.Versions, $"{version}-{DateTime.Now:yyyyMMdd-HHmmss}");
            stdout.WriteLine($"Installing JumpBag {version} to {folder}");
            try
            {
                CopyFolder(source, folder);
            }
            catch
            {
                TryDelete(folder);
                throw;
            }
        }

        InstallLayout.PointJunction(InstallLayout.Current, folder);
        StopTray(); // it starts again from the new version, and stops holding the old one

        var earlier = Directory.GetDirectories(InstallLayout.Versions).Where(d => !SamePath(d, folder)).ToList();
        foreach (var name in InstallLayout.OldFolders)
        {
            // A boot change waiting for its restart has a SYSTEM task that runs the old cli\jumpbag.exe.
            if (name == "cli" && File.Exists(BootTrial.StatePath(Journal.DefaultDirectory)))
                continue;
            earlier.Add(Path.Combine(UserRoot, name));
        }

        foreach (var kept in InstallLayout.RemoveUnused(earlier))
            stdout.WriteLine($"Kept {kept}: a program still runs from it, and a later setup removes it.");
    }

    /// <summary>The version folder setup runs from, when it runs from the installed copy (through current or not).</summary>
    private static string? InstalledFolder(string source)
    {
        var full = Path.GetFullPath(source).TrimEnd('\\');
        if (SamePath(full, InstallLayout.Current))
            return new DirectoryInfo(InstallLayout.Current).LinkTarget is { } target ? Path.GetFullPath(target).TrimEnd('\\') : null;
        return SamePath(Path.GetDirectoryName(full)!, InstallLayout.Versions) ? full : null;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static void CopyFolder(string from, string to)
    {
        if (!Directory.Exists(from))
            return;
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var folder in Directory.GetDirectories(from))
            CopyFolder(folder, Path.Combine(to, Path.GetFileName(folder)));
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A later setup removes it with the other earlier folders.
        }
    }

    /// <summary>
    /// Starts the installed MCP server the way a client does and waits for its answer to initialize. A server
    /// Windows won't run (Smart App Control, antivirus) shows up here, not as a client that silently has no tools.
    /// </summary>
    private static string? WhyServerDoesNotAnswer(string server)
    {
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo(server)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
        }
        catch (Win32Exception ex)
        {
            return $"couldn't start: {ex.Message}";
        }

        using (process)
        {
            process.ErrorDataReceived += (_, _) => { }; // drained, so a chatty server can't block on a full pipe
            process.BeginErrorReadLine();
            process.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"jumpbag-setup","version":"1"}}}""");
            process.StandardInput.Flush();
            var line = process.StandardOutput.ReadLineAsync();
            var answered = line.Wait(TimeSpan.FromSeconds(30)) && line.Result is { } text && text.Contains("\"result\"", StringComparison.Ordinal);
            int? exitCode = process.HasExited ? process.ExitCode : null;
            try
            {
                process.Kill();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // It ended by itself.
            }

            return answered ? null
                : exitCode is { } code ? $"stopped without answering (exit code {code})"
                : "started but didn't answer within 30 seconds";
        }
    }

    // ----- PATH and the tray -----

    private static bool PutOnPath(TextWriter stdout, TextWriter stderr)
    {
        try
        {
            if (PathVariableCommand.SetUserEntry(InstallLayout.Current, present: true))
                stdout.WriteLine($"Added {InstallLayout.Current} to your PATH: terminals opened from now on can run 'jumpbag'.");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            stderr.WriteLine($"Couldn't add {InstallLayout.Current} to your PATH: {ex.Message}");
            return false;
        }
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string TrayValue = "JumpBagTray";

    /// <summary>The tray starts at sign-in: someone turned it on (--tray, or an install from before it was optional).</summary>
    private static bool TrayOn()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(TrayValue) is not null;
    }

    /// <summary>Starts the tray at sign-in, from current, and now. <paramref name="kept"/>: it was on already.</summary>
    private static bool StartTray(bool kept, TextWriter stdout, TextWriter stderr)
    {
        var tray = Path.Combine(InstallLayout.Current, "jumpbag-tray.exe");
        if (!File.Exists(tray))
            return true; // a release without the tray
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            key.SetValue(TrayValue, $"\"{tray}\"");
        try
        {
            // From an elevated terminal it would run elevated; Explorer starts it as the person, like sign-in does.
            using var started = Process.Start(Elevation.IsElevated()
                ? new ProcessStartInfo("explorer.exe", $"\"{tray}\"")
                : new ProcessStartInfo(tray) { UseShellExecute = true });
            stdout.WriteLine("The tray icon is running and starts at sign-in: it shows the watcher's findings and any open admin session. " +
                (kept ? "It was on already; 'jumpbag setup --remove --tray' turns it off." : "Windows may tuck it under the ^ by the clock."));
            return true;
        }
        catch (Win32Exception ex)
        {
            stderr.WriteLine($"The tray icon starts at sign-in, but didn't start now: {ex.Message}");
            return false;
        }
    }

    /// <summary>Stops this person's tray icon when it runs from the install.</summary>
    private static void StopTray()
    {
        foreach (var process in Process.GetProcessesByName("jumpbag-tray"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { } path && path.StartsWith(UserRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Another person's, or already gone.
                }
            }
        }
    }

    /// <summary>Stops the tray and takes it off sign-in. <paramref name="asked"/>: --tray was given, so say so even when it was off.</summary>
    private static void RemoveTray(bool asked, TextWriter stdout)
    {
        var wasOn = TrayOn();
        StopTray();
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            key?.DeleteValue(TrayValue, throwOnMissingValue: false);
        if (wasOn)
            stdout.WriteLine("The tray icon is stopped and no longer starts at sign-in.");
        else if (asked)
            stdout.WriteLine("The tray icon wasn't on.");
    }

    private static bool TakeOffPath(TextWriter stdout, TextWriter stderr)
    {
        try
        {
            if (PathVariableCommand.SetUserEntry(InstallLayout.Current, present: false))
                stdout.WriteLine($"Took {InstallLayout.Current} off your PATH.");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            stderr.WriteLine($"Couldn't take {InstallLayout.Current} off your PATH: {ex.Message}");
            return false;
        }
    }

    // ----- clients -----

    private static bool Register(McpClient client, string server, string source, TextWriter stdout, TextWriter stderr)
    {
        if (client.Format == McpConfigFormat.ClaudeCodeCli)
            return RegisterClaudeCode(server, source, stdout, stderr);

        var files = client.ConfigFiles.Where(f => Directory.Exists(Path.GetDirectoryName(f))).ToList();
        if (files.Count == 0)
        {
            stderr.WriteLine($"{client.Name}: not found here ({Path.GetDirectoryName(client.ConfigFiles[0])} doesn't exist). Install it and open it once, then run setup again.");
            return false;
        }

        var ok = true;
        foreach (var file in files)
        {
            try
            {
                var existing = File.Exists(file) ? File.ReadAllText(file) : null;
                if (McpClients.RegisteredCommand(client.Format, existing) is { } current && !IsOurs(current))
                {
                    stderr.WriteLine($"{client.Name}: {file} already has a server named '{McpClients.ServerName}' that isn't this install ({current}). Remove it first; nothing was changed.");
                    ok = false;
                    continue;
                }

                if (server.Equals(McpClients.RegisteredCommand(client.Format, existing), StringComparison.OrdinalIgnoreCase))
                {
                    stdout.WriteLine($"{client.Name}: already registered in {file}.");
                    continue;
                }

                var updated = McpClients.Edit(client.Format, existing, server);
                var kept = existing is null ? "" : $" {Kept(client.Format, file, existing)}";
                AtomicFile.Write(file, updated);
                stdout.WriteLine($"{client.Name}: registered in {file}.{kept}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                stderr.WriteLine($"{client.Name}: couldn't update {file}: {ex.Message}");
                ok = false;
            }
        }

        return ok;
    }

    /// <summary>Saves a client's file before JumpBag edits it, and says where. The edit keeps every setting but no comments.</summary>
    private static string Kept(McpConfigFormat format, string file, string existing)
    {
        var loses = McpClients.DropsComments(format, existing);
        var backup = Path.GetFileName(InstallLayout.BackUp(file, loses));
        return loses
            ? $"The edit removed the file's comments. The file with them is kept beside it as {backup}."
            : $"The file as it was before JumpBag is kept beside it as {backup}.";
    }

    private static bool Unregister(McpClient client, TextWriter stdout, TextWriter stderr)
    {
        if (client.Format == McpConfigFormat.ClaudeCodeCli)
        {
            if (FindClaude() is not { } claude)
            {
                stderr.WriteLine("Claude Code: not found.");
                return false;
            }

            var existing = Claude(claude, ["mcp", "get", McpClients.ServerName]);
            if (existing is null)
            {
                stderr.WriteLine($"Claude Code: couldn't check whether '{McpClients.ServerName}' belongs to this install, so it was left alone.");
                return false;
            }

            if (existing.ExitCode == 0 && !McpClients.IsOurClaudeEntry(existing.Output, UserRoot))
            {
                stderr.WriteLine($"Claude Code: the MCP server named '{McpClients.ServerName}' isn't this install, so it was left alone.");
                return false;
            }

            if (existing.ExitCode == 0 && Claude(claude, ["mcp", "remove", McpClients.ServerName, "--scope", "user"]) is not { ExitCode: 0 })
            {
                stderr.WriteLine($"Claude Code: 'claude mcp remove {McpClients.ServerName}' failed, so nothing was removed. Run setup --remove again.");
                return false;
            }

            InstallLayout.RemoveSkill(Path.Combine(SkillsFolder, SkillName));
            stdout.WriteLine(existing.ExitCode == 0
                ? "Claude Code: unregistered, and the jumpbag skill removed."
                : "Claude Code: no jumpbag server was registered, and any jumpbag skill was removed.");
            return true;
        }

        var ok = true;
        foreach (var file in client.ConfigFiles.Where(File.Exists))
        {
            try
            {
                var existing = File.ReadAllText(file);
                if (McpClients.RegisteredCommand(client.Format, existing) is not { } current || !IsOurs(current))
                    continue;
                var kept = Kept(client.Format, file, existing);
                AtomicFile.Write(file, McpClients.Edit(client.Format, existing, null));
                stdout.WriteLine($"{client.Name}: unregistered from {file}. {kept}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                stderr.WriteLine($"{client.Name}: couldn't update {file}: {ex.Message}");
                ok = false;
            }
        }

        return ok;
    }

    /// <summary>Any server in this person's install, including the mcp\current one setup registered before versions existed.</summary>
    private static bool IsOurs(string command) =>
        command.StartsWith(UserRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        && command.EndsWith("jumpbag-mcp.exe", StringComparison.OrdinalIgnoreCase);

    private static bool RegisterClaudeCode(string server, string source, TextWriter stdout, TextWriter stderr)
    {
        if (FindClaude() is not { } claude)
        {
            stderr.WriteLine("Claude Code: not found (no 'claude' on PATH, and no copy in the Claude desktop app). Install it, then run setup again.");
            return false;
        }

        var existing = Claude(claude, ["mcp", "get", McpClients.ServerName]);
        if (existing is { ExitCode: 0 } && !McpClients.IsOurClaudeEntry(existing.Output, UserRoot))
        {
            stderr.WriteLine($"Claude Code: a different MCP server named '{McpClients.ServerName}' is already registered. Remove it first; nothing was changed.");
            return false;
        }

        if (existing is { ExitCode: 0 })
            Claude(claude, ["mcp", "remove", McpClients.ServerName, "--scope", "user"]);
        var added = Claude(claude, ["mcp", "add", "--scope", "user", McpClients.ServerName, "--", server]);
        if (added is not { ExitCode: 0 })
        {
            stderr.WriteLine($"Claude Code: 'claude mcp add' failed: {added?.Output}{added?.Error}".TrimEnd());
            return false;
        }

        var target = Path.Combine(SkillsFolder, SkillName);
        if (Directory.Exists(target) && !InstallLayout.IsOurSkill(target))
        {
            stderr.WriteLine($"Claude Code: registered, but {target} is someone else's skill, so the jumpbag skill wasn't installed. Rename that folder and run setup again.");
            return false;
        }

        InstallLayout.Mirror(Path.Combine(source, "skill", SkillName), target);
        stdout.WriteLine($"Claude Code: registered, and the jumpbag skill installed in {SkillsFolder}.");
        return true;
    }

    private const string SkillName = "jumpbag";

    private static string SkillsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills");

    private static ProcessResult? Claude(string claude, string[] arguments) =>
        ProcessRunner.Run(claude, arguments, TimeSpan.FromSeconds(60));

    /// <summary>
    /// "claude" on PATH (claude.exe, or the npm shim claude.cmd), or else the newest copy the Claude desktop app keeps
    /// for its Code tab, in %LOCALAPPDATA%\Claude-Data\&lt;account&gt;\claude-code\&lt;version&gt;\.
    /// </summary>
    private static string? FindClaude()
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
            {
                var candidate = Path.Combine(folder.Trim(), name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
            if (!Directory.Exists(data))
                return null;
            return Directory.EnumerateDirectories(data)
                .Select(account => Path.Combine(account, "claude-code"))
                .Where(Directory.Exists)
                .SelectMany(Directory.EnumerateDirectories)
                .OrderByDescending(v => System.Version.TryParse(Path.GetFileName(v), out var number) ? number : new System.Version(0, 0))
                .Select(v => Directory.EnumerateFiles(v, "claude.exe", SearchOption.AllDirectories).FirstOrDefault())
                .FirstOrDefault(exe => exe is not null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ----- the service -----

    private static bool InstallService(string source, TextWriter stdout, TextWriter stderr)
    {
        var root = MachineRoot;
        StopService();
        try
        {
            stdout.WriteLine($"Installing the watcher service to {root}");
            InstallLayout.Mirror(Path.Combine(source, "packs"), Path.Combine(root, "packs"));
            var serviceDir = Path.Combine(root, "service");
            Directory.CreateDirectory(serviceDir);
            File.Copy(Path.Combine(source, "jumpbag-service.exe"), Path.Combine(serviceDir, "jumpbag-service.exe"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"Copying to {root} failed: {ex.Message}");
            return false;
        }

        // Files keep the owner of whoever wrote them, and an owner can change permissions: give the folder to
        // Administrators and let it inherit Program Files' permissions, which only administrators can change.
        if (Sys("icacls.exe", [root, "/setowner", "*S-1-5-32-544", "/T", "/C", "/Q"]) != 0
            || Sys("icacls.exe", [root, "/reset", "/T", "/C", "/Q"]) != 0)
        {
            stderr.WriteLine($"Couldn't secure {root}; the service wasn't started.");
            return false;
        }

        var name = JumpBag.Core.Watcher.WatcherScan.ServiceName;
        if (!ServiceInstalled())
        {
            var binPath = "\"" + Path.Combine(root, "service", "jumpbag-service.exe") + "\"";
            if (Sys("sc.exe", ["create", name, "binPath=", binPath, "start=", "delayed-auto", "DisplayName=", "JumpBag"]) != 0)
            {
                stderr.WriteLine("Creating the JumpBag service failed.");
                return false;
            }

            Sys("sc.exe", ["failure", name, "reset=", "86400", "actions=", "restart/60000/restart/60000//"]);
        }

        Sys("sc.exe", ["description", name, "JumpBag: turns event log events into explained findings as they happen. It only reads, and writes its findings."]);
        if (Sys("sc.exe", ["start", name]) != 0)
        {
            stderr.WriteLine("The JumpBag service was installed but didn't start; check it with Get-Service JumpBag.");
            return false;
        }

        stdout.WriteLine("The JumpBag watcher service is running. jumpbag findings (or get_watcher_findings) shows what it notices.");
        return true;
    }

    /// <summary>
    /// JumpBag's SYSTEM tasks: the boot trial's (kept while a boot change still waits to be settled) and any dead-man's
    /// switch backstop left behind. Deleting them needs administrator rights; without, this only says they're there.
    /// </summary>
    /// <returns>False when a task that should go couldn't be deleted.</returns>
    private static bool RemoveSystemTasks(TextWriter stdout, TextWriter stderr)
    {
        static bool Ours(string path)
        {
            var leaf = path[(path.LastIndexOf('\\') + 1)..];
            return path.Equals(BootTrial.TaskName, StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("deadman-", StringComparison.OrdinalIgnoreCase);
        }

        var listed = ScheduledTasks.List(DeadmanBackstop.Folder);
        var tasks = listed?.Where(Ours).ToList() ?? [];
        if (!Elevation.IsElevated())
        {
            if (tasks.Count > 0)
                stdout.WriteLine($"JumpBag's scheduled tasks ({string.Join(", ", tasks)}) are still there: remove them with 'jumpbag setup --remove' from an elevated terminal, or in Task Scheduler.");
            else if (listed is null || ScheduledTasks.FolderExists(DeadmanBackstop.Folder))
                stdout.WriteLine("JumpBag's SYSTEM tasks can't be seen without admin rights: run 'jumpbag setup --remove' from an elevated terminal to delete any that are left.");
            return true;
        }

        var ok = true;
        void Delete(string task)
        {
            var (deleted, error) = ScheduledTasks.Delete(task);
            if (!deleted)
            {
                stderr.WriteLine($"The scheduled task {task} couldn't be deleted: {error.TrimEnd('.')}. Delete it in Task Scheduler.");
                ok = false;
            }
        }

        BootTrialState? trial = null;
        var known = false; // when the record can't be read, the task stays
        try
        {
            trial = BootTrial.Pending(Journal.DefaultDirectory);
            known = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"The boot trial record couldn't be read, so {BootTrial.TaskName} was kept: {ex.Message}");
        }

        if (known && trial is null)
            Delete(BootTrial.TaskName);
        else if (trial is { Kept: true })
            stdout.WriteLine($"{BootTrial.TaskName} was kept: the next start deletes the copy of the boot entry left from a kept boot change. Restart once more, then run 'jumpbag setup --remove' again to delete the task.");
        else if (trial is not null)
            stdout.WriteLine($"{BootTrial.TaskName} was kept: a boot change still waits for its trial restart (jumpbag boot status). Restart, or undo that change, then run 'jumpbag setup --remove' again to delete the task.");
        foreach (var task in tasks.Where(t => !t.Equals(BootTrial.TaskName, StringComparison.OrdinalIgnoreCase)))
            Delete(task);
        return ok;
    }

    private static bool RemoveService(TextWriter stdout, TextWriter stderr)
    {
        StopService();
        if (ServiceInstalled())
            Sys("sc.exe", ["delete", JumpBag.Core.Watcher.WatcherScan.ServiceName]);
        try
        {
            if (Directory.Exists(MachineRoot))
                Directory.Delete(MachineRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"Couldn't remove {MachineRoot}: {ex.Message}");
            return false;
        }

        stdout.WriteLine($"Removed the JumpBag service and {MachineRoot}.");
        return true;
    }

    /// <summary>%ProgramFiles%\JumpBag: the watcher service and the packs its rules come from.</summary>
    private static string MachineRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "JumpBag");

    private static bool ServiceInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{JumpBag.Core.Watcher.WatcherScan.ServiceName}");
        return key is not null;
    }

    /// <summary>The version of the installed service's program, or null without one.</summary>
    private static string? ServiceVersion()
    {
        var exe = Path.Combine(MachineRoot, "service", "jumpbag-service.exe");
        return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).ProductVersion : null;
    }

    /// <summary>
    /// Stops the service and waits up to 30 seconds. sc.exe can translate its labels, so this looks for the state's
    /// number and the word after it (": 1  STOPPED"); an exit code of 1 has "(0x1)" there.
    /// </summary>
    private static void StopService()
    {
        if (!ServiceInstalled())
            return;
        var name = JumpBag.Core.Watcher.WatcherScan.ServiceName;
        Sys("sc.exe", ["stop", name]);
        for (var i = 0; i < 30; i++)
        {
            var query = ProcessRunner.RunSystem("sc.exe", ["query", name], TimeSpan.FromSeconds(10));
            if (query is null || System.Text.RegularExpressions.Regex.IsMatch(query.Output, @":\s+1\s+\w"))
                return;
            Thread.Sleep(1000);
        }
    }

    private static int Sys(string program, string[] arguments) =>
        ProcessRunner.RunSystem(program, arguments, TimeSpan.FromMinutes(2))?.ExitCode ?? -1;
}
