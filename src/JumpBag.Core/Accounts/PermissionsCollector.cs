using System.Security.AccessControl;
using System.Security.Principal;

namespace JumpBag.Core.Accounts;

public sealed record AccessRule(string Account, string Rights, bool Allow, bool Inherited);

public sealed record PermissionsReport
{
    public string Path { get; init; } = "";
    public bool Exists { get; init; }
    public bool Folder { get; init; }
    public string? Owner { get; init; }

    /// <summary>The owner is an account this PC doesn't know (typically from another PC or a reinstall).</summary>
    public bool OwnerUnknown { get; init; }

    public List<AccessRule> Rules { get; init; } = [];
    public bool CanList { get; init; }
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Who owns a file or folder and who may use it. Read-only.</summary>
public static class PermissionsCollector
{
    public static PermissionsReport Collect(string path)
    {
        var notes = new List<string>();
        var full = System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        var folder = Directory.Exists(full);
        if (!folder && !File.Exists(full))
            return new PermissionsReport { Path = full, Findings = [$"{full} doesn't exist (or a parent folder can't be opened)."] };

        FileSystemSecurity? security = null;
        try
        {
            security = folder ? new DirectoryInfo(full).GetAccessControl() : new FileInfo(full).GetAccessControl();
        }
        catch (UnauthorizedAccessException)
        {
            notes.Add("Reading this item's permissions was denied; run as administrator to see them.");
        }

        string? owner = null;
        var ownerUnknown = false;
        var rules = new List<AccessRule>();
        if (security is not null)
        {
            if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier sid)
                (owner, ownerUnknown) = Name(sid);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var (account, unknown) = Name((SecurityIdentifier)rule.IdentityReference);
                rules.Add(new AccessRule(unknown ? $"{account} (unknown account)" : account, Rights(rule.FileSystemRights), rule.AccessControlType == AccessControlType.Allow, rule.IsInherited));
            }
        }

        var canList = true;
        try
        {
            if (folder)
                _ = Directory.EnumerateFileSystemEntries(full).FirstOrDefault();
            else
                using (File.OpenRead(full)) { }
        }
        catch (UnauthorizedAccessException)
        {
            canList = false;
        }
        catch (IOException)
        {
        }

        var report = new PermissionsReport
        {
            Path = full,
            Exists = true,
            Folder = folder,
            Owner = owner,
            OwnerUnknown = ownerUnknown,
            Rules = rules,
            CanList = canList,
            Notes = notes,
        };
        return report with { Findings = Findings(report) };
    }

    private static (string Name, bool Unknown) Name(SecurityIdentifier sid)
    {
        try
        {
            return (sid.Translate(typeof(NTAccount)).Value, false);
        }
        catch (IdentityNotMappedException)
        {
            return (sid.Value, true);
        }
    }

    internal static string Rights(FileSystemRights rights)
    {
        // Generic bits (high four) appear on rules that only apply to new files and subfolders.
        var bits = unchecked((uint)rights);
        if ((bits & 0xF0000000) != 0)
        {
            var generic = (bits & 0x10000000) != 0 ? "full control"
                : (bits & 0xC0000000) == 0xC0000000 && (bits & 0x00010000) != 0 ? "modify"
                : (bits & 0xC0000000) == 0xC0000000 ? "read and write"
                : (bits & 0x80000000) != 0 ? "read"
                : (bits & 0x40000000) != 0 ? "write"
                : "execute";
            return $"{generic} (for new items)";
        }

        return Specific(rights);
    }

    private static string Specific(FileSystemRights rights) =>
        rights.HasFlag(FileSystemRights.FullControl) ? "full control"
        : rights.HasFlag(FileSystemRights.Modify) ? "modify"
        : rights.HasFlag(FileSystemRights.ReadAndExecute) && rights.HasFlag(FileSystemRights.Write) ? "read and write"
        : rights.HasFlag(FileSystemRights.ReadAndExecute) ? "read"
        : rights.HasFlag(FileSystemRights.Write) ? "write"
        : rights.ToString();

    internal static List<string> Findings(PermissionsReport r)
    {
        var findings = new List<string>();
        var unknownRules = r.Rules.Where(x => x.Account.EndsWith("(unknown account)", StringComparison.Ordinal)).ToList();

        if (!r.CanList && (r.OwnerUnknown || unknownRules.Count > 0))
            findings.Add($"Access is denied, and {(r.OwnerUnknown ? "the owner" : "the permissions")} belong to an account this PC doesn't know: usually a drive or folder from another PC or an earlier Windows install. permissions.ownership.take path=\"{r.Path}\" makes you the owner and gives you full access, saving the old owners and permissions for undo.");
        else if (!r.CanList)
            findings.Add($"Access is denied for your account. If this is your own data, permissions.ownership.take path=\"{r.Path}\" gives you access (with undo). If it belongs to another account on this PC, ask them to share it instead.");
        else if (r.OwnerUnknown)
            findings.Add("The owner is an account this PC doesn't know (from another PC or an earlier install). Access works now through other permissions; taking ownership only matters if changing permissions is refused.");

        if (r.Rules.Any(x => !x.Allow))
            findings.Add($"There are Deny rules ({string.Join(", ", r.Rules.Where(x => !x.Allow).Select(x => $"{x.Account}: {x.Rights}"))}), which win over Allow rules for the same account.");
        return findings;
    }
}
