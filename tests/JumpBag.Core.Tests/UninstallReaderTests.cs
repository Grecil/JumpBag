using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>The one reader of the uninstall keys, against a scratch key.</summary>
public sealed class UninstallReaderTests : IDisposable
{
    private readonly string path = $@"Software\JumpBagPlaceholder\Uninstall-{Guid.NewGuid():N}";
    private readonly RegistryKey list;
    private readonly RegistryKey app;

    public UninstallReaderTests()
    {
        list = Registry.CurrentUser.CreateSubKey(path);
        app = list.CreateSubKey("App");
        app.SetValue("DisplayName", " App ");
    }

    public void Dispose()
    {
        // The handles were opened before reading was denied, so they can still allow it again.
        Deny(list, false);
        Deny(app, false);
        app.Dispose();
        list.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
    }

    private static void Deny(RegistryKey key, bool deny)
    {
        var rule = new RegistryAccessRule(WindowsIdentity.GetCurrent().User!, RegistryRights.QueryValues, AccessControlType.Deny);
        var security = new RegistrySecurity();
        security.SetSecurityDescriptorBinaryForm(key.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        if (deny)
            security.AddAccessRule(rule);
        else
            security.RemoveAccessRuleSpecific(rule);
        key.SetAccessControl(security);
    }

    private List<UninstallEntry> Read(bool skipUnreadable, string? at = null) =>
        AppsCollector.Read(RegistryHive.CurrentUser, RegistryView.Registry64, at ?? path, "user", skipUnreadable);

    [Fact]
    public void AListThatCantBeReadThrowsUnlessTheCallerSkipsIt()
    {
        Assert.Equal("App", Assert.Single(Read(false)).Name);

        Deny(list, true);

        Assert.Throws<SecurityException>(() => Read(skipUnreadable: false));
        Assert.Empty(Read(skipUnreadable: true));
    }

    [Fact]
    public void AnEntryThatCantBeReadThrows()
    {
        Deny(app, true);

        Assert.Throws<SecurityException>(() => Read(skipUnreadable: false));
    }

    [Fact]
    public void AMissingListHasNoEntries() => Assert.Empty(Read(false, path + "-missing"));
}
