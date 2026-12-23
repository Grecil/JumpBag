using JumpBag.Core.Insight;
using JumpBag.Engine.Checkpoints;

namespace JumpBag.Core.Tests;

/// <summary>
/// What an update leaves behind isn't a change someone made. Every case here showed up in a diff against checkpoints
/// that were two and three weeks old, on a PC in use that had installed a Windows update, a Defender platform, drivers
/// and app updates since. Rollback offered to put all of it back.
/// </summary>
public class CheckpointUpdatesTests
{
    private const string Set = @"HKLM\SYSTEM\CurrentControlSet";
    private const string Gone = "{631e4074-07f0-423c-8259-b0e25fec929f}";
    private const string New = "{c9e183a3-a37b-4b90-8eb2-8de3487ab48a}";
    private const string Kept = "{10151833-1c7a-4191-af78-c19c0ad86948}";

    private static Dictionary<string, RegValue> Values(params (string Name, RegValue Value)[] items) =>
        items.ToDictionary(i => i.Name, i => i.Value, StringComparer.OrdinalIgnoreCase);

    private static RegValue Str(string text) => new("String", text);
    private static RegValue DWord(int value) => new("DWord", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static RegValue Multi(params string[] items) => new("MultiString", string.Join('\0', items));

    private static RegistrySnapshot Snap(params (string Key, Dictionary<string, RegValue> Values)[] entries) => new()
    {
        Roots = ["HKLM", "HKCU"],
        Keys = entries.ToDictionary(e => e.Key, e => e.Values, StringComparer.OrdinalIgnoreCase),
    };

    /// <summary>Every file is there, except those named.</summary>
    private static RegistryEnvironment Files(params string[] missing) => new(
        path => !missing.Any(m => path.Contains(m, StringComparison.OrdinalIgnoreCase)), @"C:\Windows", _ => null);

    private static List<Change> Compare(RegistrySnapshot old, RegistrySnapshot now, params string[] missing) =>
        RegistryArea.Compare(old, now, new CheckpointInfo(), Files(missing));

    private static List<Change> CompareOnBuild(string then, string? current, RegistrySnapshot old, RegistrySnapshot now) =>
        RegistryArea.Compare(old, now, new CheckpointInfo { WindowsBuild = then }, Files(), current);

    private static List<Change> Compare(string key, string name, RegValue old, RegValue now, params string[] missing) =>
        Compare(Snap((key, Values((name, old)))), Snap((key, Values((name, now)))), missing);

    // ---- what Windows keeps for itself ----------------------------------------------------------------------

    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\ProductOptions", "ProductPolicy")] // the licence: never to be written back
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager", "SystemUpdateOnBoot")] // an update waits for the restart
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", "Any")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\DeploymentCallbackInfo\{x}\{y}", "Any")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Mitigations", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Definitions\1", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Staged\10.0.26300.10075", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\FeatureInventory\101", "Data")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\LastKnownGood", "LKGConfiguration")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Overrides\0\1011722382", "EnabledState")] // come with Windows
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Overrides\15\1002834574", "EnabledState")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\AppID\CertStore\1519bb93", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\AppID\CertChainStore\1519bb93", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\CI\Aggregation", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\CI\Protected", "RevocationListLastLCUCreationTime")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\IntegrityServices", "WBCL")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\BGFX", "FadeTotal")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Notifications", "4183182BA3BC8875")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Security", "c4a0a2bc-c743-5810-8ad4-2655a8ca2744")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Autologger\Diagtrack-Listener", "FileCounter")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Cryptography\Ngc\AIKCertEnroll", "ErrorCount")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\CrashControl\FullLiveKernelReports", "LastFullLiveReport")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\CrashControl\FullLiveKernelReports\UcmUcsiCx.sys", "LastFullLiveReport")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control", "LastBootShutdown")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Lsa", "LsaPid")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\MUI\StringCacheSettings", "StringCacheGeneration")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Print\Printers\OneNote (Desktop)", "ChangeID")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Print\Printers\OneNote (Desktop)", "QueueInstanceId")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Print\Printers\OneNote (Desktop)\PrinterDriverData", "V4_Config_ChangeID")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Print\Environments\Windows x64\Drivers\Version-4\Microsoft IPP Class Driver", "InfPath")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\Servicing", "RefireLastUBR")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\AppCompatCache", "AppCompatCache")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Configuration Manager\Defrag", "LastRun")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive", "UuidSequenceNumber")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "BaseTime")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server", "InstanceID")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Windows", "CSDBuildNumber")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Winresume", "ResumeContext")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}", "LastDeleteDate")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e96c-e325-11ce-bfc1-08002be10318}\0003\SSTInfo", "_LogCount")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\pci", "Owners")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\KslD", "Version")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\TPM", "OsBootCount")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\TPM\WMI\PcrInfo\0000000432-0000000000", "Any")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\TPM\WMI", "AIKEnrollmentErrorCode")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\mssmbios\Data", "RegistersData")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\EventLog\State", "6005BT")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\ACPI\Parameters\WakeUp", "FixedEventStatus")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\srvnet\Parameters", "MajorSequence")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "Guid")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\NlaSvc\Parameters\Cache", "OpportunisticInternetGatewaysV4")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\NetBIOS\Parameters", "MaxLana")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\W32Time\TimeProviders\NtpClient", "SpecialPollTimeRemaining")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", "HNS Container Networking - DNS (UDP-In) - C08CB7B8 - 0")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\DsRoot\4.18.26110.10", "Ready")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Features\EcsConfigs", "MpDisableEngineControlledResolveVid")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Features\SCC\Notification", "SCCLastImportTime")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\UX Configuration", "SsoLastScheduled")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Miscellaneous Configuration", "DeltaUpdateFailure")] // how its last update went
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Search\Tracing\EventThrottleState", "000003eb")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Search\PluginResourceData\{1E589E9D}", "CpuCycles")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Search", "CurrentVersion")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\Dwm", "DwmInitSessionActivityId_00000001")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "ShutdownFlags")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\VolatileUserMgrKey\1", "contextLuid")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows", "Win32kLastWriteTime")]
    [InlineData(@"HKCU\Control Panel\NotifyIconSettings", "UIOrderList")]
    [InlineData(@"HKCU\Control Panel\NotifyIconSettings\17762287947274798357", "ExecutablePath")]
    [InlineData(@"HKCU\Software\Classes\AppUserModelId\NotifyIconGeneratedAumid_13616568005933644865", "Any")]
    [InlineData(@"HKCU\Software\Classes\NotificationData", "0D83063EA3B8FCF5")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\AccountsService", "State")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\ApplicationAssociationToasts", "VSCode.txt_.txt")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Census", "RunCounter")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\CloudDirect\Notifications\afs", "LastUpdated")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer", "LogonCount")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\LogonStats", "LastLogonBuildRevision")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Mru", "GetFederationProviderUrl_LastSyncTime")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Substrate", "_LastUpdateTime")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\GamingConfiguration", "CurrentSessionId")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings", "QuietHoursTelemetryLastRun")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Search", "WebView2Version")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Security and Maintenance\Providers\EventLog\{x}", "LastKnownState")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\UnifiedConsent\DEFAULTACCOUNT\WINDOWSACCOUNTSYNCCONSENT", "lastModified")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\Shell\Copilot", "CopilotLogonTelemetryTime")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\VMSVSF\Parameters\NdisAdapters\{94bd6a2a-2c81-4c1a-b292-c95608b01c6e}", "Any")] // Hyper-V's own list
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\NetBIOS\Linkage", "LanaMap")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\ACPI\Parameters", "BatteryFeaturesGranted")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\PlutonQcService", "Description")] // a text an update words anew
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\IntcOED\Parameters", @"Libs\dsp_lib_dolby_release.bin")] // a value's name can hold a backslash
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0002", "LTROBFF")] // written as the PC wakes
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}\Descriptions", "Hyper-V Virtual Switch Extension Adapter")]
    [InlineData(@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\TileDataModel\Migration", "DBDeleted")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\CrossDeviceResume\Configuration", "PauseFeatureExpiryDate")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\RunNotification", "StartupTNotiJumpBagTray")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers\Handlers\dsd9eksajf9re3669zh5z2jykhws2jy42gypaqjh1qe66nyek1hg!desktopappxdevice!wpd\imagesource", "Any")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers\EventHandlers\WPD\ImageSource", @"dsd9eksajf9re3669zh5z2jykhws2jy42gypaqjh1qe66nyek1hg!desktopappxdevice!wpd\imagesource")]
    public void WhatWindowsWritesForItselfIsNoise(string key, string value) =>
        Assert.True(RegistryArea.IsNoise(key) || RegistryArea.IsNoiseValue(key, value));

    [Theory]
    [InlineData(@"HKCU\Control Panel\NotifyIconSettings\17762287947274798357", "IsPromoted")] // an icon someone chose to show
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\CrashControl\FullLiveKernelReports", "FullLiveReportsMax")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\CrashControl", "CrashDumpEnabled")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FeatureManagement\Overrides\8\1011722382", "EnabledState")] // where tools write
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Configuration Manager", "EnablePeriodicBackup")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "EnablePrefetcher")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "FeatureSettingsOverride")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Lsa", "RunAsPPL")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Print\Printers\OneNote (Desktop)", "Port")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\WMI\Autologger\Diagtrack-Listener", "Start")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "SMB1")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\KslD", "Start")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\KslD", "AllowedProcessName")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\StandardProfile", "EnableFirewall")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Features", "TamperProtection")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Search", "SetupCompletedSuccessfullyX")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "Shell")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "AutoAdminLogon")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings", "NOC_GLOBAL_SETTING_TOASTS_ENABLED")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LaunchTo")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\PlutonQcService", "DisplayName")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\PlutonQcService\Parameters", "Description")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\IntcOED\Parameters", "IdleTimeout")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0002", "*WakeOnMagicPacket")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\CrossDeviceResume\Configuration", "IsResumeAllowed")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers", "DisableAutoplay")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers\EventHandlers\PlayDVDMovieOnArrival", "VLCPlayDVDMovieOnArrival")]
    public void SettingsNextToThemStay(string key, string value)
    {
        Assert.False(RegistryArea.IsNoise(key));
        Assert.False(RegistryArea.IsNoiseValue(key, value));
    }

    [Fact]
    public void AFeatureWindowsRollsOutIsLeftOutButOneSomebodySwitchedShows()
    {
        const string rolledOut = Set + @"\Control\FeatureManagement\Overrides\4\1192979086";
        const string byHand = Set + @"\Control\FeatureManagement\Overrides\4\586118283";
        const string updated = Set + @"\Control\FeatureManagement\Overrides\4\166336655";
        const string edited = Set + @"\Control\FeatureManagement\Overrides\4\1255272590";
        var flight = Str("FX:13E4A6D0");
        var changes = Compare(
            Snap((updated, Values(("EnabledState", DWord(0)), ("FlightId", Str("FX:03E4A6D0")))), (edited, Values(("EnabledState", DWord(0)), ("FlightId", flight)))),
            Snap((updated, Values(("EnabledState", DWord(2)), ("FlightId", flight))), (edited, Values(("EnabledState", DWord(2)), ("FlightId", flight))),
                (rolledOut, Values(("EnabledState", DWord(2)), ("FlightId", flight))), (byHand, Values(("EnabledState", DWord(2))))));

        Assert.Equal([byHand, edited + @"\EnabledState"], changes.Select(c => c.Item).Order(StringComparer.Ordinal).Reverse().ToList());
    }

    [Fact]
    public void AFeatureTableThatCameWithANewBuildIsNotAChange()
    {
        const string shipped = Set + @"\Control\FeatureManagement\Overrides\9\1014333582";
        const string renewed = Set + @"\Control\FeatureManagement\Overrides\1\1062737038";
        const string byTool = Set + @"\Control\FeatureManagement\Overrides\9\586118283";
        static Dictionary<string, RegValue> FromWindows(int state) => Values(("EnabledState", DWord(state)), ("EnabledStateOptions", DWord(0)));
        var old = Snap((shipped, FromWindows(2)), (renewed, FromWindows(1)));
        var now = Snap((renewed, FromWindows(2)), (byTool, Values(("EnabledState", DWord(2)), ("EnabledStateOptions", DWord(1)), ("Variant", DWord(0)), ("VariantPayload", DWord(0)))));

        Assert.Equal(byTool, Assert.Single(Compare(old, now)).Item); // an older checkpoint, which doesn't name its build
        Assert.Equal(byTool, Assert.Single(CompareOnBuild("26300.9974", "26300.10075", old, now)).Item);

        // On the same build Windows didn't do it.
        Assert.Equal(3, CompareOnBuild("26300.10075", "26300.10075", old, now).Count);
        Assert.Equal(3, CompareOnBuild("26300.10075", null, old, now).Count); // nothing says that it changed
    }

    [Fact]
    public void TamperProtectionIsLeftToWindowsSecurity()
    {
        var change = Assert.Single(Compare(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Features", "TamperProtection", DWord(5), DWord(4)));
        Assert.Contains("Windows Security", change.CantPutBack, StringComparison.Ordinal);
    }

    [Fact]
    public void RollbackNeverWritesToDefendersOwnKey()
    {
        const string spynet = @"HKLM\SOFTWARE\Microsoft\Windows Defender\Spynet";
        Assert.NotNull(Assert.Single(Compare(spynet, "SubmitSamplesConsent", DWord(1), DWord(2))).CantPutBack);
        Assert.NotNull(Assert.Single(Compare(Snap((spynet, Values(("SubmitSamplesConsent", DWord(1))))), Snap())).CantPutBack);
        Assert.Null(Assert.Single(Compare(@"HKLM\SOFTWARE\Policies\Microsoft\Windows Defender\Spynet", "SubmitSamplesConsent", DWord(1), DWord(2))).CantPutBack);
    }

    [Fact]
    public void WindowsStartsItsInstallerByItselfWhileAnUpdateWaits()
    {
        const string installer = Set + @"\Services\TrustedInstaller";
        Assert.Empty(Compare(installer, "Start", DWord(3), DWord(2)));
        Assert.Empty(Compare(installer, "Start", DWord(2), DWord(3)));
        Assert.Null(Assert.Single(Compare(installer, "Start", DWord(3), DWord(4))).CantPutBack); // turned off by someone
    }

    // ---- Defender -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\WinDefend", "ImagePath", @"""C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26100.4-0\MsMpEng.exe""", @"""C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26110.10-0\MsMpEng.exe""")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\WdNisSvc", "ImagePath", @"""%ProgramData%\Microsoft\Windows Defender\Platform\4.18.26100.4-0\NisSrv.exe""", @"""%ProgramData%\Microsoft\Windows Defender\Platform\4.18.26110.10-0\NisSrv.exe""")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\MDCoreSvc", "Description", @"@C:\Program Files\Windows Defender\MpAsDesc.dll,-244", @"@C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26110.10-0\MpAsDesc.dll,-244")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\MDCoreSvc", "DisplayName", @"@%ProgramFiles%\Windows Defender\MpAsDesc.dll,-245", @"@C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26110.10-0\MpAsDesc.dll,-245")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender", "InstallLocation", @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26100.4-0\", @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26110.10-0\")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Contoso", "AllowedProcessName", @"\Device\HarddiskVolume3\ProgramData\Microsoft\Windows Defender\Platform\4.18.26100.4-0\MsMpEng.exe", @"\Device\HarddiskVolume3\ProgramData\Microsoft\Windows Defender\Platform\4.18.26110.10-0\MsMpEng.exe")]
    public void DefendersNewPlatformIsNotAChange(string key, string name, string old, string now) =>
        Assert.Empty(Compare(key, name, Str(old), Str(now)));

    [Theory]
    [InlineData(@"""C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26110.10-0\Evil.exe""")]
    [InlineData(@"""C:\Temp\Windows Defender\MsMpEng.exe""")]
    [InlineData(@"""Z:\Program Files\Windows Defender\MsMpEng.exe""")]
    [InlineData(@"""Z:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26110.10-0\MsMpEng.exe""")]
    [InlineData(@"""C:\Program Files\Windows Defender Extra\MsMpEng.exe""")]
    public void DefendersServicePointedElsewhereIsAChange(string now) =>
        Assert.Single(Compare(Set + @"\Services\WinDefend", "ImagePath", Str(@"""C:\ProgramData\Microsoft\Windows Defender\Platform\4.18.26100.4-0\MsMpEng.exe"""), Str(now)));

    // ---- apps and drivers -----------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\MicrosoftEdgeElevationService", "ImagePath", @"""C:\Program Files (x86)\Microsoft\Edge\Application\158.0.4370.61\elevation_service.exe""", @"""C:\Program Files (x86)\Microsoft\Edge\Application\159.0.4402.55\elevation_service.exe""")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\I3CHost", "ImagePath", @"\SystemRoot\System32\DriverStore\FileRepository\i3chost.inf_amd64_3eae467ebbdeb011\i3chost.sys", @"\SystemRoot\System32\DriverStore\FileRepository\i3chost.inf_amd64_21fd6519d2dcb41d\i3chost.sys")]
    [InlineData(@"HKCU\Software\Classes\Discord\DefaultIcon", "", @"""C:\Users\A\AppData\Local\Discord\app-1.0.9271\Discord.exe"",-1", @"""C:\Users\A\AppData\Local\Discord\app-1.0.9273\Discord.exe"",-1")]
    [InlineData(@"HKCU\Software\Classes\VSCode.xml\DefaultIcon", "", @"C:\Users\A\AppData\Local\Programs\Microsoft VS Code\69047191fc\resources\app\resources\win32\xml.ico", @"C:\Users\A\AppData\Local\Programs\Microsoft VS Code\661626d0e7\resources\app\resources\win32\xml.ico")]
    public void AnotherVersionOfTheSameFileIsLeftAloneEvenWhileTheOldOneIsThere(string key, string name, string old, string now) =>
        Assert.Contains("another version", Assert.Single(Compare(key, name, Str(old), Str(now))).CantPutBack);

    [Theory]
    [InlineData(@"C:\Python\3.11\python.exe", @"C:\Python\3.12\python.exe")] // two versions side by side: someone's choice
    [InlineData(@"\\10.0.0.1\tools\svc.exe", @"\\192.168.1.5\tools\svc.exe")] // another computer, not another version
    [InlineData(@"""\\10.0.0.1\tools\svc.exe""", @"""\\192.168.1.5\tools\svc.exe""")]
    [InlineData(@"C:\dir;\\10.0.0.1\tools\svc.exe", @"C:\dir;\\192.168.1.5\tools\svc.exe")]
    public void AChoiceThatLooksLikeAVersionIsPutBack(string old, string now) =>
        Assert.Null(Assert.Single(Compare(@"HKCU\Software\Classes\Contoso\DefaultIcon", "", Str(old), Str(now))).CantPutBack);

    [Fact]
    public void TheSameVersionedPathIsPutBackWhenTheNewFileIsMissingOrIsAnotherFile()
    {
        const string key = Set + @"\Services\Contoso";
        Assert.Null(Assert.Single(Compare(key, "ImagePath", Str(@"C:\Contoso\1.0.1\a.exe"), Str(@"C:\Contoso\1.0.2\a.exe"), "1.0.2")).CantPutBack);
        Assert.Null(Assert.Single(Compare(key, "ImagePath", Str(@"C:\Contoso\1.0.1\a.exe"), Str(@"C:\Contoso\1.0.2\b.exe"))).CantPutBack);
    }

    [Fact]
    public void ADriversOwnFactsAreNeverPutBack()
    {
        const string device = Set + @"\Control\Class\{4d36e97d-e325-11ce-bfc1-08002be10318}\0006";
        const string windowsOwn = Set + @"\Control\Class\{4d36e96b-e325-11ce-bfc1-08002be10318}\0000";
        const string reinstalled = Set + @"\Control\Class\{4d36e96b-e325-11ce-bfc1-08002be10318}\0001";
        Dictionary<string, RegValue> Driver(string version, string inf, string provider, int setting) =>
            Values(("DriverVersion", Str(version)), ("DriverDate", Str("date of " + version)), ("InfPath", Str(inf)), ("ProviderName", Str(provider)), ("Tweak", DWord(setting)));

        var changes = Compare(
            Snap((device, Driver("26.9.0.9", "oem52.inf", "Contoso", 0)), (windowsOwn, Driver("10.0.26100.9818", "keyboard.inf", "Microsoft", 0)), (reinstalled, Driver("2.0", "oem7.inf", "Contoso", 0))),
            Snap((device, Driver("26.10.0.1", "oem120.inf", "Contoso", 1)), (windowsOwn, Driver("10.0.26100.10068", "keyboard.inf", "Microsoft", 1)), (reinstalled, Driver("2.0", "oem8.inf", "Contoso", 1))));

        // The updated driver: its version shows once, and the settings it came with stay with it.
        Assert.Contains("driver was updated", changes.Single(c => c.Item == device + @"\DriverVersion").CantPutBack);
        Assert.Contains("driver was updated", changes.Single(c => c.Item == device + @"\Tweak").CantPutBack);
        // Windows' own drivers get a new version with every Windows update: only the setting shows, and can go back.
        Assert.Null(changes.Single(c => c.Item == windowsOwn + @"\Tweak").CantPutBack);
        Assert.Null(changes.Single(c => c.Item == reinstalled + @"\Tweak").CantPutBack);
        Assert.Equal(4, changes.Count);
    }

    [Fact]
    public void ARemovedDeviceIsNotPutBack()
    {
        const string device = Set + @"\Control\Class\{4d36e96c-e325-11ce-bfc1-08002be10318}\0009";
        Assert.Contains("a device removed since", Assert.Single(Compare(Snap((device, Values(("DriverDesc", Str("Headset"))))), Snap())).CantPutBack);
    }

    [Fact]
    public void AFirewallRuleAnAppMadeAgainForItsNewVersionIsNotAChange()
    {
        const string rules = Set + @"\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        static RegValue Rule(string app, string action = "Allow") => Str($"v2.33|Action={action}|Active=TRUE|Dir=In|Protocol=17|LPort=5353|App={app}|Name=Contoso|");
        var changes = Compare(
            Snap((rules, Values(
                ("{1}", Rule(@"C:\Program Files\Chrome\chrome.exe")),
                ("{2}", Rule(@"C:\Program Files\WindowsApps\Claude_18.35363.2.0_x64__pzs8sxrjxfjjc\app\Claude.exe")),
                ("{3}", Rule(@"C:\Contoso\a.exe")),
                ("{4}", Rule(@"C:\Contoso\twice.exe"))))),
            Snap((rules, Values(
                ("{5}", Rule(@"C:\Program Files\Chrome\chrome.exe")),
                ("{6}", Rule(@"C:\Program Files\WindowsApps\Claude_19.39161.4.0_x64__pzs8sxrjxfjjc\app\Claude.exe")),
                ("{7}", Rule(@"C:\Contoso\a.exe", "Block")),
                ("{8}", Rule(@"C:\Contoso\twice.exe")),
                ("{9}", Rule(@"C:\Contoso\twice.exe"))))));

        Assert.Equal(["added {7}", "added {9}", "removed {3}"], changes.Select(c => $"{c.What} {c.Item[c.Item.IndexOf('{')..].TrimEnd(')')}").Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void TheRulesThatProtectDefenderComeBackForEachPlatformAndOthersStillShow()
    {
        const string rules = Set + @"\Services\SharedAccess\Parameters\FirewallPolicy\RestrictedServices\Configurable\System";
        static RegValue Rule(string app) => Str($"v2.33|Action=Block|Active=TRUE|Dir=Out|App={app}|Name=Contoso|");
        var changes = Compare(
            Snap((rules, Values(("87e89ac8", Rule(@"%ProgramData%\Microsoft\Windows Defender\Platform\4.18.26100.4-0\MsMpEng.exe"))))),
            Snap((rules, Values(("1a91e112", Rule(@"%ProgramData%\Microsoft\Windows Defender\Platform\4.18.26110.10-0\MsMpEng.exe")), ("added", Rule(@"C:\Contoso\a.exe"))))));

        Assert.EndsWith("added", Assert.Single(changes).Item, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SOAP:https://wdcp.microsoft.com/WdCpSrvc.asmx\0REST:https://wdcpalt.microsoft.com/wdcp.svc/submitReport", 0)]
    [InlineData("0", 1)] // turned off by a script
    [InlineData("SOAP:https://wdcp.microsoft.com.example.org/WdCpSrvc.asmx", 1)]
    [InlineData("SOAP:https://wdcp.microsoft.com/a;https://example.org/b", 1)]
    public void DefendersOwnListOfCloudAddressesIsNotAChange(string now, int changes) =>
        Assert.Equal(changes, Compare(@"HKLM\SOFTWARE\Microsoft\Windows Defender\Spynet", "SpyNetReportingLocation",
            new RegValue("MultiString", "SOAP:https://wdcp.microsoft.com/WdCpSrvc.asmx\0BOND:https://wdcp.microsoft.com/wdcp.svc/bond/submitreport"), new RegValue("MultiString", now)).Count);

    // ---- network adapters -----------------------------------------------------------------------------------

    [Fact]
    public void ANetworkAdapterThatCameOrWentIsNotAChange()
    {
        const string tcpip = Set + @"\Services\Tcpip\Parameters\Interfaces\";
        const string network = Set + @"\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}\";
        const string bound = Set + @"\Services\Tcpip\Linkage";
        const string reordered = Set + @"\Services\NetBT\Linkage";
        const string unbound = Set + @"\Services\LanmanServer\Linkage";
        static (string, Dictionary<string, RegValue>) Key(string key, params (string, RegValue)[] values) => (key, Values(values));
        static RegValue Devices(params string[] adapters) => Multi(adapters.Select(a => $@"\Device\{a.ToUpperInvariant()}").ToArray());

        var changes = Compare(
            Snap(Key(tcpip + Kept, ("TcpAckFrequency", DWord(1))), Key(tcpip + Gone, ("EnableDHCP", DWord(1))), Key(network + Gone, ("Any", DWord(1))), Key(Set + @"\Services\NetBT\Parameters\Interfaces\Tcpip_" + Gone, ("Any", DWord(1))),
                Key(bound, ("Bind", Devices(Kept, Gone))), Key(reordered, ("Bind", Devices(Kept, Gone, "other"))), Key(unbound, ("Bind", Devices(Kept, Gone)))),
            Snap(Key(tcpip + Kept, ("TcpAckFrequency", DWord(2))), Key(tcpip + New, ("EnableDHCP", DWord(1))), Key(network + New, ("Any", DWord(1))), Key(Set + @"\Services\NetBT\Parameters\Interfaces\Tcpip_" + New, ("Any", DWord(1))),
                Key(bound, ("Bind", Devices(Kept, New))), Key(reordered, ("Bind", Devices("other", New, Kept))), Key(unbound, ("Bind", Devices(New)))));

        // A setting on an adapter that stayed, and a binding someone turned off on it.
        Assert.Equal([tcpip + Kept + @"\TcpAckFrequency", unbound + @"\Bind"], changes.Select(c => c.Item).Order(StringComparer.Ordinal).Reverse().ToList());
    }

    [Fact]
    public void ADeviceReplacedByAnotherAdapterKeepsItsOwnSettings()
    {
        const string device = Set + @"\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}\0014";
        Assert.Empty(Compare(
            Snap((device, Values(("NetCfgInstanceId", Str(Gone)), ("Speed", DWord(1)))), (device + @"\Linkage", Values(("Export", Multi(Gone))))),
            Snap((device, Values(("NetCfgInstanceId", Str(New)), ("Speed", DWord(2)))), (device + @"\Linkage", Values(("Export", Multi(New)))), (device + @"\Extra", Values(("A", DWord(1)))))));

        // Without an adapter on both sides nothing was replaced: someone changed the values.
        Assert.Equal(2, Compare(
            Snap((device, Values(("NetCfgInstanceId", Str(Kept)), ("Speed", DWord(1))))),
            Snap((device, Values(("Speed", DWord(2)))))).Count);
    }

    // ---- proxy and hibernation ------------------------------------------------------------------------------

    private const string Connections = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections";

    /// <summary>The proxy blob: a version, a change counter, the flags, then the server, bypass list and setup script.</summary>
    private static RegValue ProxyBlob(int counter, int flags)
    {
        var bytes = new byte[24];
        BitConverter.GetBytes(0x46).CopyTo(bytes, 0);
        BitConverter.GetBytes(counter).CopyTo(bytes, 4);
        BitConverter.GetBytes(flags).CopyTo(bytes, 8);
        return new RegValue("Binary", Convert.ToBase64String(bytes));
    }

    [Fact]
    public void AProxyBlobDiffersOnlyInItsSettings()
    {
        Assert.False(RegistryArea.IsLeftOut(Connections));
        Assert.Empty(Compare(Connections, "DefaultConnectionSettings", ProxyBlob(5, 0x01), ProxyBlob(9, 0x01)));
        Assert.Single(Compare(Connections, "DefaultConnectionSettings", ProxyBlob(5, 0x03), ProxyBlob(5, 0x01)));
    }

    [Fact]
    public void AShortProxyBlobDoesNotThrow() =>
        Assert.Single(Compare(Connections, "DefaultConnectionSettings", new RegValue("Binary", Convert.ToBase64String([1, 2, 3])), ProxyBlob(5, 0x01)));

    /// <summary>beta.1 to beta.3 left this key out, so their checkpoints lack it: deleting it as added would wipe every proxy setting.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Internet Settings itself counts as added then, and holds the key
    public void RollbackLeavesTheProxySettingsAnOldCheckpointDoesntHold(bool parentSaved)
    {
        const string settings = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        var parent = (settings, Values(("ProxyEnable", DWord(0))));
        var old = parentSaved ? Snap((@"HKCU\Software\Microsoft\Windows\CurrentVersion", Values()), parent) : Snap((@"HKCU\Software\Microsoft\Windows\CurrentVersion", Values()));

        var change = Assert.Single(Compare(old, Snap((@"HKCU\Software\Microsoft\Windows\CurrentVersion", Values()), parent, (Connections, Values(("DefaultConnectionSettings", ProxyBlob(5, 0x03)))))));

        Assert.Equal(parentSaved ? Connections : settings, change.Item);
        Assert.Contains("doesn't hold the proxy settings", change.CantPutBack, StringComparison.Ordinal);
    }

    [Fact]
    public void HibernationAddedSinceTheCheckpointComesBackOn()
    {
        const string power = Set + @"\Control\Power";
        var added = new RegChange(RegChangeKind.AddedValue, power, "HibernateEnabled", null, DWord(0));
        Assert.True(RegistryArea.HibernationTurnsOn(added, Snap((power, Values(("CsEnabled", DWord(0)))))));
        Assert.False(RegistryArea.HibernationTurnsOn(added, Snap((power, Values(("HibernateEnabledDefault", DWord(0)))))));
    }

    // ---- tasks ----------------------------------------------------------------------------------------------

    private static string Xml(string command, string version = "1", string start = "2026-12-03T20:34:28") =>
        $"<Task><RegistrationInfo><Version>{version}</Version></RegistrationInfo><Triggers><StartBoundary>{start}</StartBoundary></Triggers><Actions><Exec><Command>{command}</Command></Exec></Actions></Task>";

    private static List<Change> CompareTasks(List<SavedTask> old, List<SavedTask> now, params string[] missing) =>
        TasksArea.Compare(old, now, path => !missing.Any(m => path.Contains(m, StringComparison.OrdinalIgnoreCase)));

    [Theory]
    [InlineData(@"C:\Vantage\5.1.2609.9\Action.exe", @"C:\Vantage\5.1.2611.12\Action.exe", "1", "1")] // the program moved to a new folder
    [InlineData(@"C:\Edge\Update.exe", @"C:\Edge\Update.exe", "1.3.323.19", "1.3.329.19")] // and registered the task again
    public void ATaskItsProgramUpdatedIsLeftAlone(string was, string isNow, string versionThen, string versionNow)
    {
        var change = Assert.Single(CompareTasks([new(@"\Vendor\Daily", true, Xml(was, versionThen))], [new(@"\Vendor\Daily", true, Xml(isNow, versionNow, "2026-12-19T20:19:45"))], "5.1.2609.9"));
        Assert.Contains("Rollback leaves", change.CantPutBack);
    }

    /// <summary>A new version number alone proves nothing: the task must still run the same program, the same way.</summary>
    [Theory]
    [InlineData(@"C:\Edge\Update.exe", @"C:\Temp\payload.exe")]
    [InlineData("powershell.exe", "powershell.exe</Command><Arguments>-File C:\\Temp\\a.ps1</Arguments><Command>powershell.exe")]
    public void ATaskPointedAtSomethingElseIsPutBackWhateverItsVersion(string was, string isNow) =>
        Assert.Null(Assert.Single(CompareTasks([new(@"\Vendor\Daily", true, Xml(was, "1.0"))], [new(@"\Vendor\Daily", true, Xml(isNow, "1.1"))])).CantPutBack);

    /// <summary>A task can call a COM class instead of a program. Another class is another action, not another version.</summary>
    [Fact]
    public void ATaskThatCallsAnotherClassIsPutBack()
    {
        static string Handler(string version, string id) => $"<Task><RegistrationInfo><Version>{version}</Version></RegistrationInfo><Actions><ComHandler><ClassId>{id}</ClassId></ComHandler></Actions></Task>";

        Assert.Null(Assert.Single(CompareTasks([new(@"\Vendor\A", true, Handler("1.0", Gone))], [new(@"\Vendor\A", true, Handler("2.0", New))])).CantPutBack);
        Assert.Equal(2, CompareTasks([new(@"\Vendor\Tool 1.0.0", true, Handler("1", Gone))], [new(@"\Vendor\Tool 2.0.0", true, Handler("1", New))]).Count);
        Assert.NotNull(Assert.Single(CompareTasks([new(@"\Vendor\A", true, Handler("1.0", Kept))], [new(@"\Vendor\A", true, Handler("2.0", Kept))])).CantPutBack);
    }

    [Fact]
    public void AProgramOnADriveThatIsntThereNowIsNotGone()
    {
        var free = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).First(c => !Directory.Exists($@"{c}:\"));
        Assert.Null(Assert.Single(TasksArea.Compare([new(@"\Vendor\A", true, Xml($@"{free}:\Tools\sync.exe"))], [])).CantPutBack);
        Assert.Contains(@"C:\Not there\run.cmd", Assert.Single(TasksArea.Compare([new(@"\Vendor\A", true, Xml(@"C:\Not there\run.cmd"))], [])).CantPutBack);
    }

    [Fact]
    public void ATaskWhoseCommandHoldsItsArgumentsIsThere() =>
        Assert.Null(Assert.Single(TasksArea.Compare([new(@"\Vendor\A", true, Xml(@"C:\App\foo.exe --flag"))], [], path => path == @"C:\App\foo.exe")).CantPutBack);

    [Fact]
    public void ATaskSomeoneTurnedOffGoesBackOnWithoutItsOldDefinition()
    {
        var change = Assert.Single(CompareTasks(
            [new(@"\Vendor\Daily", true, Xml(@"C:\Vantage\5.1.2609.9\Action.exe"))],
            [new(@"\Vendor\Daily", false, Xml(@"C:\Vantage\5.1.2611.12\Action.exe"))], "5.1.2609.9"));

        Assert.Null(change.CantPutBack);
        Assert.True(((TaskChange)change.Key!).OnlyOnOff);
    }

    [Fact]
    public void ADeletedTaskWhoseProgramIsGoneIsNotPutBack()
    {
        var changes = CompareTasks([new(@"\Vendor\A", true, Xml(@"""C:\Gone\a.exe""")), new(@"\Vendor\B", true, Xml(@"C:\There\b.exe")), new(@"\Vendor\C", true, Xml("powershell.exe"))], [], @"C:\Gone");

        Assert.Contains(@"C:\Gone\a.exe", changes.Single(c => c.Item == @"\Vendor\A").CantPutBack);
        Assert.Null(changes.Single(c => c.Item == @"\Vendor\B").CantPutBack);
        Assert.Null(changes.Single(c => c.Item == @"\Vendor\C").CantPutBack);
    }

    [Fact]
    public void ATaskNamedForItsVersionThatWasReplacedIsNotAChange()
    {
        var changes = CompareTasks(
            [new(@"\GoogleUpdater\GoogleUpdaterTaskSystem159.0.8140.0{002E7846-F958-4B8F-B420-4E2D02DBF18A}", true, Xml(@"""C:\Google\159.0.8140.0\updater.exe"""))],
            [new(@"\GoogleUpdater\GoogleUpdaterTaskSystem160.0.8193.0{CEA8F1E5-CEB2-413C-8A67-540FD7EEDC72}", true, Xml(@"""C:\Google\160.0.8193.0\updater.exe""")), new(@"\Other160.0.8193.0", true, Xml("a.exe"))],
            "159.0.8140.0");

        Assert.Equal(@"\Other160.0.8193.0", Assert.Single(changes).Item);
    }

    [Fact]
    public void OneReplacedTaskExplainsOnlyOneNewOne() =>
        Assert.Equal(@"\Vendor\App2.0.1", Assert.Single(CompareTasks(
            [new(@"\Vendor\App1.0.0", true, Xml(@"C:\Vendor\app.exe"))],
            [new(@"\Vendor\App2.0.0", true, Xml(@"C:\Vendor\app.exe")), new(@"\Vendor\App2.0.1", true, Xml(@"C:\Vendor\app.exe"))])).Item);

    [Theory]
    [InlineData(true, @"C:\Temp\miner.exe")] // another program under a name that looks like the next version
    [InlineData(false, @"C:\Vendor\app.exe")] // someone had it turned off, and the update turned it on
    public void ATaskNamedForItsVersionThatIsDifferentOtherwiseShows(bool wasOn, string command) =>
        Assert.Equal(2, CompareTasks([new(@"\Vendor\App1.0.0", wasOn, Xml(@"C:\Vendor\app.exe"))], [new(@"\Vendor\App2.0.0", true, Xml(command))]).Count);

    [Theory]
    [InlineData("26300.9974", "26300.10075", true)]
    [InlineData("26300.10075", "26300.10075", false)]
    [InlineData(null, "26300.10075", false)] // a checkpoint of an older JumpBag: not known
    public void ATaskThatAppearedAmongWindowsOwnWithANewBuildIsLeftThere(string? then, string current, bool left)
    {
        var info = new CheckpointInfo { Elevated = true, WindowsBuild = then };
        var old = new TaskSnapshot { Tasks = [new(@"\Mine", true, "<Task/>")] };
        var now = new TaskSnapshot { Tasks = [new(@"\Mine", true, "<Task/>"), new(@"\Microsoft\Windows\BitLocker\PIN", true, "<Task/>"), new(@"\Microsoft\Other", true, "<Task/>")] };

        var changes = TasksArea.Compare(info, old, now, elevated: true, [], current);

        Assert.Equal(2, changes.Count);
        Assert.Equal(left, changes.Single(c => c.Item == @"\Microsoft\Windows\BitLocker\PIN").CantPutBack is not null);
        Assert.Null(changes.Single(c => c.Item == @"\Microsoft\Other").CantPutBack);
    }

    // ---- the Windows build ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("26300.9974", "26300.10075", true)]
    [InlineData("26300.10075", "26300.10075", false)]
    [InlineData(null, "26300.10075", false)]
    [InlineData("26300.9974", null, false)]
    public void ADiffSaysThatWindowsWasUpdatedSince(string? then, string? now, bool said)
    {
        var note = TimeMachine.UpdatedSince(new CheckpointInfo { WindowsBuild = then }, now);
        Assert.Equal(said, note is not null);
        if (said)
        {
            Assert.Contains(then!, note, StringComparison.Ordinal);
            Assert.Contains(now!, note, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheBuildHoldsTheUpdateToo() => Assert.Matches(@"^[0-9]{5}\.[0-9]+$", SystemCollector.WindowsBuild());

    [Theory]
    [InlineData(@"\SoftLanding\S-1-5-21-1-2-3-1001\ActionCenterDeferralTask-{8226b111-e3d0-45b9-8a50-11c2d55862be}", true)]
    [InlineData(@"\Microsoft\Windows\UpdateOrchestrator\Schedule Work", true)]
    [InlineData(@"\Microsoft\Windows\UpdateOrchestrator\Schedule Wake To Work", true)]
    [InlineData(@"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan", false)]
    [InlineData(@"\SoftLanding\Evil", false)]
    public void TasksWindowsRunsForItselfAreNoise(string path, bool noise) => Assert.Equal(noise, TasksArea.IsNoise(path));
}
