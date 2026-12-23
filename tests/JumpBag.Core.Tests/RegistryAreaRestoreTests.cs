using System.Runtime.InteropServices;
using JumpBag.Engine.Checkpoints;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace JumpBag.Core.Tests;

/// <summary>
/// Safety rules of RegistryArea: missing service/driver files, filter lists and ordering, PendingFileRenameOperations,
/// RunOnce, per-user apps installed since, odd-sized numbers and unreadable values.
/// </summary>
public sealed class RegistryAreaRestoreTests : IDisposable
{
    private readonly string subkey = $@"Software\JumpBagTest-{Guid.NewGuid():N}";
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"jumpbag-reg-test-{Guid.NewGuid():N}");

    public RegistryAreaRestoreTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(subkey, throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string KeyPath => $@"HKCU\{subkey}";

    [Fact]
    public void AUsersPolicyKeyThatOnlyAdministratorsCanWriteNeedsThem()
    {
        // Windows lets the user only read HKCU\Software\Policies. Where a PC allows more, no administrator is needed.
        var key = $@"{KeyPath}\Policies\Contoso\App"; // not there yet: the key above it counts
        using (var policies = Registry.CurrentUser.CreateSubKey($@"{subkey}\Policies", writable: true))
        {
            Assert.False(RegistryArea.NeedsAdmin(key));

            var security = policies.GetAccessControl();
            var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            security.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(me, System.Security.AccessControl.RegistryRights.SetValue | System.Security.AccessControl.RegistryRights.CreateSubKey, System.Security.AccessControl.AccessControlType.Deny));
            policies.SetAccessControl(security);
        }

        Assert.True(RegistryArea.NeedsAdmin(key));
        Assert.True(RegistryArea.NeedsAdmin(@"HKLM\SOFTWARE\Contoso"));
        Assert.False(RegistryArea.NeedsAdmin(@"HKCU\Control Panel\Mouse"));
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegSetValueExW")]
    private static extern int RegSetValueEx(SafeRegistryHandle key, string? valueName, int reserved, uint type, byte[]? data, int dataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string? valueName, IntPtr reserved, out uint type, byte[]? data, ref int dataSize);

    private void WriteRaw(string name, uint type, byte[] data)
    {
        using var key = Registry.CurrentUser.CreateSubKey(subkey, writable: true);
        Assert.Equal(0, RegSetValueEx(key.Handle, name, 0, type, data.Length == 0 ? null : data, data.Length));
    }

    private (uint Type, byte[] Data) ReadRaw(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subkey, writable: false)!;
        var size = 0;
        Assert.Equal(0, RegQueryValueEx(key.Handle, name, IntPtr.Zero, out var type, null, ref size));
        if (size == 0)
            return (type, []);
        var buffer = new byte[size];
        Assert.Equal(0, RegQueryValueEx(key.Handle, name, IntPtr.Zero, out type, buffer, ref size));
        return (type, buffer[..size]);
    }

    private static Dictionary<string, RegValue> Values(params (string Name, RegValue Value)[] items) =>
        items.ToDictionary(i => i.Name, i => i.Value, StringComparer.OrdinalIgnoreCase);

    private static RegValue Str(string text) => new("String", text);
    private static RegValue Expand(string text) => new("ExpandString", text);
    private static RegValue DWord(int value) => new("DWord", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static RegValue Multi(params string[] items) => new("MultiString", string.Join('\0', items));

    private static RegistrySnapshot Snap(IReadOnlyList<string> roots, params (string Key, Dictionary<string, RegValue> Values)[] entries) => new()
    {
        Roots = roots.ToList(),
        Keys = entries.ToDictionary(e => e.Key, e => e.Values, StringComparer.OrdinalIgnoreCase),
    };

    private string CreateFile(string relativePath)
    {
        var full = Path.Combine(tempDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "stub");
        return full;
    }

    [Theory]
    [InlineData("OddDword5", 4u, new byte[] { 1, 2, 3, 4, 5 })]
    [InlineData("OddDword0", 4u, new byte[] { })]
    [InlineData("OddQword3", 11u, new byte[] { 7, 8, 9 })]
    [InlineData("NoneBytes", 0u, new byte[] { 10, 20 })]
    [InlineData("NoneEmpty", 0u, new byte[] { })]
    [InlineData("BigEndianDword", 5u, new byte[] { 0, 0, 0, 1 })]
    public void OddSizedNumbersNoneAndExoticTypesRoundTripRaw(string name, uint type, byte[] bytes)
    {
        WriteRaw(name, type, bytes);
        var snapshot = RegistryArea.Read([KeyPath]);

        var saved = snapshot.Keys[KeyPath][name];
        Assert.False(string.IsNullOrEmpty(RegistryArea.Show(saved)));

        using (var key = Registry.CurrentUser.OpenSubKey(subkey, writable: true)!)
            key.DeleteValue(name);

        using (var key = Registry.CurrentUser.OpenSubKey(subkey, writable: true)!)
            RegistryArea.SetValue(key, name, saved);

        var (actualType, actualBytes) = ReadRaw(name);
        Assert.Equal(type, actualType);
        Assert.Equal(bytes, actualBytes);
    }

    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations2")]
    [InlineData(@"HKLM\SYSTEM\ControlSet001\Control\Session Manager", "PendingFileRenameOperations")]
    public void PendingFileRenameOperationsAreLeftOutCompletely(string key, string value)
    {
        Assert.True(RegistryArea.IsNoiseValue(key, value));
        var old = Snap([key], (key, Values((value, Multi(@"C:\old", "")), ("BootExecute", Multi("autocheck autochk *")))));
        var now = Snap([key], (key, Values(("BootExecute", Multi("autocheck autochk *")))));

        RegistryArea.DropNoise(old);
        Assert.Empty(RegistryArea.Compare(old, now, new CheckpointInfo()));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce")]
    [InlineData(@"HKCU\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce\Setup")]
    public void RunOnceNeverPutsBackRemovedOrChangedButStillRemovesAdded(string key)
    {
        var old = Snap([key], (key, Values(("Gone", Str("gone.exe")), ("Changed", Str("old.exe")))));
        var now = Snap([key], (key, Values(("Changed", Str("new.exe")), ("Added", Str("added.exe")))));

        var changes = RegistryArea.Compare(old, now, new CheckpointInfo());

        var gone = Assert.Single(changes, c => c.What == "removed" && c.Item.EndsWith(@"\Gone", StringComparison.Ordinal));
        var changed = Assert.Single(changes, c => c.What == "changed" && c.Item.EndsWith(@"\Changed", StringComparison.Ordinal));
        var added = Assert.Single(changes, c => c.What == "added" && c.Item.EndsWith(@"\Added", StringComparison.Ordinal));
        Assert.NotNull(gone.CantPutBack);
        Assert.NotNull(changed.CantPutBack);
        Assert.Null(added.CantPutBack);

        // Removing the whole RunOnce key also must not put it back.
        var removedKey = Assert.Single(RegistryArea.Compare(old, Snap([key]), new CheckpointInfo()));
        Assert.NotNull(removedKey.CantPutBack);
    }

    [Fact]
    public void RemovedServiceWithMissingFileIsLeftAloneAndExistingKernelFormsAreAllowed()
    {
        const string root = @"HKLM\SYSTEM\CurrentControlSet\Services";
        const string goneDrv = root + @"\JumpBagGoneDrv";
        const string goneSys32 = root + @"\JumpBagGoneSys32";
        const string goneDev = root + @"\JumpBagGoneDev";
        const string goneSvcHost = root + @"\JumpBagGoneSvcHost";
        const string goneNoImgDrv = root + @"\JumpBagGoneNoImg";
        const string presentNt = root + @"\JumpBagPresentNt";
        const string presentRoot = root + @"\JumpBagPresentRoot";
        const string presentSvcHost = root + @"\JumpBagPresentSvcHost";
        var existingFile = CreateFile("present.sys");
        var missingFile = Path.Combine(tempDir, "missing.sys");

        var old = Snap([root],
            (goneDrv, Values(("Type", DWord(1)), ("Start", DWord(0)), ("ImagePath", Expand(@"\SystemRoot\System32\drivers\jumpbag-does-not-exist.sys")))),
            (goneSys32, Values(("Type", DWord(1)), ("Start", DWord(3)), ("ImagePath", Str(@"system32\drivers\jumpbag-does-not-exist.sys")))),
            (goneDev, Values(("Type", DWord(1)), ("Start", DWord(3)), ("ImagePath", Str($@"\??\{missingFile}")))),
            (goneSvcHost, Values(("Type", DWord(32)), ("Start", DWord(2)), ("ImagePath", Expand(@"%SystemRoot%\System32\svchost.exe -k netsvcs")))),
            (goneSvcHost + @"\Parameters", Values(("ServiceDll", Expand(@"\SystemRoot\System32\jumpbag-does-not-exist.dll")))),
            (goneNoImgDrv, Values(("Type", DWord(1)), ("Start", DWord(3)))),
            (presentNt, Values(("Type", DWord(1)), ("Start", DWord(1)), ("ImagePath", Str($@"\??\{existingFile}")))),
            (presentRoot, Values(("Type", DWord(1)), ("Start", DWord(3)), ("ImagePath", Expand(@"\SystemRoot\System32\ntdll.dll")))),
            (presentSvcHost, Values(("Type", DWord(32)), ("Start", DWord(2)), ("ImagePath", Expand(@"%SystemRoot%\System32\svchost.exe -k netsvcs")))),
            (presentSvcHost + @"\Parameters", Values(("ServiceDll", Expand(@"%SystemRoot%\System32\ntdll.dll")))));
        var now = Snap([root]);

        var changes = RegistryArea.Compare(old, now, new CheckpointInfo());

        Assert.NotNull(changes.Single(c => c.Item == goneDrv).CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == goneSys32).CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == goneDev).CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == goneSvcHost).CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == goneNoImgDrv).CantPutBack);
        Assert.Null(changes.Single(c => c.Item == presentNt).CantPutBack);
        Assert.Null(changes.Single(c => c.Item == presentRoot).CantPutBack);
        Assert.Null(changes.Single(c => c.Item == presentSvcHost).CantPutBack);

        // Removed boot (Start 0) and system (Start 1) drivers get a driver hazard even when gone from the live registry.
        Assert.Equal("driver", changes.Single(c => c.Item == goneDrv).Hazard?.Kind);
        Assert.Equal("driver", changes.Single(c => c.Item == presentNt).Hazard?.Kind);
    }

    [Fact]
    public void FilterListRefusesMissingServiceOrFileAndMarksRemovedFilterDriverAsHazard()
    {
        const string services = @"HKLM\SYSTEM\CurrentControlSet\Services";
        const string classKey = @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e967-e325-11ce-bfc1-08002be10318}";
        const string deviceKey = @"HKLM\SYSTEM\CurrentControlSet\Enum\USB\VID_1234&PID_5678\123";
        var existingSys = CreateFile("okfltr.sys");
        var missingSys = Path.Combine(tempDir, "gonefltr.sys");

        // Case 1: filter names a service that is missing -> UpperFilters must not be put back (both value and whole key).
        var missingSvcChanges = RegistryArea.Compare(
            Snap([services, classKey], (classKey, Values(("UpperFilters", Multi("MissingFilter"))))),
            Snap([services, classKey], (classKey, Values())),
            new CheckpointInfo());
        Assert.NotNull(Assert.Single(missingSvcChanges).CantPutBack);
        var missingSvcKeyChanges = RegistryArea.Compare(
            Snap([services, classKey], (classKey, Values(("UpperFilters", Multi("MissingFilter"))))),
            Snap([services, classKey]),
            new CheckpointInfo());
        Assert.NotNull(Assert.Single(missingSvcKeyChanges).CantPutBack);

        // Case 2: filter names a service that exists, but its file is gone -> LowerFilters must not be put back.
        var missingFileChanges = RegistryArea.Compare(
            Snap([services, deviceKey],
                (services + @"\GoneFilter", Values(("Type", DWord(1)), ("Start", DWord(3)), ("ImagePath", Str($@"\??\{missingSys}")))),
                (deviceKey, Values(("LowerFilters", Multi("GoneFilter"))))),
            Snap([services, deviceKey],
                (services + @"\GoneFilter", Values(("Type", DWord(1)), ("Start", DWord(3)), ("ImagePath", Str($@"\??\{missingSys}")))),
                (deviceKey, Values())),
            new CheckpointInfo());
        Assert.NotNull(Assert.Single(missingFileChanges).CantPutBack);

        // Case 3: both the driver service (Start 3, only a filter) and its UpperFilters entry were removed, and the
        // file still exists -> both can be put back, and the removed filter driver gets a driver hazard.
        var bothRemovedChanges = RegistryArea.Compare(
            Snap([services, classKey],
                (services + @"\OkFilter", Values(("Type", DWord(1)), ("Start", DWord(3)), ("ImagePath", Str($@"\??\{existingSys}")))),
                (classKey, Values(("UpperFilters", Multi("OkFilter"))))),
            Snap([services, classKey], (classKey, Values())),
            new CheckpointInfo());
        var svcChange = bothRemovedChanges.Single(c => c.Item == services + @"\OkFilter");
        var filterChange = bothRemovedChanges.Single(c => c.Item == classKey + @"\UpperFilters");
        Assert.Null(svcChange.CantPutBack);
        Assert.Null(filterChange.CantPutBack);
        Assert.Equal("driver", svcChange.Hazard?.Kind);
        Assert.Equal("driver", filterChange.Hazard?.Kind);

        // Case 4: unchanged filter entry missing its file does not stop rollback from removing a filter added since.
        var addedOnlyChanges = RegistryArea.Compare(
            Snap([services, classKey], (classKey, Values(("UpperFilters", Multi("OldMissing"))))),
            Snap([services, classKey], (classKey, Values(("UpperFilters", Multi("OldMissing", "AddedSince"))))),
            new CheckpointInfo());
        Assert.Null(Assert.Single(addedOnlyChanges).CantPutBack);
    }

    [Fact]
    public void PerUserAppInstalledSinceIsLeftAloneWhileTweaksAndRunValuesAreStillRemoved()
    {
        var appDir = Path.Combine(tempDir, "MyApp");
        var appExe = CreateFile(Path.Combine("MyApp", "myapp.exe"));
        var broadDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        const string uninstall = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall";
        const string appPaths = @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths";
        const string classes = @"HKCU\Software\Classes";
        const string run = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";

        var old = Snap([uninstall, appPaths, classes, run], (run, Values(("Existing", Str("old.exe")))));
        var now = Snap([uninstall, appPaths, classes, run],
            (uninstall + @"\MyApp", Values(("DisplayName", Str("MyApp")), ("InstallLocation", Str(appDir)))),
            (uninstall + @"\BroadApp", Values(("DisplayName", Str("BroadApp")), ("InstallLocation", Str(broadDir)))),
            (appPaths + @"\myapp.exe", Values(("", Str(appExe)))),
            (classes + @"\MyApp.Doc", Values()),
            (classes + @"\MyApp.Doc\shell\open\command", Values(("", Str($"\"{appExe}\" \"%1\"")))),
            (classes + @"\.mydoc", Values(("", Str("MyApp.Doc")))),
            (classes + @"\.mydoc2", Values()),
            (classes + @"\.mydoc2\OpenWithProgids", Values(("MyApp.Doc", Str("")))),
            (classes + @"\Broad.Doc", Values()),
            (classes + @"\Broad.Doc\shell\open\command", Values(("", Str($@"""{Path.Combine(broadDir, "nope.exe")}"" ""%1""")))),
            (classes + @"\Missing.Doc", Values()),
            (classes + @"\Missing.Doc\shell\open\command", Values(("", Str($@"""{Path.Combine(appDir, "missing.exe")}"" ""%1""")))),
            (classes + @"\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}", Values()),
            (classes + @"\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", Values(("", Str("")))),
            (classes + @"\CLSID\{99999999-1111-2222-3333-444444444444}", Values()),
            (classes + @"\CLSID\{99999999-1111-2222-3333-444444444444}\InprocServer32", Values(("", Str(@"C:\Windows\System32\shell32.dll")))),
            (run, Values(("Existing", Str("old.exe")), ("MyApp", Str($"\"{appExe}\"")))));

        var changes = RegistryArea.Compare(old, now, new CheckpointInfo());

        Assert.NotNull(changes.Single(c => c.Item == uninstall + @"\MyApp").CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == appPaths + @"\myapp.exe").CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == classes + @"\MyApp.Doc").CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == classes + @"\.mydoc").CantPutBack);
        Assert.NotNull(changes.Single(c => c.Item == classes + @"\.mydoc2").CantPutBack);

        // Tweaks, missing target files, broad install folders and Run values are still removed.
        Assert.Null(changes.Single(c => c.Item == classes + @"\Broad.Doc").CantPutBack);
        Assert.Null(changes.Single(c => c.Item == classes + @"\Missing.Doc").CantPutBack);
        Assert.Null(changes.Single(c => c.Item == classes + @"\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}").CantPutBack);
        Assert.Null(changes.Single(c => c.Item == classes + @"\CLSID\{99999999-1111-2222-3333-444444444444}").CantPutBack);
        Assert.Null(changes.Single(c => c.Item == run + @"\MyApp").CantPutBack);
    }

    [Fact]
    public void RestoreOrdersRemovedDriverServiceBeforeFilterList()
    {
        var removedService = new RegChange(RegChangeKind.RemovedKey, @"HKLM\SYSTEM\CurrentControlSet\Services\MyFilter", null, null, null);
        var removedOtherKey = new RegChange(RegChangeKind.RemovedKey, @"HKLM\SOFTWARE\Demo", null, null, null);
        var normalValue = new RegChange(RegChangeKind.ChangedValue, @"HKLM\SOFTWARE\Demo", "Flag", DWord(1), DWord(0));
        var filterValue = new RegChange(RegChangeKind.ChangedValue, @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e967-e325-11ce-bfc1-08002be10318}", "UpperFilters", Multi("partmgr", "MyFilter"), Multi("partmgr"));
        var addedKey = new RegChange(RegChangeKind.AddedKey, @"HKLM\SOFTWARE\Added", null, null, null);

        Assert.True(RegistryArea.Order(removedService) < RegistryArea.Order(removedOtherKey));
        Assert.True(RegistryArea.Order(removedOtherKey) < RegistryArea.Order(normalValue));
        Assert.True(RegistryArea.Order(normalValue) < RegistryArea.Order(filterValue));
        Assert.True(RegistryArea.Order(filterValue) < RegistryArea.Order(addedKey));
    }

    [Fact]
    public void FirewallRollbackWithoutSavedPolicyNotesRestart()
    {
        const string rules = @"HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        var change = new Change
        {
            Area = "firewall",
            Item = "firewall rule 'Test' ({1234})",
            What = "added",
            Key = new RegChange(RegChangeKind.AddedValue, rules, "{1234}", null, Str("v2.33|Action=Block|")),
        };
        var log = new RestoreLog();

        RegistryArea.RestoreFirewallToRegistry([change], Snap([rules]), importDrops: false, log, (_, _) => "value deleted");

        Assert.Contains(log.Notes, n => n.Contains("after a restart", StringComparison.OrdinalIgnoreCase) && n.Contains("no saved policy", StringComparison.OrdinalIgnoreCase));
        var result = Assert.Single(log.Results);
        Assert.True(result.Ok);
        Assert.Contains("after a restart", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnreadableValuesAreLeftOutOfCompare()
    {
        var old = Snap([KeyPath], (KeyPath, Values(("Good", DWord(1)), ("Bad", DWord(2)))));
        var now = Snap([KeyPath], (KeyPath, Values(("Good", DWord(9)))));
        old.UnreadableValues.Add(new RegValueRef(KeyPath, "Bad"));

        var changes = RegistryArea.Compare(old, now, new CheckpointInfo());

        var only = Assert.Single(changes);
        Assert.Equal($@"{KeyPath}\Good", only.Item);
    }

    [Fact]
    public void RemovedDefenderExclusionGetsHazardLine()
    {
        var old = new List<DefenderExclusion> { new("ExclusionPath", @"C:\Code") };
        var now = new List<DefenderExclusion> { new("ExclusionProcess", "tool.exe") };

        var changes = DefenderArea.Compare(old, now);

        var removed = Assert.Single(changes, c => c.What == "removed");
        var added = Assert.Single(changes, c => c.What == "added");
        Assert.Equal("security", removed.Hazard?.Kind);
        Assert.Null(added.Hazard);
    }

    [Fact]
    public void DefenderSettingsArePutBackThroughDefender()
    {
        const string rules = "AttackSurfaceReductionRules_Ids", folders = "ControlledFolderAccessProtectedFolders";
        var old = new DefenderSettings
        {
            Values = { ["SubmitSamplesConsent"] = "1", ["DisableRealtimeMonitoring"] = "True", ["ProxyServer"] = null, ["ScanScheduleTime"] = "02:00:00", ["GoneInAnUpdate"] = "1" },
            Lists = { [rules] = ["aa=1", "bb=2"], [folders] = [] },
        };
        var now = new DefenderSettings
        {
            Values = { ["SubmitSamplesConsent"] = "2", ["DisableRealtimeMonitoring"] = "False", ["ProxyServer"] = "p:80", ["ScanScheduleTime"] = "02:00:00", ["NewInAnUpdate"] = "1" },
            Lists = { [rules] = ["aa=0", "bb=2"], [folders] = [@"C:\It's"] },
        };

        // As a checkpoint saves it: a setting without a value has to survive the file.
        AreaFile.Write(tempDir, "settings.json", old);
        var changes = DefenderArea.Compare(AreaFile.Read<DefenderSettings>(tempDir, "settings.json")!, now);

        Assert.Equal(
            [
                "Set-MpPreference -SubmitSamplesConsent '1'",
                "Set-MpPreference -DisableRealtimeMonitoring $true",
                "Remove-MpPreference -ProxyServer",
                "Add-MpPreference -AttackSurfaceReductionRules_Ids 'aa' -AttackSurfaceReductionRules_Actions '1'",
                "Remove-MpPreference -AttackSurfaceReductionRules_Ids 'aa'",
                "Remove-MpPreference -ControlledFolderAccessProtectedFolders 'C:\\It''s'",
            ],
            changes.Select(c => c.Key is DefenderSetting s ? DefenderArea.PutBack(s) : DefenderArea.PutBack((DefenderExclusion)c.Key!, c.What == "added")));
        Assert.All(changes.Where(c => c.Hazard is not null), c => Assert.Equal("security", c.Hazard!.Kind));
        // Not the rule that blocks again, nor the one that did nothing.
        Assert.Equal(["SubmitSamplesConsent", "DisableRealtimeMonitoring", "ProxyServer", @$"{folders}: C:\It's"], changes.Where(c => c.Hazard is not null).Select(c => c.Item));
    }

    /// <summary>Rolling back to a weaker state has to say so, whatever form Defender gives the setting.</summary>
    [Theory]
    [InlineData("EnableNetworkProtection", "0", "1", true)]
    [InlineData("MAPSReporting", "0", "2", true)]
    [InlineData("DisableRealtimeMonitoring", "True", "False", true)]
    [InlineData("DisableRealtimeMonitoring", "False", "True", false)]
    public void PuttingBackAWeakerDefenderSettingIsAHazard(string name, string then, string now, bool hazard) =>
        Assert.Equal(hazard, Assert.Single(DefenderArea.Compare(new DefenderSettings { Values = { [name] = then } }, new DefenderSettings { Values = { [name] = now } })).Hazard is not null);

    [Fact]
    public void AThreatActionWithoutAValueIsRemoved() => // Set-MpPreference refuses 0
        Assert.Equal("Remove-MpPreference -SevereThreatDefaultAction", DefenderArea.PutBack(new DefenderSetting("SevereThreatDefaultAction", "0")));

    [Fact]
    public void PerUserAppFallbackToDisplayIconAndUninstallStringWorks()
    {
        var appDir = Path.Combine(tempDir, "IconApp");
        var appExe = CreateFile(Path.Combine("IconApp", "iconapp.exe"));
        const string uninstall = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall";
        const string classes = @"HKCU\Software\Classes";

        var old = Snap([uninstall, classes]);
        var now = Snap([uninstall, classes],
            (uninstall + @"\IconApp", Values(("DisplayName", Str("IconApp")), ("DisplayIcon", Str($"\"{appExe}\",0")))),
            (classes + @"\IconApp.File", Values()),
            (classes + @"\IconApp.File\shell\open\command", Values(("", Str($"\"{appExe}\" \"%1\"")))));

        var changes = RegistryArea.Compare(old, now, new CheckpointInfo());
        Assert.NotNull(changes.Single(c => c.Item == classes + @"\IconApp.File").CantPutBack);
    }

    [Fact]
    public void DefendersOwnQuirksAreWorkedAround()
    {
        // Removing an action for one threat works and still answers with an error, and a number can read back reversed.
        Assert.EndsWith("-ErrorAction SilentlyContinue; exit 0", DefenderArea.PutBack(new DefenderExclusion("ThreatIDDefaultAction_Ids", "1605=6"), remove: true), StringComparison.Ordinal);
        Assert.EndsWith("-ne '1') { Set-MpPreference -PerformanceModeStatus 0 }", DefenderArea.PutBack(new DefenderSetting("PerformanceModeStatus", "1")), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedPowerShellCommandGivesItsMessageAndNoXml()
    {
        var result = AreaFile.PowerShell("throw 'no such setting'");
        Assert.False(result!.Succeeded);
        Assert.Equal("no such setting", AreaFile.Failure(result));
    }

    [Fact]
    public void AProgramThatUpdatedItselfSinceKeepsItsNewPaths()
    {
        const string service = @"HKLM\SYSTEM\CurrentControlSet\Services\Updated";
        const string appPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\tool.exe";
        var newer = CreateFile(@"2.0\tool.exe");
        var older = Path.Combine(tempDir, "1.0", "tool.exe");

        var changes = RegistryArea.Compare(
            Snap([service, appPath],
                (service, Values(("ImagePath", Expand($"\"{older}\" -k x")), ("Start", DWord(2)))),
                (appPath, Values(("", Str(older)), ("Path", Str(Path.GetDirectoryName(older)!)), ("Kept", Str(newer))))),
            Snap([service, appPath],
                (service, Values(("ImagePath", Expand($"\"{newer}\" -k x")), ("Start", DWord(3)))),
                (appPath, Values(("", Str(newer)), ("Path", Str(Path.GetDirectoryName(newer)!)), ("Kept", Str(older))))),
            new CheckpointInfo());

        Assert.NotNull(changes.Single(c => c.Item.EndsWith("ImagePath", StringComparison.Ordinal)).CantPutBack);
        Assert.Contains("1.0", changes.Single(c => ((RegChange)c.Key!) is { KeyPath: appPath, ValueName: "" }).CantPutBack);
        Assert.NotNull(changes.Single(c => ((RegChange)c.Key!).ValueName == "Path").CantPutBack);
        // The rest of the service's settings, and a path whose old file is still there, go back.
        Assert.Null(changes.Single(c => ((RegChange)c.Key!) is { KeyPath: service, ValueName: "Start" }).CantPutBack);
        Assert.Null(changes.Single(c => ((RegChange)c.Key!).ValueName == "Kept").CantPutBack);
    }

    [Fact]
    public void AStoreAppsNewVersionIsNotAChange()
    {
        const string key = @"HKCU\Software\Classes\AppX3pmte473tt6yg66q8z0exad2revg7mv0\Application";
        const string fonts = @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Fonts\Microsoft.WindowsTerminal_1.25.3131.0_x64__8wekyb3d8bbwe";
        static string Icon(string version, string image) => $"@{{Microsoft.ZuneMusic_{version}_x64__8wekyb3d8bbwe?ms-resource://Microsoft.ZuneMusic/Files/{image}}}";

        Assert.True(RegistryArea.IsNoise(fonts));
        Assert.Empty(RegistryArea.Compare(
            Snap([key], (key, Values(("ApplicationIcon", Str(Icon("11.2610.5.0", "a.png")))))),
            Snap([key], (key, Values(("ApplicationIcon", Str(Icon("11.2610.16.0", "a.png")))))),
            new CheckpointInfo()));
        Assert.Single(RegistryArea.Compare(
            Snap([key], (key, Values(("ApplicationIcon", Str(Icon("11.2610.5.0", "a.png")))))),
            Snap([key], (key, Values(("ApplicationIcon", Str(Icon("11.2610.16.0", "b.png")))))),
            new CheckpointInfo()));
    }

    [Fact]
    public void AnAppUpdatedOrUninstalledSinceKeepsItsOwnEntry()
    {
        const string uninstall = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall";
        var changes = RegistryArea.Compare(
            Snap([uninstall],
                (uninstall + @"\Updated", Values(("DisplayVersion", Str("1.0")), ("Size", DWord(1)))),
                (uninstall + @"\Same", Values(("DisplayVersion", Str("1.0")))),
                (uninstall + @"\Gone", Values(("DisplayVersion", Str("1.0"))))),
            Snap([uninstall],
                (uninstall + @"\Updated", Values(("DisplayVersion", Str("2.0")), ("Size", DWord(2)))),
                (uninstall + @"\Same", Values(("DisplayVersion", Str("1.0")), ("SystemComponent", DWord(1))))),
            new CheckpointInfo());

        Assert.All(changes.Where(c => !c.Item.Contains("Same", StringComparison.Ordinal)), c => Assert.NotNull(c.CantPutBack));
        Assert.Equal(3, changes.Count); // of the update only the version shows
        Assert.Null(changes.Single(c => c.Item.Contains("Same", StringComparison.Ordinal)).CantPutBack); // a setting, not an update
    }

    [Fact]
    public void DeletingAnAddedKeyThatHoldsAProtectedOneIsAHazard()
    {
        const string exefile = @"HKCU\Software\Classes\exefile";
        var changes = RegistryArea.Compare(
            Snap([exefile]),
            Snap([exefile], (exefile, Values()), (exefile + @"\shell", Values()), (exefile + @"\shell\open", Values()), (exefile + @"\shell\open\command", Values(("", Str("evil.exe"))))),
            new CheckpointInfo());

        Assert.Equal("sign-in", Assert.Single(changes).Hazard?.Kind);
    }

    [Fact]
    public void AUserServicesKeyForOneSignInIsLeftOut()
    {
        const string services = @"HKLM\SYSTEM\CurrentControlSet\Services";
        var snapshot = Snap([services],
            (services + @"\CDPUserSvc", Values(("Type", DWord(0x60)))),
            (services + @"\CDPUserSvc_d3266", Values(("Type", DWord(0xE0)))),
            (services + @"\CDPUserSvc_d3266\Security", Values(("Security", DWord(1)))));

        RegistryArea.DropNoise(snapshot);

        Assert.Equal(services + @"\CDPUserSvc", Assert.Single(snapshot.Keys).Key);
    }

    [Fact]
    public void ATypeAnOlderCheckpointCouldntSaveIsNotAChange()
    {
        Assert.Empty(RegistryArea.Compare(
            Snap([KeyPath], (KeyPath, Values(("Resources", new RegValue("None", ""))))),
            Snap([KeyPath], (KeyPath, Values(("Resources", new RegValue("Raw:10", "AQID"))))),
            new CheckpointInfo()));
    }
}
