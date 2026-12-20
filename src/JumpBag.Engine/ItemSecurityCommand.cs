using System.ComponentModel;
using System.Management.Automation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace JumpBag.Engine;

/// <summary>
/// Set-ItemSecurity: writes an item's owner and permissions back exactly from a saved SDDL string, for undo.
/// Owners from other PCs (accounts this PC can't name) can only be put back with the restore privilege,
/// which administrators hold but tools like icacls don't use; this enables it for the call.
/// </summary>
[Cmdlet(VerbsCommon.Set, "ItemSecurity")]
public sealed class ItemSecurityCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Path { get; set; } = "";

    [Parameter(Mandatory = true)]
    public string Sddl { get; set; } = "";

    internal static void Apply(string path, string sddl)
    {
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
/// (owners from other PCs included). With -Owner, the owner's SID; with -CurrentUser, the signed-in user's.
/// </summary>
[Cmdlet(VerbsCommon.Get, "ItemSecurity")]
[OutputType(typeof(string))]
public sealed class GetItemSecurityCommand : PSCmdlet
{
    [Parameter(Mandatory = true, ParameterSetName = "Item")]
    public string Path { get; set; } = "";

    /// <summary>Only the owner, as a SID. SDDL writes well-known accounts as aliases (the built-in Administrator is "LA"), so don't compare a SID with it.</summary>
    [Parameter(ParameterSetName = "Item")]
    public SwitchParameter Owner { get; set; }

    [Parameter(Mandatory = true, ParameterSetName = "User")]
    public SwitchParameter CurrentUser { get; set; }

    private const AccessControlSections OwnerAndAccess = AccessControlSections.Owner | AccessControlSections.Access;

    internal static string OwnerOf(string path) => Descriptor(path).GetOwner(typeof(SecurityIdentifier))!.Value;

    internal static string Read(string path) => Descriptor(path).GetSecurityDescriptorSddlForm(OwnerAndAccess);

    /// <summary>
    /// An item's owner and permissions. Where they don't let administrators read them (a file from another PC that
    /// names only its old account), they are read the way backup programs do, with the backup privilege.
    /// </summary>
    internal static FileSystemSecurity Descriptor(string path)
    {
        var folder = Directory.Exists(path);
        try
        {
            return folder ? new DirectoryInfo(path).GetAccessControl(OwnerAndAccess) : new FileInfo(path).GetAccessControl(OwnerAndAccess);
        }
        catch (UnauthorizedAccessException) when (WithBackupPrivilege(path) is { } bytes)
        {
            FileSystemSecurity security = folder ? new DirectorySecurity() : new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(bytes, OwnerAndAccess);
            return security;
        }
    }

    private static byte[]? WithBackupPrivilege(string path)
    {
        const uint ReadControl = 0x00020000, ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000;
        const uint OpenReparsePoint = 0x00200000; // a link's own permissions, not those of the folder it points to
        const uint OwnerAndDacl = 0x1 | 0x4;
        Privileges privileges;
        try
        {
            privileges = Privileges.Enable("SeBackupPrivilege");
        }
        catch (InvalidOperationException)
        {
            return null; // not an administrator: the original "access denied" stands
        }

        using (privileges)
        using (var handle = CreateFileW(path, ReadControl, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero))
        {
            if (handle.IsInvalid || GetSecurityInfo(handle, 1 /* SE_FILE_OBJECT */, OwnerAndDacl, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor) != 0)
                return null;
            try
            {
                var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                return bytes;
            }
            finally
            {
                LocalFree(descriptor);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    protected override void ProcessRecord() =>
        WriteObject(CurrentUser ? System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value : Owner ? OwnerOf(Path) : Read(Path));
}

/// <summary>
/// Grant-ItemOwnership: makes an account the owner of a file or folder and gives it full control, which a folder's
/// contents inherit. It uses the take-ownership and restore privileges, so it also works where the permissions
/// leave administrators out. icacls doesn't use them, and its /grant with /T skips files that don't inherit.
/// </summary>
[Cmdlet(VerbsSecurity.Grant, "ItemOwnership")]
public sealed class GrantItemOwnershipCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Path { get; set; } = "";

    [Parameter(Mandatory = true)]
    public string Sid { get; set; } = "";

    internal static void Apply(string path, string sid)
    {
        var account = new SecurityIdentifier(sid);
        var folder = Directory.Exists(path);
        if (!folder && !File.Exists(path))
            throw new InvalidOperationException($"{path} doesn't exist.");

        using (Privileges.Enable("SeRestorePrivilege", "SeTakeOwnershipPrivilege"))
        {
            // The owner first: an owner can always read and change the permissions.
            FileSystemSecurity owner = folder ? new DirectorySecurity() : new FileSecurity();
            owner.SetOwner(account);
            Write(path, folder, owner);

            // An item that inherits full control from a folder already changed needs no entry of its own.
            FileSystemSecurity security = folder ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access) : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            if (TestItemOwnershipCommand.HasFullControl(security, account))
                return;
            var inherit = folder ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            Write(path, folder, security);
        }
    }

    private static void Write(string path, bool folder, FileSystemSecurity security)
    {
        if (folder)
            new DirectoryInfo(path).SetAccessControl((DirectorySecurity)security);
        else
            new FileInfo(path).SetAccessControl((FileSecurity)security);
    }

    protected override void ProcessRecord() => Apply(Path, Sid);
}

/// <summary>Test-ItemOwnership: whether an account owns a file or folder and has full control of it.</summary>
[Cmdlet(VerbsDiagnostic.Test, "ItemOwnership")]
[OutputType(typeof(bool))]
public sealed class TestItemOwnershipCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Path { get; set; } = "";

    [Parameter(Mandatory = true)]
    public string Sid { get; set; } = "";

    internal static bool Owns(string path, string sid)
    {
        var security = GetItemSecurityCommand.Descriptor(path);
        var account = new SecurityIdentifier(sid);
        return account.Equals(security.GetOwner(typeof(SecurityIdentifier))) && HasFullControl(security, account);
    }

    /// <summary>An entry that allows the account full control of the item itself, and none that denies it anything.</summary>
    internal static bool HasFullControl(FileSystemSecurity security, SecurityIdentifier account)
    {
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => account.Equals(r.IdentityReference) && !r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)).ToList();
        return rules.Any(r => r.AccessControlType == AccessControlType.Allow && r.FileSystemRights.HasFlag(FileSystemRights.FullControl))
            && !rules.Any(r => r.AccessControlType == AccessControlType.Deny);
    }

    protected override void ProcessRecord() => WriteObject(Owns(Path, Sid));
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
