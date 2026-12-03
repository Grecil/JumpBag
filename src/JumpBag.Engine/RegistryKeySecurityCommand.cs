using System.Management.Automation;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace JumpBag.Engine;

/// <summary>
/// A registry key's owner and permissions, for keys Windows protects (owned by TrustedInstaller, with read-only
/// rights for administrators). Taking ownership makes Administrators the owner with full control of that one key;
/// putting it back writes the saved owner and permissions exactly, TrustedInstaller included, which needs the
/// restore privilege administrators hold but regedit and PowerShell's Set-Acl don't use.
/// </summary>
internal static class RegistryKeySecurity
{
    private const AccessControlSections OwnerAndAccess = AccessControlSections.Owner | AccessControlSections.Access;

    private static (RegistryHive Hive, string Subkey) Split(string path)
    {
        var normalized = Core.Safety.RegistryPaths.Normalize(path) ?? throw new ArgumentException($"'{path}' isn't an HKLM or HKCU key.");
        if (normalized.Length <= 5)
            throw new ArgumentException($"'{path}' is a whole hive: name a key under it.");
        return (normalized.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, normalized[5..]);
    }

    private static RegistryKey Open(string path, RegistryRights rights)
    {
        var (hive, subkey) = Split(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        return root.OpenSubKey(subkey, RegistryKeyPermissionCheck.ReadWriteSubTree, rights)
            ?? throw new InvalidOperationException($"{path} doesn't exist.");
    }

    /// <summary>The key's owner and permissions as SDDL.</summary>
    public static string Read(string path)
    {
        using var key = Open(path, RegistryRights.ReadPermissions);
        return key.GetAccessControl(OwnerAndAccess).GetSecurityDescriptorSddlForm(OwnerAndAccess);
    }

    /// <summary>The key's owner, by account name where Windows can name it.</summary>
    public static string Owner(string path)
    {
        using var key = Open(path, RegistryRights.ReadPermissions);
        var owner = key.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        try
        {
            return owner?.Translate(typeof(NTAccount)).Value ?? "";
        }
        catch (IdentityNotMappedException)
        {
            return owner?.Value ?? "";
        }
    }

    /// <summary>Makes Administrators the owner of this one key (not its subkeys) and gives them full control of it.</summary>
    public static void Take(string path)
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        using (Privileges.Enable("SeTakeOwnershipPrivilege"))
        {
            using (var key = Open(path, RegistryRights.TakeOwnership | RegistryRights.ReadPermissions))
            {
                var security = key.GetAccessControl(AccessControlSections.Owner);
                security.SetOwner(administrators);
                key.SetAccessControl(security);
            }

            using (var key = Open(path, RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
            {
                var security = key.GetAccessControl(AccessControlSections.Access);
                security.AddAccessRule(new RegistryAccessRule(administrators, RegistryRights.FullControl, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                key.SetAccessControl(security);
            }
        }
    }

    /// <summary>Writes the saved owner and permissions back exactly.</summary>
    public static void Restore(string path, string sddl)
    {
        using (Privileges.Enable("SeRestorePrivilege", "SeTakeOwnershipPrivilege"))
        {
            using var key = Open(path, RegistryRights.TakeOwnership | RegistryRights.ChangePermissions | RegistryRights.ReadPermissions);
            var security = new RegistrySecurity();
            security.SetSecurityDescriptorSddlForm(sddl, OwnerAndAccess);
            key.SetAccessControl(security);
        }
    }
}

/// <summary>Get-RegistryKeySecurity -Path HKLM\...: @{ sddl; owner } for capture and checks.</summary>
[Cmdlet(VerbsCommon.Get, "RegistryKeySecurity")]
public sealed class GetRegistryKeySecurityCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Path { get; set; } = "";

    protected override void ProcessRecord() =>
        WriteObject(new System.Collections.Hashtable { ["sddl"] = RegistryKeySecurity.Read(Path), ["owner"] = RegistryKeySecurity.Owner(Path) });
}

/// <summary>Set-RegistryKeySecurity -Path HKLM\... -TakeOwnership, or -Sddl '...' to put saved security back.</summary>
[Cmdlet(VerbsCommon.Set, "RegistryKeySecurity")]
public sealed class SetRegistryKeySecurityCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    public string Path { get; set; } = "";

    [Parameter]
    public SwitchParameter TakeOwnership { get; set; }

    [Parameter]
    public string? Sddl { get; set; }

    protected override void ProcessRecord()
    {
        if (TakeOwnership)
            RegistryKeySecurity.Take(Path);
        else if (Sddl is { Length: > 0 })
            RegistryKeySecurity.Restore(Path, Sddl);
        else
            throw new ArgumentException("Pass -TakeOwnership, or -Sddl with the security to put back.");
    }
}
