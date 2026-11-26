using System.ComponentModel;
using System.Management.Automation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;

namespace JumpBag.Engine;

/// <summary>
/// Set-ItemSecurity: writes an item's owner and permissions back exactly from a saved SDDL string, for undo.
/// Owners from other PCs (accounts this PC can't name) can only be put back with the restore privilege,
/// which administrators hold but tools like icacls don't use; this enables it for the call. System folders
/// are refused.
/// </summary>
[Cmdlet(VerbsCommon.Set, "ItemSecurity")]
public sealed class ItemSecurityCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Path { get; set; } = "";

    [Parameter(Mandatory = true)]
    public string Sddl { get; set; } = "";

    /// <summary>Folders whose permissions Windows depends on; never rewritten.</summary>
    internal static bool IsProtected(string path)
    {
        var full = System.IO.Path.GetFullPath(path).TrimEnd('\\');
        if (full.Length <= 3)
            return true; // a drive root
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        ];
        return roots.Where(r => r.Length > 0).Any(r => full.Equals(r, StringComparison.OrdinalIgnoreCase) || full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase));
    }

    internal static void Apply(string path, string sddl)
    {
        if (IsProtected(path))
            throw new InvalidOperationException($"{path} is a system location; its permissions aren't changed.");
        var folder = Directory.Exists(path);
        if (!folder && !File.Exists(path))
            throw new InvalidOperationException($"{path} doesn't exist.");

        FileSystemSecurity security = folder ? new DirectorySecurity() : new FileSecurity();
        security.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Owner | AccessControlSections.Access);
        using (Privileges.Enable("SeRestorePrivilege", "SeTakeOwnershipPrivilege"))
        {
            if (folder)
                new DirectoryInfo(path).SetAccessControl((DirectorySecurity)security);
            else
                new FileInfo(path).SetAccessControl((FileSecurity)security);
        }
    }

    protected override void ProcessRecord() => Apply(Path, Sddl);
}

/// <summary>
/// Get-ItemSecurity: an item's owner and permissions as SDDL, in the same form Set-ItemSecurity writes back
/// (Get-Acl's Sddl property is empty in ConstrainedLanguage). With -CurrentUser, the signed-in user's SID.
/// </summary>
[Cmdlet(VerbsCommon.Get, "ItemSecurity")]
[OutputType(typeof(string))]
public sealed class GetItemSecurityCommand : PSCmdlet
{
    [Parameter(Mandatory = true, ParameterSetName = "Item")]
    public string Path { get; set; } = "";

    [Parameter(Mandatory = true, ParameterSetName = "User")]
    public SwitchParameter CurrentUser { get; set; }

    internal static string Read(string path)
    {
        const AccessControlSections Sections = AccessControlSections.Owner | AccessControlSections.Access;
        return Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(Sections).GetSecurityDescriptorSddlForm(Sections)
            : new FileInfo(path).GetAccessControl(Sections).GetSecurityDescriptorSddlForm(Sections);
    }

    protected override void ProcessRecord() =>
        WriteObject(CurrentUser ? System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value : Read(Path));
}

/// <summary>Turns token privileges on for a block and back off afterwards.</summary>
internal sealed class Privileges : IDisposable
{
    private readonly IntPtr token;
    private readonly List<long> enabled = [];

    private Privileges(IntPtr token) => this.token = token;

    // TOKEN_PRIVILEGES with one LUID_AND_ATTRIBUTES; the LUID sits at offset 4, so 4-byte packing.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public static Privileges Enable(params string[] names)
    {
        const int AdjustAndQuery = 0x0020 | 0x0008;
        if (!OpenProcessToken(GetCurrentProcess(), AdjustAndQuery, out var token))
            throw new Win32Exception();
        var result = new Privileges(token);
        foreach (var name in names)
        {
            if (!LookupPrivilegeValue(null, name, out var luid))
                throw new Win32Exception();
            var state = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 }; // SE_PRIVILEGE_ENABLED
            AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
            if (Marshal.GetLastWin32Error() != 0)
            {
                result.Dispose();
                throw new InvalidOperationException($"Restoring owners needs administrator rights ({name} isn't available).");
            }

            result.enabled.Add(luid);
        }

        return result;
    }

    public void Dispose()
    {
        foreach (var luid in enabled)
        {
            var state = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 0 };
            AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero);
        }

        CloseHandle(token);
    }
}
