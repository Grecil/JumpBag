using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace JumpBag.Core.Setup;

/// <summary>File-system steps of jumpbag setup that are worth testing on their own.</summary>
public static class InstallLayout
{
    /// <summary>
    /// The file that marks a skill folder as JumpBag's. It ships inside skill/jumpbag, so every copy of the skill
    /// (setup, install.ps1, the plugin) has it, and a folder of someone else's never does.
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

    /// <summary>A skill folder is ours only when it holds JumpBag's marker file; "windows" is a common name for a skill of one's own.</summary>
    public static bool IsOurSkill(string folder) => File.Exists(Path.Combine(folder, SkillMarker));

    /// <summary>
    /// Keeps a client's config as it was before JumpBag first touched it: the backup is written once and never
    /// overwritten, so a second run doesn't replace the original with JumpBag's own edit.
    /// </summary>
    public static void BackUpOnce(string file)
    {
        var backup = file + ".jumpbag-backup";
        if (!File.Exists(backup))
            File.Copy(file, backup);
    }
}
