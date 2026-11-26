using System.Diagnostics;
using JumpBag.Core;
using JumpBag.Core.Safety;
using JumpBag.Core.Setup;

/// <summary>
/// jumpbag setup: installs a release from the folder it was unzipped to, registers the MCP server with each
/// client named, installs the skill where the client uses one, and with --service installs the JumpBag service.
/// The layout matches skill\install.ps1's (used for development builds), so everything else finds it.
/// </summary>
internal static class SetupCommand
{
    private const string Usage = """
        Usage: jumpbag setup <client>... [--service]
               jumpbag setup --remove <client>... [--service]
          Clients: claude-code, claude-desktop, cursor, vscode, codex (or all: every one installed here).
          --service  Also install (or update) the JumpBag service, so changes that need administrator rights
                     are approved in a dialog at the desktop. Needs an elevated terminal.
          --remove   Unregister from those clients; with --service, remove the service and its program
                     folder. The journal stays as a record; undoing its admin changes needs --service again.
        Run it from a normal terminal, from the folder the release was unzipped to. On a standard account,
        run 'jumpbag setup --service' elevated (it sets up only the service), then 'jumpbag setup <client>...'
        from a normal terminal.
        """;

    private static string UserRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag");

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var remove = args.Contains("--remove");
        var service = args.Contains("--service");
        var unknownOptions = args.Where(a => a.StartsWith('-') && a is not "--remove" and not "--service").ToList();
        var known = McpClients.All();
        var names = args.Where(a => !a.StartsWith('-')).ToList();
        var clients = names.Contains("all")
            ? known.Where(Installed).ToList()
            : known.Where(c => names.Contains(c.Id)).ToList();
        var unknown = names.Where(n => n != "all" && known.All(c => c.Id != n)).ToList();

        if (unknownOptions.Count > 0 || unknown.Count > 0 || (clients.Count == 0 && !service))
        {
            if (unknownOptions.Count + unknown.Count > 0)
                stderr.WriteLine($"Unknown: {string.Join(", ", unknownOptions.Concat(unknown))}");
            stderr.WriteLine(Usage);
            stderr.WriteLine("Installed here: " + string.Join(", ", known.Where(Installed).Select(c => c.Id).DefaultIfEmpty("none of them")));
            return 2;
        }

        // Inside a packaged app's terminal, new AppData folders and files would be that app's private copies.
        if (PackagedApp.PrivateLocalAppData() is { } privateCopy)
        {
            stderr.WriteLine($"This terminal runs inside an app that keeps its own copy of AppData ({privateCopy}), so what setup writes there would be visible only to that app. Run jumpbag setup from a normal terminal (Windows Terminal or PowerShell from the Start menu).");
            return 1;
        }

        if (service && !JumpBag.Core.Insight.Elevation.IsElevated())
        {
            stderr.WriteLine("--service needs an elevated terminal (Run as administrator). Nothing was changed.");
            return 1;
        }

        // On a standard account, the elevated terminal runs as the administrator who typed their password: the
        // CLI and the client registrations would land in that administrator's profile, not this person's.
        var otherAccount = JumpBag.Core.Insight.Elevation.IsElevated() && JumpBag.Core.Insight.Elevation.RunsAsAnotherAccount();
        if (otherAccount && !service)
        {
            stderr.WriteLine($"This terminal runs as {Environment.UserName}, not as {JumpBag.Core.Insight.Elevation.SessionUser()}, who is signed in. Run jumpbag setup from a normal terminal, so it installs for the person signed in. Nothing was changed.");
            return 1;
        }

        if (otherAccount && clients.Count > 0)
        {
            stdout.WriteLine($"This terminal runs as {Environment.UserName}, not as {JumpBag.Core.Insight.Elevation.SessionUser()}, who is signed in: only the service is {(remove ? "removed" : "set up")} here. " +
                $"Then run 'jumpbag setup {(remove ? "--remove " : "")}{string.Join(' ', clients.Select(c => c.Id))}' from a normal terminal, as {JumpBag.Core.Insight.Elevation.SessionUser()}.");
            clients = [];
        }

        var failed = false;
        if (remove)
        {
            foreach (var client in clients)
                failed |= !Unregister(client, stdout, stderr);
            if (service)
                failed |= !RemoveService(stdout, stderr);
            return failed ? 1 : 0;
        }

        var source = AppContext.BaseDirectory;
        if (!File.Exists(Path.Combine(source, "jumpbag-mcp.exe")) || !Directory.Exists(Path.Combine(source, "packs")))
        {
            stderr.WriteLine($"{source} isn't a JumpBag release folder (no jumpbag-mcp.exe and packs beside jumpbag.exe). Run setup from the unzipped release; for a development checkout, use skill\\install.ps1.");
            return 1;
        }

        if (otherAccount)
        {
            failed = !InstallService(source, stdout, stderr);
            stdout.WriteLine(failed ? "Setup finished with problems (above)." : "Done: the service is set up for this PC.");
            return failed ? 1 : 0;
        }

        var version = Version();
        string server;
        try
        {
            server = InstallUserFiles(source, version, stdout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"Installing to {UserRoot} failed: {ex.Message}");
            return 1;
        }

        foreach (var client in clients)
            failed |= !Register(client, server, source, stdout, stderr);

        if (service)
            failed |= !InstallService(source, stdout, stderr);

        stdout.WriteLine(failed
            ? "Setup finished with problems (above)."
            : $"Done. The CLI is {Path.Combine(UserRoot, "cli", "jumpbag.exe")}, and the MCP server is {server} (the path stays the same across upgrades). Restart each client so it starts the server.");
        return failed ? 1 : 0;
    }

    private static string Version()
    {
        var full = typeof(SetupCommand).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0";
        return full.Split('+')[0];
    }

    /// <summary>A client counts as installed when the folder its settings live in exists.</summary>
    private static bool Installed(McpClient client) => client.Format == McpConfigFormat.ClaudeCodeCli
        ? FindClaude() is not null
        : client.ConfigFiles.Any(f => Directory.Exists(Path.GetDirectoryName(f)));

    // ----- files -----

    /// <summary>
    /// Copies the CLI, packs and MCP server to %LOCALAPPDATA%\JumpBag; returns the server's stable path,
    /// mcp\current\jumpbag-mcp.exe, through a junction to this version's folder. Clients and the plugin keep
    /// that path across upgrades, while a client still running the old version keeps its own folder.
    /// </summary>
    private static string InstallUserFiles(string source, string version, TextWriter stdout)
    {
        var cli = Path.Combine(UserRoot, "cli");
        if (!SamePath(source, cli))
        {
            stdout.WriteLine($"Installing the CLI to {cli}");
            Directory.CreateDirectory(cli);
            File.Copy(Path.Combine(source, "jumpbag.exe"), Path.Combine(cli, "jumpbag.exe"), overwrite: true);
            CopyFolder(Path.Combine(source, "runtimes"), Path.Combine(cli, "runtimes"));
        }

        var packs = Path.Combine(UserRoot, "packs");
        stdout.WriteLine($"Installing the packs to {packs}");
        ReplaceFolder(Path.Combine(source, "packs"), packs);

        // Each version gets its own server folder: a client may still be running the old one.
        var mcpRoot = Path.Combine(UserRoot, "mcp");
        var mcp = Path.Combine(mcpRoot, version);
        var server = Path.Combine(mcp, "jumpbag-mcp.exe");
        Directory.CreateDirectory(mcp);
        if (!SamePath(source, mcp))
        {
            try
            {
                File.Copy(Path.Combine(source, "jumpbag-mcp.exe"), server, overwrite: true);
            }
            catch (IOException) when (File.Exists(server))
            {
                stdout.WriteLine($"Kept {server}: a client is running it, and it's this version already.");
            }
        }

        var current = Path.Combine(mcpRoot, CurrentFolder);
        InstallLayout.PointJunction(current, mcp);

        var running = Process.GetProcessesByName("jumpbag-mcp").Select(ProcessPath).OfType<string>().ToList();
        foreach (var old in Directory.GetDirectories(mcpRoot).Where(d => !SamePath(d, mcp) && !SamePath(d, current)))
        {
            if (running.Any(p => p.StartsWith(old + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use; a later setup removes it.
            }
        }

        return Path.Combine(current, "jumpbag-mcp.exe");
    }

    private const string CurrentFolder = "current";

    private static string? ProcessPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            process.Dispose();
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static void ReplaceFolder(string from, string to)
    {
        if (Directory.Exists(to))
            Directory.Delete(to, recursive: true);
        CopyFolder(from, to);
    }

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

                var updated = McpClients.Edit(client.Format, existing, server);
                if (existing is not null)
                    InstallLayout.BackUpOnce(file);
                File.WriteAllText(file, updated);
                stdout.WriteLine($"{client.Name}: registered in {file}{(existing is null ? "" : " (the file as it was before JumpBag is kept as .jumpbag-backup)")}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                stderr.WriteLine($"{client.Name}: couldn't update {file}: {ex.Message}");
                ok = false;
            }
        }

        return ok;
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

            Claude(claude, ["mcp", "remove", McpClients.ServerName, "--scope", "user"]);
            foreach (var name in new[] { SkillName, OldSkillName })
                RemoveOurSkill(Path.Combine(SkillsFolder, name));
            stdout.WriteLine("Claude Code: unregistered, and the jumpbag skill removed.");
            return true;
        }

        foreach (var file in client.ConfigFiles.Where(File.Exists))
        {
            var existing = File.ReadAllText(file);
            if (McpClients.RegisteredCommand(client.Format, existing) is not { } current || !IsOurs(current))
                continue;
            InstallLayout.BackUpOnce(file);
            File.WriteAllText(file, McpClients.Edit(client.Format, existing, null));
            stdout.WriteLine($"{client.Name}: unregistered from {file}.");
        }

        return true;
    }

    private static bool IsOurs(string command) =>
        command.StartsWith(UserRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        && command.EndsWith("jumpbag-mcp.exe", StringComparison.OrdinalIgnoreCase);

    private static bool RegisterClaudeCode(string server, string source, TextWriter stdout, TextWriter stderr)
    {
        if (FindClaude() is not { } claude)
        {
            stderr.WriteLine("Claude Code: not found (no 'claude' on PATH). Install it, then run setup again.");
            return false;
        }

        var existing = Claude(claude, ["mcp", "get", McpClients.ServerName]);
        if (existing is { ExitCode: 0 } && !existing.Output.Contains(UserRoot, StringComparison.OrdinalIgnoreCase))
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

        ReplaceFolder(Path.Combine(source, "skill", SkillName), target);
        RemoveOurSkill(Path.Combine(SkillsFolder, OldSkillName)); // its name before 0.1
        stdout.WriteLine($"Claude Code: registered, and the jumpbag skill installed in {SkillsFolder}.");
        return true;
    }

    private const string SkillName = "jumpbag";
    private const string OldSkillName = "windows";

    private static string SkillsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills");

    private static void RemoveOurSkill(string folder)
    {
        if (Directory.Exists(folder) && InstallLayout.IsOurSkill(folder))
            Directory.Delete(folder, recursive: true);
    }

    private static ProcessResult? Claude(string claude, string[] arguments) =>
        ProcessRunner.Run(claude, arguments, TimeSpan.FromSeconds(60));

    /// <summary>"claude" on PATH (claude.exe, or the npm shim claude.cmd).</summary>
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

        return null;
    }

    // ----- the service -----

    private static bool InstallService(string source, TextWriter stdout, TextWriter stderr)
    {
        var root = TrustedLocations.MachineRoot;
        StopService();
        try
        {
            stdout.WriteLine($"Installing the machine copy and the service to {root}");
            var cli = Path.Combine(root, "cli");
            Directory.CreateDirectory(cli);
            File.Copy(Path.Combine(source, "jumpbag.exe"), Path.Combine(cli, "jumpbag.exe"), overwrite: true);
            CopyFolder(Path.Combine(source, "runtimes"), Path.Combine(cli, "runtimes"));
            ReplaceFolder(Path.Combine(source, "packs"), Path.Combine(root, "packs"));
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
        if (!JumpBag.Core.Service.ActionServiceClient.IsInstalled())
        {
            var binPath = "\"" + Path.Combine(root, "service", "jumpbag-service.exe") + "\"";
            if (Sys("sc.exe", ["create", name, "binPath=", binPath, "start=", "delayed-auto", "DisplayName=", "JumpBag"]) != 0)
            {
                stderr.WriteLine("Creating the JumpBag service failed.");
                return false;
            }

            Sys("sc.exe", ["failure", name, "reset=", "86400", "actions=", "restart/60000/restart/60000//"]);
        }

        Sys("sc.exe", ["description", name, "JumpBag: turns event log events into explained findings, and makes changes that need administrator rights once you approve each in a dialog at the desktop."]);
        if (Sys("sc.exe", ["start", name]) != 0)
        {
            stderr.WriteLine("The JumpBag service was installed but didn't start; check it with Get-Service JumpBag.");
            return false;
        }

        stdout.WriteLine("The JumpBag service is running. Changes that need administrator rights are approved in a dialog at the desktop.");
        return true;
    }

    private static bool RemoveService(TextWriter stdout, TextWriter stderr)
    {
        // A dead-man's switch task runs the machine CLI and packs to finish or revert a change: removing them
        // first would leave that change half-checked, with nothing to revert it.
        var pending = JumpBag.Engine.DeadmanBackstop.Pending();
        if (pending is null || pending.Count > 0)
        {
            stderr.WriteLine(pending is null
                ? "Couldn't read the scheduled tasks to check for changes still in their dead-man's switch window. Nothing was removed."
                : $"A change is still in its dead-man's switch window ({string.Join(", ", pending)}): its task needs the machine install to finish or revert it. Wait a few minutes (or check 'jumpbag journal'), then run this again. Nothing was removed.");
            return false;
        }

        StopService();
        if (JumpBag.Core.Service.ActionServiceClient.IsInstalled())
            Sys("sc.exe", ["delete", JumpBag.Core.Watcher.WatcherScan.ServiceName]);
        try
        {
            if (Directory.Exists(TrustedLocations.MachineRoot))
                Directory.Delete(TrustedLocations.MachineRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"Couldn't remove {TrustedLocations.MachineRoot}: {ex.Message}");
            return false;
        }

        stdout.WriteLine($"Removed the JumpBag service and {TrustedLocations.MachineRoot}. The journal in {Path.GetDirectoryName(TrustedLocations.MachineJournal)} is kept as a record; " +
            "undoing the changes it lists needs the machine install back: run 'jumpbag setup --service' again first.");
        return true;
    }

    /// <summary>Stops the service and waits up to 30 seconds. sc.exe's state number (1 = stopped) isn't translated.</summary>
    private static void StopService()
    {
        if (!JumpBag.Core.Service.ActionServiceClient.IsInstalled())
            return;
        var name = JumpBag.Core.Watcher.WatcherScan.ServiceName;
        Sys("sc.exe", ["stop", name]);
        for (var i = 0; i < 30; i++)
        {
            var query = ProcessRunner.RunSystem("sc.exe", ["query", name], TimeSpan.FromSeconds(10));
            if (query is null || System.Text.RegularExpressions.Regex.IsMatch(query.Output, @"STATE\s+:\s+1"))
                return;
            Thread.Sleep(1000);
        }
    }

    private static int Sys(string program, string[] arguments) =>
        ProcessRunner.RunSystem(program, arguments, TimeSpan.FromMinutes(2))?.ExitCode ?? -1;
}
