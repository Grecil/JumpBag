using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace JumpBag.Core.Setup;

/// <summary>
/// Where jumpbag setup installs, and its file-system steps that are worth testing on their own. Each install is a
/// whole release in its own folder under versions\ (the CLI, the MCP server, the tray, the packs and the skill
/// together, so they can't drift apart), and current is a junction to the newest. PATH, every client, the tray (when
/// on) and the scheduled tasks JumpBag registers go through current: a program started through it keeps that path, so
/// they all move to the new version, while a program still running from the old folder keeps it until it exits.
/// </summary>
public static class InstallLayout
{
    /// <summary>%LOCALAPPDATA%\JumpBag: the installed program, and the journal, checkpoints and the rest JumpBag keeps for this user.</summary>
    public static string UserRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag");

    /// <summary>The journal: JUMPBAG_JOURNAL when set, otherwise journal\ under UserRoot.</summary>
    public static string Journal =>
        Environment.GetEnvironmentVariable("JUMPBAG_JOURNAL") is { Length: > 0 } custom ? Path.GetFullPath(custom) : Path.Combine(UserRoot, "journal");

    /// <summary>The junction to the installed version. It's on PATH.</summary>
    public static string Current => Path.Combine(UserRoot, "current");

    public static string Versions => Path.Combine(UserRoot, "versions");

    /// <summary>A file or folder of this program's own copy, or of the installed copy when this one has none (a development build).</summary>
    public static string BesideOrInstalled(string name)
    {
        var beside = Path.Combine(AppContext.BaseDirectory, name);
        return File.Exists(beside) || Directory.Exists(beside) ? beside : Path.Combine(Current, name);
    }

    /// <summary>
    /// The packs a command uses. A release always uses its own, beside the program, so it never runs another
    /// version's scripts, or those of a folder it was started in that looks like this project's checkout. A
    /// development build (no packs beside it) uses the checkout it runs in, or else the installed copy's.
    /// </summary>
    public static string PacksRoot(string programFolder, string currentFolder, string installedFolder)
    {
        var beside = Path.Combine(programFolder, "packs");
        if (Directory.Exists(beside))
            return beside;
        if (File.Exists(Path.Combine(currentFolder, "JumpBag.slnx")) && Directory.Exists(Path.Combine(currentFolder, "packs")))
            return Path.Combine(currentFolder, "packs");
        return Path.Combine(installedFolder, "packs");
    }

    /// <summary>
    /// True when a program in the folder is running. Windows won't open a running program's file exclusively, which
    /// tells whatever started it, through current or not. Junctions inside the folder aren't followed.
    /// </summary>
    public static bool InUse(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var exe in Directory.EnumerateFiles(folder, "*.exe", options))
        {
            try
            {
                using (File.Open(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Deletes each folder nothing runs from; one in use stays for a later setup, as it would otherwise lose its
    /// files under a running program. Returns the folders kept.
    /// </summary>
    public static List<string> RemoveUnused(IEnumerable<string> folders)
    {
        var kept = new List<string>();
        foreach (var folder in folders.Where(Directory.Exists))
        {
            try
            {
                if (InUse(folder))
                {
                    kept.Add(folder);
                    continue;
                }

                Unlink(folder);
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                kept.Add(folder);
            }
        }

        return kept;
    }

    /// <summary>Deletes the junctions in a folder (the links only, never what they point to), which Directory.Delete would try to unmount as volumes.</summary>
    private static void Unlink(string folder)
    {
        foreach (var sub in Directory.GetDirectories(folder))
        {
            if (new DirectoryInfo(sub).LinkTarget is not null)
                Directory.Delete(sub);
            else
                Unlink(sub);
        }
    }

    /// <summary>
    /// What to tell someone running a copy that isn't the installed one (an unzipped release, or winget's copy after
    /// winget upgrade): that setup hasn't run, or that the installed copy, which their AI clients use, is another
    /// version. Null for the installed copy, and for a development build (no MCP server beside it).
    /// </summary>
    public static string? UpgradeNote(string version) =>
        UpgradeNote(AppContext.BaseDirectory, version, UserRoot,
            exe => File.Exists(exe) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion : null);

    internal static string? UpgradeNote(string self, string version, string userRoot, Func<string, string?> installedVersion)
    {
        var full = Path.GetFullPath(self).TrimEnd('\\');
        if (full.StartsWith(Path.GetFullPath(userRoot).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Path.Combine(full, "jumpbag-mcp.exe")))
            return null;

        var installed = installedVersion(Path.Combine(userRoot, "current", "jumpbag.exe"));
        if (installed is null)
            return "JumpBag isn't set up yet: run 'jumpbag setup' to install it and register it with your AI clients.";
        if (installed == version)
            return null;

        // Two builds of the same version differ only in the commit the build appends: show it then.
        var same = installed.Split('+')[0] == version.Split('+')[0];
        return $"This is JumpBag {(same ? Short(version) : version.Split('+')[0])}, but setup installed {(same ? Short(installed) : installed.Split('+')[0])}, " +
            "which your AI clients use: run 'jumpbag setup' to update them.";
    }

    /// <summary>A version with the build's commit cut to 7 characters: 0.2.0+1a2b3c4.</summary>
    public static string Short(string version) =>
        version.Split('+') is [var number, var commit] ? $"{number}+{commit[..Math.Min(7, commit.Length)]}" : version;

    /// <summary>
    /// The file that marks a skill folder as JumpBag's. It ships inside skill/jumpbag, so every copy of the skill
    /// (setup, install.ps1) has it, and a folder of someone else's never does.
    /// </summary>
    public const string SkillMarker = ".jumpbag-skill";

    /// <summary>
    /// Makes <paramref name="link"/> a junction to <paramref name="target"/>. Re-pointing deletes only the junction,
    /// never what it points to, and works while a client runs the server through it. Junctions need no
    /// administrator rights or developer mode, unlike symbolic links. Made directly (FSCTL_SET_REPARSE_POINT),
    /// not through cmd's mklink, so no character in a path (%, &amp;, ^) can be read as anything but a path.
    /// </summary>
    public static void PointJunction(string link, string target)
    {
        target = Path.GetFullPath(target).TrimEnd('\\');
        if (!Directory.Exists(target))
            throw new IOException($"{target} doesn't exist.");

        var info = new DirectoryInfo(link);
        if (info.Exists)
        {
            if (info.LinkTarget is null)
                throw new IOException($"{link} is a real folder, not the junction setup makes; remove it and run setup again.");
            info.Delete(); // the junction only
        }

        Directory.CreateDirectory(link);
        try
        {
            SetMountPoint(link, target);
        }
        catch
        {
            Directory.Delete(link);
            throw;
        }
    }

    private static void SetMountPoint(string link, string target)
    {
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target + @"\");
        var print = Encoding.Unicode.GetBytes(target);
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.Unicode, leaveOpen: true))
        {
            writer.Write(0xA0000003u);                                       // IO_REPARSE_TAG_MOUNT_POINT
            writer.Write((ushort)(8 + substitute.Length + 2 + print.Length + 2)); // ReparseDataLength
            writer.Write((ushort)0);                                         // Reserved
            writer.Write((ushort)0);                                         // SubstituteNameOffset
            writer.Write((ushort)substitute.Length);
            writer.Write((ushort)(substitute.Length + 2));                   // PrintNameOffset
            writer.Write((ushort)print.Length);
            writer.Write(substitute);
            writer.Write((ushort)0);
            writer.Write(print);
            writer.Write((ushort)0);
        }

        const uint GenericWrite = 0x40000000, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        using var handle = CreateFileW(link, GenericWrite, 0, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException($"Couldn't open {link} to make it a junction (error {Marshal.GetLastWin32Error()}).");

        var bytes = buffer.ToArray();
        if (!DeviceIoControl(handle, 0x000900A4 /* FSCTL_SET_REPARSE_POINT */, bytes, (uint)bytes.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException($"Couldn't make {link} a junction to {target} (error {Marshal.GetLastWin32Error()}).");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    /// <summary>A skill folder is ours only when it holds JumpBag's marker file, so a folder of someone else's with the same name is left alone.</summary>
    public static bool IsOurSkill(string folder) => File.Exists(Path.Combine(folder, SkillMarker));

    /// <summary>
    /// Keeps a client's config as it was before JumpBag first touched it: that backup is written once and never
    /// overwritten, so a second run doesn't replace the original with JumpBag's own edit. An edit that loses the file's
    /// comments gets a dated backup too, because the first one may be older than they are. Returns the backup that
    /// holds the file as it was before JumpBag, or, when comments go, as it is now.
    /// </summary>
    public static string BackUp(string file, bool losesComments)
    {
        var backup = file + ".jumpbag-backup";
        if (File.Exists(backup))
        {
            if (!losesComments)
                return backup;
            backup += $"-{DateTime.Now:yyyyMMdd-HHmmss}";
        }

        File.Copy(file, backup, overwrite: true);
        return backup;
    }

    /// <summary>
    /// Makes a folder the same as another, file by file. Nothing is deleted before its replacement is there, so a file
    /// that a program holds leaves a folder that still works, and that a later setup recognizes and finishes.
    /// </summary>
    public static void Mirror(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from).OrderByDescending(f => Path.GetFileName(f) == SkillMarker))
            CopyFile(file, to);
        foreach (var folder in Directory.GetDirectories(from))
            Mirror(folder, Path.Combine(to, Path.GetFileName(folder)));
        foreach (var file in Directory.GetFiles(to).Where(f => !File.Exists(Path.Combine(from, Path.GetFileName(f)))))
            File.Delete(file);
        foreach (var folder in Directory.GetDirectories(to).Where(f => !Directory.Exists(Path.Combine(from, Path.GetFileName(f)))))
            Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// Copies a file without its "downloaded from the internet" mark, as an installer does. File.Copy keeps the mark,
    /// and with it SmartScreen can stop every admin session and the tray icon.
    /// </summary>
    public static void CopyFile(string file, string folder)
    {
        var copy = Path.Combine(folder, Path.GetFileName(file));
        File.Copy(file, copy, overwrite: true);
        File.Delete(copy + ":Zone.Identifier");
    }

    /// <summary>Removes JumpBag's skill. The marker goes last, so a file that a program holds leaves a folder that the next run still recognizes.</summary>
    public static void RemoveSkill(string folder)
    {
        if (!Directory.Exists(folder) || !IsOurSkill(folder))
            return;
        foreach (var inside in Directory.GetDirectories(folder))
            Directory.Delete(inside, recursive: true);
        foreach (var file in Directory.GetFiles(folder).Where(f => Path.GetFileName(f) != SkillMarker))
            File.Delete(file);
        Directory.Delete(folder, recursive: true);
    }
}
