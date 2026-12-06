using JumpBag.Core.Settings;

namespace JumpBag.Core.Tests;

/// <summary>Group Policy and MDM: what's set, what it does, and who set it.</summary>
public sealed class PolicyTests
{
    private static readonly ManagementState Home = new(false, false, [], ["Local Group Policy"]);
    private static readonly ManagementState Intune = new(false, true, ["Microsoft Intune (MS DM Server)"], []);

    private static PolicyEntry P(string area, string name, string value, string scope = "machine", string source = "policy") => new(scope, source, area, name, value);

    private static PolicyReport Build(ManagementState management, string? find = null, params PolicyEntry[] entries) =>
        PolicyCollector.Build([.. entries], management, find, []);

    [Fact]
    public void WindowsOwnDefaultsDontCount()
    {
        var report = Build(Home, null,
            P(@"Microsoft\TPM", "OSManagedAuthLevel", "5"),
            P(@"Microsoft\Windows\Appx", "MdmHosts", "^(?:...)$"),
            P(@"Microsoft\Windows NT\Printers\DriverRanking", "UseWindowsReadyPrintDriverRanking", "1"),
            P(@"Microsoft\SystemCertificates\Root\Certificates\ABC", "Blob", "(512 bytes)"),
            // The rest of what a clean Windows 11 writes there (from the clean-PC run).
            P(@"Microsoft\Windows\CurrentVersion\Internet Settings", "CallLegacyWCMPolicies", "0"),
            P(@"Microsoft\Windows\EnhancedStorageDevices", "TCGSecurityActivationDisabled", "0"),
            P(@"Microsoft\Windows\Network Connections", "NC_PersonalFirewallConfig", "0"),
            P(@"Microsoft\Windows\NetworkConnectivityStatusIndicator", "(default)", ""),
            P(@"Microsoft\Windows\safer\codeidentifiers", "authenticodeenabled", "0"),
            P(@"Microsoft\Windows\WcmSvc\Local", "WCMPresent", "1"),
            P(@"Microsoft\Windows\WorkplaceJoin", "(default)", ""),
            P(@"Microsoft\Windows NT\Terminal Services\Client", "fEnableUsbBlockDeviceBySetupClass", "1"),
            P(@"Microsoft\Windows NT\Terminal Services\Client", "fEnableUsbNoAckIsochWriteToDevice", "80"),
            P(@"Microsoft\Windows NT\Terminal Services\Client", "fEnableUsbSelectDeviceByInterface", "1"),
            P(@"Microsoft\Windows NT\Terminal Services\Client\UsbBlockDeviceBySetupClasses", "1000", "{3376f4ce-ff8d-40a2-a80f-bb4359d1415c}"),
            P(@"Microsoft\Windows NT\Terminal Services\Client\UsbSelectDeviceByInterfaces", "1000", "{6bdd1fc6-810f-11d0-bec7-08002be2092f}"),
            P(@"Microsoft\Windows NT\Windows File Protection", "KnownDllList", "nlhtml.dll"));

        Assert.Equal(0, report.PolicyCount);
        Assert.Empty(report.Findings); // no "managed by your organization" on a PC with only defaults
    }

    [Fact]
    public void AWindowsDefaultChangedByAToolStillCounts()
    {
        var report = Build(Home, null,
            P(@"Microsoft\Windows\EnhancedStorageDevices", "TCGSecurityActivationDisabled", "1"),
            P(@"Microsoft\Windows\safer\codeidentifiers", "authenticodeenabled", "1"),
            P(@"Microsoft\Windows NT\Terminal Services\Client", "fEnableUsbNoAckIsochWriteToDevice", "0"),
            P(@"Microsoft\Windows\WorkplaceJoin", "BlockAADWorkplaceJoin", "1"),
            // Only an empty unnamed value isn't a policy: an empty named one, or a key's unnamed value with data, is.
            P(@"Microsoft\Windows\Example", "Setting", ""),
            P(@"Microsoft\Windows\WorkplaceJoin", "(default)", "1"));

        Assert.Equal(6, report.PolicyCount);
    }

    [Fact]
    public void ExplainsALeftoverWsusServer()
    {
        var report = Build(Home, null,
            P(@"Microsoft\Windows\WindowsUpdate", "WUServer", "http://wsus.corp.example:8530"),
            P(@"Microsoft\Windows\WindowsUpdate\AU", "UseWUServer", "1"));

        Assert.Equal(2, report.Explained.Count);
        Assert.Contains(report.Explained, e => e.Meaning!.Contains("0x8024401C", StringComparison.Ordinal));
        Assert.Contains(report.Explained, e => e.Meaning!.Contains("wsus.corp.example", StringComparison.Ordinal));
    }

    [Fact]
    public void OnAnUnmanagedPcNamesProgramsNotAnOrganisation()
    {
        var finding = Build(Home, null, P(@"Microsoft\Windows\DataCollection", "AllowTelemetry", "0")).Findings[0];

        Assert.Contains("No organisation manages this PC", finding, StringComparison.Ordinal);
        Assert.Contains("1 policy is set", finding, StringComparison.Ordinal);
        Assert.Contains("Some settings are managed by your organization", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void OnAManagedPcSendsThePersonToIt()
    {
        var finding = Build(Intune, null, P("Update", "AllowAutoUpdate", "1", source: "MDM")).Findings[0];

        Assert.Contains("Intune", finding, StringComparison.Ordinal);
        Assert.Contains("Ask that organisation's IT", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void FlagsForceInstalledBrowserExtensions()
    {
        var report = Build(Home, null,
            P(@"Google\Chrome\ExtensionInstallForcelist", "1", "abcdefghijklmnopabcdefghijklmnop;https://clients2.google.com/service/update2/crx"),
            P(@"Google\Chrome", "HomepageLocation", "https://search.example"));

        Assert.Contains(report.Findings, f => f.Contains("Chrome has 2 policies", StringComparison.Ordinal) && f.Contains("force-installs 1 extension", StringComparison.Ordinal));
        Assert.Contains("adware", Assert.Single(report.Explained).Meaning!, StringComparison.Ordinal);
    }

    [Fact]
    public void ABlockedTaskManagerOnAHomePcIsAMalwareSign()
    {
        var report = Build(Home, null, P(@"CurrentVersion\Policies\System", "DisableTaskMgr", "1", scope: "user"));

        Assert.Contains(report.Findings, f => f.Contains("malware sign", StringComparison.Ordinal));
    }

    [Fact]
    public void ARegistryEditorBlockedWithTwoIsAMalwareSign()
    {
        var report = Build(Home, null, P(@"CurrentVersion\Policies\System", "DisableRegistryTools", "2", scope: "user"));

        Assert.Contains(report.Findings, f => f.Contains("malware sign", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAllowedTaskManagerIsNoMalwareSign()
    {
        var report = Build(Home, null, P(@"CurrentVersion\Policies\System", "DisableTaskMgr", "0", scope: "user"));

        Assert.DoesNotContain(report.Findings, f => f.Contains("malware sign", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsAnAppPermissionForcedOff()
    {
        var entry = Assert.Single(Build(Home, null, P(@"Microsoft\Windows\AppPrivacy", "LetAppsAccessCamera", "2")).Explained);
        Assert.Contains("forced off", entry.Meaning!, StringComparison.Ordinal);
    }

    [Fact]
    public void FindNarrowsTheListButNotTheCount()
    {
        var report = Build(Home, "update",
            P(@"Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", "1"),
            P(@"Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", "1"));

        Assert.Equal(2, report.PolicyCount);
        Assert.Equal("NoAutoUpdate", Assert.Single(report.Policies).Name);
        Assert.Equal(1, report.Areas[@"Microsoft\Windows\WindowsUpdate"]);
    }
}
