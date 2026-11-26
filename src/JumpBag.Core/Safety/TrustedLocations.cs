using System.Security.AccessControl;
using System.Security.Principal;

namespace JumpBag.Core.Safety;

/// <summary>
/// Where an elevated agent may run from and read from. Anything a normal account can change (its own
/// folders, a repository checkout, %LOCALAPPDATA%) could be swapped by any program that account runs,
/// and an elevated run would then do that program's bidding: the program itself, the packs whose
/// scripts it runs, and the journal whose saved state undo writes back. Elevated runs therefore use
/// only locations that administrators alone can change.
/// </summary>
public static class TrustedLocations
{
    /// <summary>%ProgramFiles%\JumpBag: the machine install (install.ps1 -Machine or -Service).</summary>
    public static string MachineRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "JumpBag");

    /// <summary>How to install or repair the machine install, for messages: release users have no install.ps1.</summary>
    public const string InstallHint = "run 'jumpbag setup --service' from an elevated terminal in the unzipped release (from a source checkout: skill/install.ps1 -Service)";

    public static string MachinePacks => Path.Combine(MachineRoot, "packs");

    public static string MachineCli => Path.Combine(MachineRoot, "cli");

    /// <summary>%ProgramData%\JumpBag\journal, secured when created.</summary>
    public static string MachineJournal => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "JumpBag", "journal");

    // Rights that change a file or folder, its contents, or who may change it.
    private const FileSystemRights ChangeRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
        | (FileSystemRights)0x40000000 /* GENERIC_WRITE */ | (FileSystemRights)0x10000000 /* GENERIC_ALL */;

    // For the folders above a location, only what lets someone remove or replace it matters: creating
    // new folders beside it (allowed at C:\) doesn't touch it.
    private const FileSystemRights ParentRights =
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
        | (FileSystemRights)0x10000000 /* GENERIC_ALL */;

    private static readonly SecurityIdentifier[] Admins =
    [
        new(WellKnownSidType.LocalSystemSid, null),
        new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // NT SERVICE\TrustedInstaller
    ];

    /// <summary>
    /// Null when only administrators can change the path (every file and folder in it, when it is a
    /// folder, and the folders above it); otherwise the first reason it can't be trusted.
    /// </summary>
    public static string? WhyNotAdminOnly(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        if (!Directory.Exists(full) && !File.Exists(full))
            return $"{full} doesn't exist.";

        try
        {
            var items = Directory.Exists(full)
                ? Directory.EnumerateFileSystemEntries(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }).Prepend(full)
                : [full];
            foreach (var item in items)
            {
                if (Problem(item, ChangeRights) is { } problem)
                    return problem;
            }

            for (var parent = Path.GetDirectoryName(full); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if (Problem(parent, ParentRights) is { } problem)
                    return problem;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return $"{full}'s permissions couldn't be read ({ex.Message}).";
        }

        return null;
    }

    private static string? Problem(string path, FileSystemRights watched)
    {
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !IsAdmin(owner))
            return $"{path} is owned by {Name(owner)}, who could change its permissions.";

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
                continue; // applies only to new items below, not this one
            if (rule.IdentityReference is SecurityIdentifier sid && !IsAdmin(sid) && (rule.FileSystemRights & watched) != 0)
                return $"{path} can be changed by {Name(sid)}.";
        }

        return null;
    }

    private static bool IsAdmin(SecurityIdentifier sid) => Admins.Contains(sid);

    private static string Name(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }

    /// <summary>Creates a folder (and its parents) so that only SYSTEM and administrators can change it; everyone else may read.</summary>
    public static void CreateAdminOnly(string folder)
    {
        var directory = Directory.CreateDirectory(folder);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }
}
