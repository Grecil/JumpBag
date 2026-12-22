using System.IO.Enumeration;
using System.Security.AccessControl;
using System.Security.Principal;

namespace JumpBag.Core.Safety;

/// <summary>
/// Whether another account could change a file or folder an elevated run uses. Programs running as you can
/// already do what you can (accepted risk 6 in docs/SAFETY.md), so you, Administrators, SYSTEM and
/// TrustedInstaller are trusted. Any other account that can change JumpBag's program, packs or journal would get
/// administrator rights the moment you run it elevated, and SYSTEM rights through the dead-man's switch task.
/// </summary>
public static class OtherWriters
{
    // Rights that change a file or folder, its contents, or who may change it.
    private const FileSystemRights ChangeRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
        | (FileSystemRights)0x40000000 /* GENERIC_WRITE */ | (FileSystemRights)0x10000000 /* GENERIC_ALL */;

    // For the folders above a location, only what lets someone remove or replace it matters: creating new
    // folders beside it (allowed at C:\) doesn't touch it.
    private const FileSystemRights ParentRights =
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
        | (FileSystemRights)0x10000000 /* GENERIC_ALL */;

    private static readonly SecurityIdentifier[] Trusted =
    [
        new(WellKnownSidType.LocalSystemSid, null),
        new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // NT SERVICE\TrustedInstaller
        new(WellKnownSidType.CreatorOwnerSid, null), // stands for whoever creates an item; its rules apply only to new items
    ];

    // As many links as Windows itself follows in one path.
    private const int MaxLinks = 63;

    /// <summary>
    /// Why an elevated command would hand administrator rights to another account, as a refusal; null when nothing it
    /// uses can be changed by one. Always this program, the packs and the journal, plus the command's own extras. The
    /// journal and checkpoints folders are made first: one made later would inherit permissions nobody checked.
    /// </summary>
    public static string? Refusal(string packs, string journal, string? checkpoints = null, params (string What, string Path)[] more)
    {
        (string What, string Path)[] made = checkpoints is null ? [("The journal", journal)] : [("The journal", journal), ("The checkpoints", checkpoints)];
        foreach (var (what, path) in made)
        {
            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // A link that leads nowhere is named by the check.
                return Refusal([(what, path)]) ?? $"{what} folder {path} couldn't be made, so nothing runs with administrator rights: {ex.Message} Nothing was changed.";
            }
        }

        return Refusal([("This copy of JumpBag", AppContext.BaseDirectory), ("The packs", packs), .. made, .. more]);
    }

    /// <summary>The first of these that another account could change, or that is behind a link that can't be followed, as a refusal; null when none.</summary>
    public static string? Refusal((string What, string Path)[] items)
    {
        foreach (var (what, path) in items)
        {
            if (Check(path, null, out var deadLink) is not { } why)
                continue;
            return deadLink
                ? $"{what} can't be checked, so nothing runs with administrator rights: {why} Remove the link, or point it to a folder that exists. Nothing was changed."
                : $"{what} can be changed by another account, so it doesn't run with administrator rights: {why} Move it to a folder only you and administrators can change, or remove that account's access (icacls). Nothing was changed.";
        }

        return null;
    }

    /// <summary>
    /// Null when only you, Administrators, SYSTEM and TrustedInstaller can change the path (every file and folder in
    /// it, when it is a folder, and the folders above it); otherwise the first account that could, and how. A link,
    /// in the path or in the folder, is checked together with what it leads to, and one that can't be followed is a
    /// problem. A path that doesn't exist yet is fine: callers make the folders they will write before they check them.
    /// </summary>
    public static string? Check(string path, SecurityIdentifier? you = null) =>
        Check(path, you, out _);

    private static string? Check(string path, SecurityIdentifier? you, out bool deadLink)
    {
        deadLink = false;
        return Check(path, you ?? WindowsIdentity.GetCurrent().User, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ref deadLink);
    }

    /// <param name="deadLink">Set when the problem is a link that can't be followed, not an account.</param>
    private static string? Check(string path, SecurityIdentifier? you, HashSet<string> seen, ref bool deadLink)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try
        {
            // One link at a time, the highest in the path first, as Windows does: whoever can change any of them
            // decides where the path leads.
            string? first = null;
            for (var followed = 0; FirstLink(full) is { } link; followed++)
            {
                first ??= link;
                if (followed == MaxLinks)
                {
                    deadLink = true;
                    return $"{first} is a link that can't be followed: it leads back to itself, or through too many links.";
                }

                if ((Problem(link, ChangeRights, you) ?? ProblemAbove(link, you)) is { } problem)
                    return problem;
                var target = Target(link);
                if (!Directory.Exists(target) && !File.Exists(target))
                {
                    deadLink = true;
                    return $"{link} is a link that can't be followed: {target} doesn't exist or can't be reached.";
                }

                full = Path.TrimEndingDirectorySeparator(Path.Combine(target, full[link.Length..].TrimStart('\\')));
            }

            if ((!Directory.Exists(full) && !File.Exists(full)) || !seen.Add(full))
                return null;

            if (Problem(full, ChangeRights, you) is { } own)
                return own;
            if (Directory.Exists(full))
            {
                var items = new FileSystemEnumerable<string>(full, (ref FileSystemEntry entry) => entry.ToFullPath(),
                    new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
                {
                    ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsLink(entry.ToFullPath()),
                };
                foreach (var item in items)
                {
                    if ((IsLink(item) ? Check(item, you, seen, ref deadLink) : Problem(item, ChangeRights, you)) is { } problem)
                        return problem;
                }
            }

            return ProblemAbove(full, you);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return $"{full}'s permissions couldn't be read ({ex.Message}).";
        }
    }

    private static string? ProblemAbove(string path, SecurityIdentifier? you)
    {
        for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            // Whoever can delete a folder can also rename it, and put another in its place. A drive has no such right.
            if (Problem(parent, Path.GetDirectoryName(parent) is null ? ParentRights : ParentRights | FileSystemRights.Delete, you) is { } problem)
                return problem;
        }

        return null;
    }

    /// <summary>A junction or symbolic link. Other reparse points (OneDrive's placeholders) lead nowhere else.</summary>
    private static bool IsLink(string path)
    {
        var item = new DirectoryInfo(path);
        return item.Attributes.HasFlag(FileAttributes.ReparsePoint) && item.LinkTarget is not null;
    }

    private static string? FirstLink(string path)
    {
        var parts = new Stack<string>();
        for (var part = path; part is not null; part = Path.GetDirectoryName(part))
            parts.Push(part);
        return parts.FirstOrDefault(IsLink);
    }

    /// <summary>Where a link leads, one step. A drive mounted in a folder is a link to a volume, which .NET gives without its \\?\ prefix.</summary>
    private static string Target(string link)
    {
        var target = new DirectoryInfo(link).LinkTarget!;
        return target.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase) ? @"\\?\" + target : Path.GetFullPath(target, Path.GetDirectoryName(link)!);
    }

    private static string? Problem(string path, FileSystemRights watched, SecurityIdentifier? you)
    {
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !IsTrusted(owner, you))
            return $"{path} is owned by {Name(owner)}, who could change it.";

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
                continue; // applies only to new items below, not this one
            if (rule.IdentityReference is SecurityIdentifier sid && !IsTrusted(sid, you) && (rule.FileSystemRights & watched) != 0)
                return $"{path} can be changed by {Name(sid)}.";
        }

        return null;
    }

    /// <summary>Groups that stand for "every account on this PC": a risk only when there are accounts other than yours.</summary>
    private static readonly SecurityIdentifier[] Everybody =
    [
        new(WellKnownSidType.BuiltinUsersSid, null),
        new(WellKnownSidType.AuthenticatedUserSid, null),
        new(WellKnownSidType.WorldSid, null),
        new(WellKnownSidType.InteractiveSid, null),
    ];

    // APPLICATION PACKAGE AUTHORITY (S-1-15-2-..., S-1-15-3-...): app containers and their capabilities, which run as
    // the signed-in user with fewer rights, so they're programs running as you, not another account.
    private static bool IsTrusted(SecurityIdentifier sid, SecurityIdentifier? you) =>
        Trusted.Contains(sid) || sid == you || sid.Value.StartsWith("S-1-15-", StringComparison.Ordinal)
        || (Everybody.Contains(sid) && !OthersCanSignIn(you));

    private static bool? othersCanSignIn;

    /// <summary>
    /// True when someone other than you can sign in to this PC: it's in a domain, or another local account is
    /// enabled (not counting the built-in Administrator, which is an administrator anyway). When unsure, true.
    /// </summary>
    internal static bool OthersCanSignIn(SecurityIdentifier? you) => othersCanSignIn ??= ReadOthersCanSignIn(you);

    private static bool ReadOthersCanSignIn(SecurityIdentifier? you)
    {
        try
        {
            using (var computer = new System.Management.ManagementObjectSearcher("SELECT PartOfDomain FROM Win32_ComputerSystem"))
            {
                if (computer.Get().Cast<System.Management.ManagementBaseObject>().Any(c => c["PartOfDomain"] is true))
                    return true;
            }

            // Joined to Microsoft Entra ID: any account in the organization may sign in, with no local account.
            using (var join = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo"))
            {
                if (join?.SubKeyCount > 0)
                    return true;
            }

            using var accounts = new System.Management.ManagementObjectSearcher("SELECT SID FROM Win32_UserAccount WHERE LocalAccount = TRUE AND Disabled = FALSE");
            return accounts.Get().Cast<System.Management.ManagementBaseObject>()
                .Select(a => a["SID"] as string)
                .OfType<string>()
                .Any(sid => sid != you?.Value && !sid.EndsWith("-500", StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return true;
        }
    }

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
}
