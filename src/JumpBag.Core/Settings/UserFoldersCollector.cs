using System.Diagnostics;
using System.Security.Principal;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Settings;

/// <summary>Where one of the person's folders lives. Only counts are read, never file names.</summary>
public sealed record UserFolder(string Name, string Path, string Location, bool Exists, int? Items);

/// <summary>OneDrive as this PC has it, with each account's kind and e-mail address.</summary>
public sealed record OneDriveState(bool Installed, string? Edition, bool Running, List<string> Accounts, int SyncRoots)
{
    /// <summary>Signed in and set up to sync: an account with a folder, and a sync root Windows knows.</summary>
    public bool SignedIn => Accounts.Count > 0 && SyncRoots > 0;
}

/// <summary>Old local folders that still hold items after their folder moved (into OneDrive or elsewhere).</summary>
public sealed record LeftoverFolder(string Name, string Path, int Items);

public sealed record UserFoldersReport
{
    public List<UserFolder> Folders { get; init; } = [];
    public OneDriveState OneDrive { get; init; } = new(false, null, false, [], 0);
    public List<LeftoverFolder> Leftovers { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>
/// Where Desktop, Documents, Pictures and the other folders live, whether OneDrive backs them up
/// (folder backup, "Known Folder Move"), and folders left behind. Read-only.
/// </summary>
public static class UserFoldersCollector
{
    private const string ShellFolders = @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";

    /// <summary>The folder, its value under User Shell Folders, and its default name in the profile.</summary>
    private static readonly (string Name, string Value, string Default)[] Known =
    [
        ("Desktop", "Desktop", "Desktop"),
        ("Documents", "Personal", "Documents"),
        ("Pictures", "My Pictures", "Pictures"),
        ("Music", "My Music", "Music"),
        ("Videos", "My Video", "Videos"),
        ("Downloads", "{374DE290-123F-4565-9164-39C4925E467B}", "Downloads"),
    ];

    public static UserFoldersReport Collect()
    {
        var notes = new List<string>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var oneDrive = OneDrive(notes);
        var roots = OneDriveRoots();

        using var key = Registry.CurrentUser.OpenSubKey(ShellFolders);
        var folders = new List<UserFolder>();
        var leftovers = new List<LeftoverFolder>();
        foreach (var (name, value, defaultName) in Known)
        {
            var raw = key?.GetValue(value, null, RegistryValueOptions.None) as string;
            var path = raw is null ? Path.Combine(profile, defaultName) : Environment.ExpandEnvironmentVariables(raw);
            var exists = Directory.Exists(path);
            folders.Add(new UserFolder(name, path, Classify(path, profile, roots), exists, exists ? Count(path) : null));

            // The folder moved away from the profile, but the old one still holds things.
            var old = Path.Combine(profile, defaultName);
            if (!Same(old, path) && Directory.Exists(old) && Count(old) is > 0 and var items)
                leftovers.Add(new LeftoverFolder(name, old, items));
        }

        var report = new UserFoldersReport { Folders = folders, OneDrive = oneDrive, Leftovers = leftovers, Notes = notes };
        return report with { Findings = Findings(report) };
    }

    /// <summary>"local" (in the profile), "OneDrive", or "elsewhere" (another drive, a network share).</summary>
    internal static string Classify(string path, string profile, IReadOnlyCollection<string> oneDriveRoots)
    {
        if (oneDriveRoots.Any(root => Under(path, root)) || path.Split('\\').Any(part => part.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) || part.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase)))
            return "OneDrive";
        return Under(path, profile) ? "local" : "elsewhere";
    }

    private static bool Under(string path, string root) =>
        root.Length > 0 && (Same(path, root) || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Top-level items, desktop.ini aside. Names aren't kept.</summary>
    private static int? Count(string path)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(path).Count(e => !System.IO.Path.GetFileName(e).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>OneDrive folders this account has had: from its accounts, and the variables OneDrive sets.</summary>
    private static List<string> OneDriveRoots()
    {
        var roots = new List<string>();
        foreach (var variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } root)
                roots.Add(root);
        }

        using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
        foreach (var name in accounts?.GetSubKeyNames() ?? [])
        {
            using var account = accounts!.OpenSubKey(name);
            if (account?.GetValue("UserFolder") is string folder && folder.Length > 0)
                roots.Add(folder);
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static OneDriveState OneDrive(List<string> notes)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var classic = new[]
        {
            System.IO.Path.Combine(local, "Microsoft", "OneDrive", "OneDrive.exe"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe"),
        }.Any(File.Exists);
        var store = StorePackages.Read(notes).Any(p => p.Name.Equals("Microsoft.OneDriveSync", StringComparison.OrdinalIgnoreCase));

        // Personal, Business1, Business2...: the kind, with the account's e-mail address where OneDrive keeps it.
        var accounts = new List<string>();
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts"))
        {
            foreach (var name in key?.GetSubKeyNames() ?? [])
            {
                using var account = key!.OpenSubKey(name);
                if (account?.GetValue("UserFolder") is string { Length: > 0 })
                {
                    var kind = name.StartsWith("Business", StringComparison.OrdinalIgnoreCase) ? "work or school" : "personal";
                    accounts.Add(account.GetValue("UserEmail") is string { Length: > 0 } email ? $"{kind} ({email})" : kind);
                }
            }
        }

        bool running;
        try
        {
            var processes = Process.GetProcessesByName("OneDrive");
            running = processes.Length > 0;
            foreach (var p in processes)
                p.Dispose();
        }
        catch (InvalidOperationException)
        {
            running = false;
        }

        return new OneDriveState(classic || store, store ? "Store app" : classic ? "desktop app" : null, running, accounts, SyncRoots());
    }

    /// <summary>Cloud sync roots Windows has registered for OneDrive and this account (SyncRootManager\OneDrive!&lt;SID&gt;!...).</summary>
    private static int SyncRoots()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        using var manager = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager");
        return manager?.GetSubKeyNames().Count(n => n.StartsWith("OneDrive!", StringComparison.OrdinalIgnoreCase) && sid is not null && n.Contains(sid, StringComparison.OrdinalIgnoreCase)) ?? 0;
    }

    internal static List<string> Findings(UserFoldersReport r)
    {
        var findings = new List<string>();
        var inOneDrive = r.Folders.Where(f => f.Location == "OneDrive").ToList();
        var od = r.OneDrive;

        if (inOneDrive.Count > 0 && !od.SignedIn)
        {
            var names = string.Join(", ", inOneDrive.Select(f => f.Name));
            var items = inOneDrive.Sum(f => f.Items ?? 0);
            var (state, backUp) = !od.Installed
                ? ("OneDrive isn't installed any more", "reinstall OneDrive (winget install Microsoft.OneDrive) and sign in")
                : od.Accounts.Count == 0
                    ? ("OneDrive is installed but no account is signed in", "start OneDrive from Start and sign in")
                    : ("OneDrive is set up but isn't syncing (no sync folder registered)", "open OneDrive's settings and finish setting up the account");
            findings.Add($"{names} live in the OneDrive folder ({items} item(s) at the top level), but {state}, so they aren't backed up: they exist only on this PC. To back them up, {backUp}, keeping the same OneDrive folder. Or move them back: in each folder's Properties, Location tab, Restore Default moves it and its files back to the user folder.");
        }
        else if (inOneDrive.Count > 0 && !od.Running)
        {
            findings.Add($"{string.Join(", ", inOneDrive.Select(f => f.Name))} are backed up by OneDrive, but OneDrive isn't running, so changes since it stopped aren't synced. Start OneDrive, and check it starts at sign-in (Settings, Apps, Startup).");
        }

        foreach (var missing in r.Folders.Where(f => !f.Exists))
            findings.Add($"{missing.Name} points at {missing.Path}, which doesn't exist (a removed drive, an old OneDrive folder, or a network share that's gone), so saving there fails with \"location is not available\". Its Properties, Location tab, Restore Default sets it back.");

        foreach (var leftover in r.Leftovers)
        {
            var now = r.Folders.First(f => f.Name == leftover.Name);
            findings.Add($"The old {leftover.Path} still holds {leftover.Items} item(s), but {leftover.Name} now lives in {now.Path}{(now.Location == "OneDrive" ? " (OneDrive)" : "")}. Files there don't show in {leftover.Name} and {(now.Location == "OneDrive" ? "aren't backed up" : "are easy to miss")}: move what's needed across.");
        }

        if (od.SignedIn && inOneDrive.Count > 0)
        {
            var notBacked = r.Folders.Where(f => f.Location != "OneDrive" && f.Name is "Desktop" or "Documents" or "Pictures").Select(f => f.Name).ToList();
            if (notBacked.Count > 0)
                findings.Add($"OneDrive backs up {string.Join(", ", inOneDrive.Select(f => f.Name))}, but not {string.Join(", ", notBacked)}. OneDrive's settings, Sync and backup, Manage back up adds them.");
        }

        return findings;
    }
}
