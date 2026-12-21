using System.Security.AccessControl;
using System.Security.Principal;

namespace JumpBag.Core.Watcher;

/// <summary>
/// Secures the watcher service's folder and the one above it: SYSTEM and administrators may change them, everyone
/// else on the PC may only read them, so no program can plant findings or edit the history the rules judge.
/// </summary>
public static class WatchFolder
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>
    /// Creates or secures both folders. Any account may create folders in ProgramData, so one that another account
    /// made first, or a link, is moved aside as it is: an owner can always change permissions back, and SYSTEM would
    /// write wherever a link leads. Returns where each one went. <paramref name="you"/> gets SYSTEM's part as well, for tests, which don't run as SYSTEM.
    /// </summary>
    public static List<string> Secure(string folder, SecurityIdentifier? you = null)
    {
        SecurityIdentifier[] trusted = you is null ? [System, Administrators] : [System, Administrators, you];
        var moved = new List<string>();

        // The one above first: after that, nobody else can put anything new in it.
        foreach (var path in new[] { Path.GetDirectoryName(folder)!, folder })
        {
            bool Foreign() => IsForeign(path, trusted)
                || (path == folder && Directory.EnumerateFileSystemEntries(path).Any(item => IsForeign(item, trusted)));

            if (Path.Exists(path) && (Foreign() || !Directory.Exists(path)))
            {
                var aside = $"{path}.not-ours-{Guid.NewGuid():N}";
                Directory.Move(path, aside);
                moved.Add(aside);
            }

            var directory = new DirectoryInfo(path);
            // A new one each time: .NET writes nothing for a security object that it already wrote once.
            directory.Create(Security(trusted)); // made with its permissions, so there's no moment without them
            if (Foreign())
                throw new IOException($"Another account keeps putting its own folder at {path}, so the watcher can't use it.");
            directory.SetAccessControl(Security(trusted));
        }

        return moved;
    }

    /// <summary>True for a link, and for a file or folder whose owner isn't trusted.</summary>
    internal static bool IsForeign(string path, IReadOnlyList<SecurityIdentifier> trusted)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            return true;
        FileSystemSecurity security = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
            : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
        return security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !trusted.Contains(owner);
    }

    private static DirectorySecurity Security(IReadOnlyList<SecurityIdentifier> trusted)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var (sid, rights) in trusted.Select(t => (t, FileSystemRights.FullControl)).Append((Users, FileSystemRights.ReadAndExecute)))
            security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }
}
