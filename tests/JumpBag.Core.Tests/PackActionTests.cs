using JumpBag.Core.Safety;
using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>
/// Runs the repository's real packs through the engine. Only placeholder keys, a placeholder
/// startup entry and scratch folders are touched; the Recycle Bin is never emptied.
/// </summary>
public sealed class PackActionTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-pack-tests", Guid.NewGuid().ToString("N"));
    private readonly string keyName = Guid.NewGuid().ToString("N");
    private readonly TransactionEngine engine;

    public PackActionTests()
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        Assert.Empty(catalog.Problems);
        engine = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());
    }

    private string KeySubpath => $@"Software\JumpBagPlaceholder\Tests\{keyName}";
    private string KeyPath => $@"HKCU:\{KeySubpath}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(KeySubpath, throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static readonly RunRequest Approved = new(Approved: true);

    // ----- declarative tweak packs: planned, never applied (they change real settings) -----

    public static TheoryData<string> DeclarativeActions()
    {
        var data = new TheoryData<string>();
        foreach (var action in ActionCatalog.Load(Path.Combine(Repo.Root, "packs")).Actions.Where(a => a.Manifest.SetRegistry.Count > 0 && a.Manifest.Params.Count == 0).OrderBy(a => a.Id, StringComparer.Ordinal))
            data.Add(action.Id);
        return data;
    }

    [Theory]
    [MemberData(nameof(DeclarativeActions))]
    public void DeclarativeTweakPlansCleanly(string actionId)
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        var elevated = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var plan = elevated.Plan(actionId, new Dictionary<string, string>());

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
        Assert.Contains(plan.Steps, s => s.StartsWith("Takes effect: ", StringComparison.Ordinal));
    }

    // ----- services pack (never changes a real service) -----

    [Theory]
    [InlineData("wuauserv")]
    [InlineData("WinDefend")]
    [InlineData("appinfo")]
    public void TurningDownACoreServiceIsAHazardThatNeedsApproval(string service)
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        var elevated = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));
        var parameters = new Dictionary<string, string> { ["name"] = service, ["start_type"] = "Disabled" };

        var plan = elevated.Plan("services.start-type.set", parameters);
        Assert.True(plan.CanRun);
        Assert.Contains(plan.Hazards, h => h.Kind == "core-service");

        // Never approved here: approving would disable a real service on the test machine.
        var run = elevated.Run("services.start-type.set", parameters, new RunRequest());
        Assert.Equal(Outcomes.Refused, run.Outcome);
        Assert.Empty(run.Captured);
    }

    // A core service turned further on (a "debloat" tool disabled Windows Update) is no hazard; down or off is.
    // These test the rule itself, as a table: running the action would change a real service on the test machine.
    public static TheoryData<string, string?, string?, bool> StartTypeChanges()
    {
        string[] types = ["Disabled", "Manual", "AutomaticDelayed", "Automatic"];
        var data = new TheoryData<string, string?, string?, bool>();
        foreach (var service in new[] { "wuauserv", "Dhcp", "WlanSvc", "WinDefend" })
            foreach (var current in types)
                foreach (var wanted in types)
                    data.Add(service, wanted, current, !(wanted != "Disabled" && Array.IndexOf(types, wanted) >= Array.IndexOf(types, current)));
        data.Add("wuauserv", null, "Disabled", true); // no start type
        data.Add("wuauserv", "Automatic", null, true); // current start type unknown
        data.Add("Dhcp", "manual", "automatic", true); // case doesn't matter
        data.Add("Fax", "Disabled", "Automatic", false); // not a core service
        return data;
    }

    [Theory]
    [MemberData(nameof(StartTypeChanges))]
    public void CoreServicesTurnedDownAreHazards(string service, string? startType, string? current, bool hazard) =>
        Assert.Equal(hazard, Hazards.Service(service, startType, current) is not null);

    [Fact]
    public void TheDisabledUpdateServiceFindingNamesTheFix()
    {
        var problems = JumpBag.Core.Insight.RepairCollector.Problems(null, new() { ["UsoSvc"] = new JumpBag.Core.Insight.ServiceStatus("Stopped", "Disabled") });

        Assert.Contains(problems, f => f.Contains("services.start-type.set name=UsoSvc start_type=AutomaticDelayed", StringComparison.Ordinal));
    }

    [Fact]
    public void ServicesPackPlansForOrdinaryServices()
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        var elevated = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var plan = elevated.Plan("services.start-type.set", new Dictionary<string, string> { ["name"] = "Fax", ["start_type"] = "manual" });

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
    }

    // ----- debloat pack (never removes an app on the test machine) -----

    [Fact]
    public void DebloatPlansCleanly()
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        var elevated = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var plan = elevated.Plan("debloat.app.remove", new Dictionary<string, string> { ["app"] = "Solitaire" });

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
    }

    [Fact]
    public void DebloatFindsWindowsProvisionedCopies()
    {
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return; // the provisioned-apps store is only readable with administrator rights
        using (var store = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications"))
        {
            if (store?.GetSubKeyNames().Any(n => n.StartsWith("Microsoft.WindowsCalculator_", StringComparison.OrdinalIgnoreCase)) != true)
                return; // Windows Server comes without the Store apps, and a person may have removed this one
        }

        var script = Path.Combine(Repo.Root, @"packs\debloat\actions\debloat.ps1");
        string[] commands = ["Get-ChildItem", "Get-ItemProperty", "Where-Object", "Test-Path"];

        var output = ScriptHost.Invoke(script, "Get-ProvisionedEntry", new Dictionary<string, object?> { ["PackageName"] = "Microsoft.WindowsCalculator" }, commands);

        Assert.StartsWith("Microsoft.WindowsCalculator_", (string)Assert.Single(output)!);

        // Undo re-registers from the staged copy; finding it is read-only.
        var manifest = ScriptHost.Invoke(script, "Get-StagedManifest", new Dictionary<string, object?> { ["PackageName"] = "Microsoft.WindowsCalculator" },
            ["Get-AppxPackage", "Join-Path", "Test-Path"]);
        Assert.EndsWith(@"\AppxManifest.xml", (string)Assert.Single(manifest)!);
    }

    // ----- power pack (planned only; running would change real power settings) -----

    [Theory]
    [InlineData("power.hibernation.disable", "")]
    [InlineData("power.hibernation.enable", "")]
    [InlineData("power.plan.set", "balanced")]
    public void PowerActionsPlanCleanly(string actionId, string plan)
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        var elevated = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));
        var parameters = plan.Length > 0 ? new Dictionary<string, string> { ["plan"] = plan } : new Dictionary<string, string>();

        var result = elevated.Plan(actionId, parameters);

        Assert.True(result.CanRun, string.Join(" ", result.Problems));
    }

    [Fact]
    public void PowerPlanScriptsReadTheActivePlan()
    {
        var script = Path.Combine(Repo.Root, @"packs\power\actions\power.ps1");

        var output = ScriptHost.Invoke(script, "ActivePlan", new Dictionary<string, object?>(), ["powercfg.exe"]);

        var state = Assert.IsType<System.Collections.Hashtable>(Assert.Single(output));
        Assert.Matches("^[0-9a-f-]{36}$", (string)state["guid"]!);
    }

    [Theory]
    [InlineData("Auto", false, "Automatic")]
    [InlineData("Auto", true, "AutomaticDelayed")]
    [InlineData("Disabled", false, "Disabled")]
    public void StartTypesMapFromWmi(string startMode, bool delayed, string expected)
    {
        Assert.Equal(expected, StepRunner.StartType(startMode, delayed));
    }

    // ----- registry pack -----

    [Fact]
    public void RegistrySetCreatesKeyAndUndoRemovesIt()
    {
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = "Flag", ["type"] = "DWord", ["value"] = "1" }, Approved);

        Assert.Equal(Outcomes.Committed, run.Outcome);
        using (var key = Registry.CurrentUser.OpenSubKey(KeySubpath))
            Assert.Equal(1, key!.GetValue("Flag"));

        Assert.Equal(Outcomes.Undone, engine.Undo(run.Id, Approved).Outcome);
        using (var key = Registry.CurrentUser.OpenSubKey(KeySubpath))
            Assert.Null(key);
    }

    // Every form the registry pack takes, written as the person typed it: text that holds a $ or looks like a number too.
    [Theory]
    [InlineData("String", "hello", RegistryValueKind.String, "hello")]
    [InlineData("String", "", RegistryValueKind.String, "")]
    [InlineData("String", "007", RegistryValueKind.String, "007")]
    [InlineData("String", "0x10", RegistryValueKind.String, "0x10")]
    [InlineData("String", "$name", RegistryValueKind.String, "$name")]
    [InlineData("String", @"C:\${name}\$HOME", RegistryValueKind.String, @"C:\${name}\$HOME")]
    [InlineData("ExpandString", @"%USERPROFILE%\x", RegistryValueKind.ExpandString, @"%USERPROFILE%\x")]
    [InlineData("DWord", "1", RegistryValueKind.DWord, 1)]
    [InlineData("dword", "4096", RegistryValueKind.DWord, 4096)]
    [InlineData("DWord", "-1", RegistryValueKind.DWord, -1)]
    [InlineData("QWord", "42", RegistryValueKind.QWord, 42L)]
    [InlineData("QWord", "1099511627776", RegistryValueKind.QWord, 1L << 40)]
    [InlineData("QWord", "-5", RegistryValueKind.QWord, -5L)]
    [InlineData("MultiString", "a,b", RegistryValueKind.MultiString, new[] { "a", "b" })]
    [InlineData("MultiString", "a", RegistryValueKind.MultiString, new[] { "a" })]
    [InlineData("MultiString", "a,,$b", RegistryValueKind.MultiString, new[] { "a", "", "$b" })]
    [InlineData("MultiString", "", RegistryValueKind.MultiString, new[] { "" })]
    [InlineData("Binary", "3,0,0,0", RegistryValueKind.Binary, new byte[] { 3, 0, 0, 0 })]
    [InlineData("Binary", "255", RegistryValueKind.Binary, new byte[] { 255 })]
    public void AUserValueSetWritesEachTypeAndUndoesIt(string type, string value, RegistryValueKind kind, object expected)
    {
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = "$value", ["type"] = type, ["value"] = value }, Approved);

        Assert.True(run.Outcome == Outcomes.Committed, run.Error);
        using (var key = Registry.CurrentUser.OpenSubKey(KeySubpath)!)
        {
            Assert.Equal(kind, key.GetValueKind("$value"));
            Assert.Equal(expected, key.GetValue("$value", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        }

        Assert.Equal(Outcomes.Undone, engine.Undo(run.Id, Approved).Outcome);
        using var gone = Registry.CurrentUser.OpenSubKey(KeySubpath);
        Assert.Null(gone);
    }

    [Theory]
    [InlineData("DWord", "0x10", "decimal")]
    [InlineData("DWord", "+5", "decimal")]
    [InlineData("DWord", " 1", "decimal")]
    [InlineData("DWord", "", "decimal")]
    [InlineData("DWord", "4294967295", "32 bits")] // more than a signed 32-bit number
    [InlineData("QWord", "0x10", "decimal")]
    [InlineData("QWord", "1.5", "decimal")]
    [InlineData("Binary", "3, 0", "3,0,0,0")]
    [InlineData("Binary", "+3", "3,0,0,0")]
    [InlineData("Binary", "3,", "3,0,0,0")]
    [InlineData("Binary", "", "3,0,0,0")]
    [InlineData("Binary", "256", "0 to 255")]
    [InlineData("DWord", "007", "without leading zeros")]
    [InlineData("QWord", "-0", "without leading zeros")]
    [InlineData("Binary", "003,0", "without leading zeros")]
    public void AUserValueSetRefusesOtherNumberForms(string type, string value, string says)
    {
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = "Flag", ["type"] = type, ["value"] = value }, Approved);

        Assert.Equal(Outcomes.RolledBack, run.Outcome);
        Assert.StartsWith("Apply failed: ", run.Error);
        Assert.Contains(says, run.Error);
        using var key = Registry.CurrentUser.OpenSubKey(KeySubpath);
        Assert.Null(key);
    }

    [Theory]
    [InlineData(@"HKCU\{0}")]
    [InlineData(@"HKEY_CURRENT_USER\{0}\")]
    [InlineData("hkcu:/{0}")]
    public void AUserValueSetTakesEachSpellingOfThePath(string form)
    {
        var path = string.Format(System.Globalization.CultureInfo.InvariantCulture, form, KeySubpath);
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = path, ["name"] = "(default)", ["type"] = "String", ["value"] = "x" }, Approved);

        Assert.True(run.Outcome == Outcomes.Committed, run.Error);
        using (var key = Registry.CurrentUser.OpenSubKey(KeySubpath)!)
            Assert.Equal("x", key.GetValue(""));
        Assert.Equal(Outcomes.Undone, engine.Undo(run.Id, Approved).Outcome);
        using var gone = Registry.CurrentUser.OpenSubKey(KeySubpath);
        Assert.Null(gone);
    }

    [Fact]
    public void RegistrySetRestoresPreviousValueAndType()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeySubpath))
            key.SetValue("Mode", new[] { "a", "b" }, RegistryValueKind.MultiString);

        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath.Replace("HKCU:", "HKEY_CURRENT_USER", StringComparison.Ordinal), ["name"] = "Mode", ["type"] = "String", ["value"] = "plain" }, Approved);
        Assert.Equal(Outcomes.Committed, run.Outcome);

        engine.Undo(run.Id, Approved);
        using var restored = Registry.CurrentUser.OpenSubKey(KeySubpath)!;
        Assert.Equal(RegistryValueKind.MultiString, restored.GetValueKind("Mode"));
        Assert.Equal(new[] { "a", "b" }, (string[])restored.GetValue("Mode")!);
    }

    [Fact]
    public void RegistryDeleteCanBeUndone()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeySubpath))
            key.SetValue("Gone", new byte[] { 3, 0, 1 }, RegistryValueKind.Binary);

        var run = engine.Run("registry.user-value.delete", new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = "Gone" }, Approved);
        Assert.Equal(Outcomes.Committed, run.Outcome);

        engine.Undo(run.Id, Approved);
        using var restored = Registry.CurrentUser.OpenSubKey(KeySubpath)!;
        Assert.Equal(new byte[] { 3, 0, 1 }, (byte[])restored.GetValue("Gone")!);
    }

    [Fact]
    public void RegistrySetsAnEmptyDefaultValueInANewKey()
    {
        // The shape of the "classic context menu" tweak: a new nested key with an empty (Default) value.
        var nested = $@"{KeyPath}\{{86ca1aa0-0000-0000-0000-000000000000}}\InprocServer32";

        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = nested, ["name"] = "(default)", ["type"] = "String", ["value"] = "" }, Approved);

        Assert.Equal(Outcomes.Committed, run.Outcome);
        using (var key = Registry.CurrentUser.OpenSubKey($@"{KeySubpath}\{{86ca1aa0-0000-0000-0000-000000000000}}\InprocServer32"))
            Assert.Equal("", key!.GetValue(""));

        Assert.Equal(Outcomes.Undone, engine.Undo(run.Id, Approved).Outcome);
        using (var key = Registry.CurrentUser.OpenSubKey($@"{KeySubpath}\{{86ca1aa0-0000-0000-0000-000000000000}}\InprocServer32"))
            Assert.Null(key);
    }

    [Fact]
    public void UndoOfARegistryEditPutsBackAnOddSizedDword()
    {
        using (var key = Registry.CurrentUser.CreateSubKey(KeySubpath))
            RegistryWriter.SetRawValue(key, "Odd", 4, [1, 2, 3]);

        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = "Odd", ["type"] = "DWord", ["value"] = "7" }, Approved);
        Assert.Equal(Outcomes.Committed, run.Outcome);

        var undo = engine.Undo(run.Id, Approved);

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        using var restored = Registry.CurrentUser.OpenSubKey(KeySubpath)!;
        var (type, data) = RegistryWriter.QueryRaw(restored, "Odd")!.Value;
        Assert.Equal(4u, type);
        Assert.Equal(new byte[] { 1, 2, 3 }, data);
    }

    [Fact]
    public void UndoOfARegistryEditRemovesTheKeysItMade()
    {
        Registry.CurrentUser.CreateSubKey(KeySubpath).Dispose(); // the deepest key that exists before the edit

        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = $@"{KeyPath}\Outer\Inner", ["name"] = "Flag", ["type"] = "String", ["value"] = "x" }, Approved);
        Assert.Equal(Outcomes.Committed, run.Outcome);

        Assert.Equal(Outcomes.Undone, engine.Undo(run.Id, Approved).Outcome);
        using var kept = Registry.CurrentUser.OpenSubKey(KeySubpath);
        Assert.NotNull(kept);
        Assert.Empty(kept!.GetSubKeyNames()); // Outer and Outer\Inner are both gone
    }

    [Theory]
    [InlineData("path")] // another key
    [InlineData("split")] // the same text when the path and the name are joined with a backslash
    public void UndoOfARegistryEditPutsBackOnlyTheValueItsCaptureNames(string edited)
    {
        var name = edited == "split" ? @"Other\Flag" : "Flag";
        using (var key = Registry.CurrentUser.CreateSubKey(KeySubpath))
            key.SetValue(name, "old"); // so the saved state is a value that a restore would write

        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = name, ["type"] = "String", ["value"] = "x" }, Approved);
        Assert.Equal(Outcomes.Committed, run.Outcome);

        // Someone edits the saved state to point at another key. The saved parameters still pass the guards.
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var entry = journal.Load(run.Id)!;
        entry.Captured[0].Args!["path"] = $@"{KeyPath}\Other";
        entry.Captured[0].Args!["name"] = "Flag";
        journal.Save(entry);

        var undo = engine.Undo(run.Id, Approved);

        Assert.NotEqual(Outcomes.Undone, undo.Outcome);
        Assert.Contains(undo.Steps, s => s.Detail.Contains("doesn't capture", StringComparison.Ordinal));
        using var other = Registry.CurrentUser.OpenSubKey($@"{KeySubpath}\Other");
        Assert.Null(other);
    }

    [Theory]
    [InlineData(0u)] // REG_NONE
    [InlineData(0x20000001u)] // a type .NET has no name for
    public void UndoPutsBackAValueOfAnUnusualType(uint type)
    {
        byte[] bytes = [1, 2, 3];
        using var key = Registry.CurrentUser.CreateSubKey(KeySubpath);
        RegistryWriter.SetRawValue(key, "Flag", type, bytes);

        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = "Flag", ["type"] = "String", ["value"] = "x" }, Approved);
        Assert.True(run.Outcome == Outcomes.Committed, run.Error);
        Assert.Equal("x", key.GetValue("Flag"));

        Assert.Equal(Outcomes.Undone, engine.Undo(run.Id, Approved).Outcome);
        var (backType, back) = RegistryWriter.QueryRaw(key, "Flag")!.Value;
        Assert.Equal(type, backType);
        Assert.Equal(bytes, back);
    }

    [Fact]
    public void UndoWithoutTheParametersASetRegistryNeedsIsRefusedBeforeAnythingChanges()
    {
        // No guard and no capture steps: only set_registry itself needs the parameters.
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/value.set.yaml", """
                id: demo.value.set
                version: 1.0.0
                title: Set a value
                tier: auto-undo
                elevation: none
                reboot: none
                touches: [registry]
                params:
                  list: { type: string, required: true, max_length: 255 }
                set_registry:
                  - { path: 'HKCU:\Software\JumpBagPlaceholder\Tests\${list}', name: Flag, type: DWord, value: '1' }
                """)
            .Write("tests/value.Tests.ps1", TempPack.TestScript)
            .Write("tests/roundtrip.yaml", "cases:\n  - action: demo.value.set\n    params: { list: x }\n");
        var catalog = ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!);
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(scratch, "journal"));
        var demo = new TransactionEngine(catalog, journal, TestEngineOptions.Safe());
        var run = demo.Run("demo.value.set", new Dictionary<string, string> { ["list"] = keyName }, Approved);
        Assert.True(run.Outcome == Outcomes.Committed, run.Error);

        var entry = journal.Load(run.Id)!;
        entry.Parameters = [];
        journal.Save(entry);

        Assert.Equal(Outcomes.Refused, demo.Undo(run.Id, Approved).Outcome);
        Assert.Null(journal.SafetyStop);
        using var key = Registry.CurrentUser.OpenSubKey(KeySubpath)!;
        Assert.Equal(1, key.GetValue("Flag"));
    }

    [Fact]
    public void RegistryEditsNeedApproval()
    {
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = KeyPath, ["name"] = "Flag", ["type"] = "String", ["value"] = "x" }, new RunRequest());

        Assert.Equal(Outcomes.Refused, run.Outcome);
        using var key = Registry.CurrentUser.OpenSubKey(KeySubpath);
        Assert.Null(key);
    }

    [Fact]
    public void RegistryRefusesKeysOutsideItsHive()
    {
        var run = engine.Run("registry.user-value.set",
            new Dictionary<string, string> { ["path"] = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", ["name"] = "EnableLUA", ["type"] = "String", ["value"] = "x" }, Approved);

        Assert.Equal(Outcomes.PreconditionFailed, run.Outcome);
        Assert.Empty(run.Captured);
    }

    [Fact]
    public void ARegistryWriteToAHazardKeyIsNamedAndWaitsForApproval()
    {
        // How .exe files open for this user. Never approved here: it would stop programs from starting.
        var parameters = new Dictionary<string, string> { ["path"] = @"HKCU:\Software\Classes\exefile\shell\open\command", ["name"] = "(default)", ["type"] = "String", ["value"] = "x" };

        var plan = engine.Plan("registry.user-value.set", parameters);
        Assert.True(plan.CanRun);
        Assert.Contains(plan.Hazards, h => h.Kind == "sign-in");

        var run = engine.Run("registry.user-value.set", parameters, new RunRequest());
        Assert.Equal(Outcomes.Refused, run.Outcome);
        Assert.Empty(run.Captured);
    }

    // ----- startup pack -----

    [Fact]
    public void StartupDisableAndUndo()
    {
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        var name = "JumpBagPlaceholderTest-" + keyName[..8];

        using (var key = Registry.CurrentUser.CreateSubKey(run))
            key.SetValue(name, @"C:\JumpBagPlaceholder\does-not-exist.exe");
        try
        {
            var disable = engine.Run("startup.user-item.disable", new Dictionary<string, string> { ["name"] = name, ["list"] = "run" }, new RunRequest());
            Assert.Equal(Outcomes.Committed, disable.Outcome);
            using (var key = Registry.CurrentUser.OpenSubKey(approved))
                Assert.Equal(3, ((byte[])key!.GetValue(name)!)[0]);

            Assert.Equal(Outcomes.Undone, engine.Undo(disable.Id, new RunRequest()).Outcome);
            using (var key = Registry.CurrentUser.OpenSubKey(approved))
                Assert.Null(key?.GetValue(name));
        }
        finally
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(run, writable: true);
            runKey?.DeleteValue(name, throwOnMissingValue: false);
            using var approvedKey = Registry.CurrentUser.OpenSubKey(approved, writable: true);
            approvedKey?.DeleteValue(name, throwOnMissingValue: false);
        }
    }

    [Fact]
    public void StartupRefusesEntriesThatDontExist()
    {
        var run = engine.Run("startup.user-item.disable", new Dictionary<string, string> { ["name"] = "NoSuchEntry-" + keyName, ["list"] = "Run" }, new RunRequest());

        Assert.Equal(Outcomes.PreconditionFailed, run.Outcome);
    }

    // ----- storage pack -----

    [Fact]
    public void TempCleanupDeletesOnlyOldFilesInATempFolder()
    {
        var temp = Path.Combine(scratch, @"AppData\Local\Temp");
        Directory.CreateDirectory(Path.Combine(temp, "old"));
        var old = Path.Combine(temp, "old", "old.tmp");
        var recent = Path.Combine(temp, "recent.tmp");
        File.WriteAllText(old, "old");
        File.WriteAllText(recent, "new");
        File.SetCreationTime(old, DateTime.Now.AddDays(-3));
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-3));

        var script = Path.Combine(Repo.Root, @"packs\storage\actions\storage.ps1");
        string[] commands = ["Get-ChildItem", "Where-Object", "Sort-Object", "Select-Object", "Remove-Item", "Test-Path", "Get-Date", "New-TimeSpan"];
        var parameters = new Dictionary<string, object?> { ["Path"] = temp, ["Older_Than_Hours"] = 24 };

        // Verify fails while the old file is there, and passes while a program holds it.
        Assert.Contains("no program holds them", Assert.Throws<ScriptFailedException>(() => ScriptHost.Invoke(script, "TestTempCleared", parameters, commands)).Message);
        using (File.Open(old, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(true, Assert.Single(ScriptHost.Invoke(script, "TestTempCleared", parameters, commands)));

        ScriptHost.Invoke(script, "ClearUserTemp", parameters, commands);
        Assert.Equal(true, Assert.Single(ScriptHost.Invoke(script, "TestTempCleared", parameters, commands)));

        Assert.False(File.Exists(old));
        Assert.False(Directory.Exists(Path.Combine(temp, "old")));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public void TempCleanupRefusesOtherFolders()
    {
        var script = Path.Combine(Repo.Root, @"packs\storage\actions\storage.ps1");
        string[] commands = ["Get-ChildItem", "Where-Object", "Sort-Object", "Select-Object", "Remove-Item", "Test-Path", "Get-Date", "New-TimeSpan"];

        var error = Assert.Throws<ScriptFailedException>(() =>
            ScriptHost.Invoke(script, "ClearUserTemp", new Dictionary<string, object?> { ["Path"] = scratch }, commands));
        Assert.Contains("not a user temp folder", error.Message);
    }

    // ----- recovery pack (never runs winfr or installs anything) -----

    [Fact]
    public void WinfrArgumentsAreBuiltFromParameters()
    {
        var script = Path.Combine(Repo.Root, @"packs\recovery\actions\recovery.ps1");

        var output = ScriptHost.Invoke(script, "Get-WinfrArguments",
            new Dictionary<string, object?> { ["Source"] = "c", ["Destination"] = @"E:\Recovered", ["Mode"] = "extensive", ["Filter"] = "*.jpg;*.png" }, []);

        Assert.Equal(new object?[] { "C:", @"E:\Recovered", "/extensive", "/a", "/n", "*.jpg", "/n", "*.png" }, output);
    }

    [Fact]
    public void WinfrRefusesToRecoverOntoTheSameDrive()
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        var elevated = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var run = elevated.Run("recovery.winfr.run",
            new Dictionary<string, string> { ["source"] = "C:", ["destination"] = @"C:\Recovered", ["mode"] = "regular" }, Approved);

        Assert.Equal(Outcomes.PreconditionFailed, run.Outcome);
        Assert.Contains("different drive", run.Error);
        Assert.False(Directory.Exists(@"C:\Recovered") && Directory.GetCreationTime(@"C:\Recovered") > DateTime.Now.AddMinutes(-1));
    }

    [Fact]
    public void WinfrNeedsAdministratorRights()
    {
        var catalog = ActionCatalog.Load(Path.Combine(Repo.Root, "packs"));
        var notElevated = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => false }));

        var plan = notElevated.Plan("recovery.winfr.run", new Dictionary<string, string> { ["source"] = "C:", ["destination"] = @"D:\Recovered", ["mode"] = "regular" });

        Assert.Contains(plan.Problems, p => p.Contains("administrator", StringComparison.Ordinal));
    }

    [Fact]
    public void InstallingWinfrNeedsApproval()
    {
        var run = engine.Run("recovery.winfr.install", new Dictionary<string, string>(), new RunRequest(Approved: false));

        Assert.Equal(Outcomes.Refused, run.Outcome);
    }

    [Fact]
    public void WithoutAdminRightsShadowCopiesNeedThemAndArentCalledMissing()
    {
        if (JumpBag.Core.Insight.Elevation.IsElevated())
            return;

        var notes = new List<string>();
        JumpBag.Core.Insight.Wmi.Query(JumpBag.Core.Insight.Wmi.Cimv2, "SELECT VolumeName FROM Win32_ShadowCopy", notes, "Shadow copies");
        Assert.Equal("Shadow copies: needs administrator rights.", Assert.Single(notes));
    }

    [Fact]
    public void AShadowStoragesVolumeIsFoundInItsWmiPath()
    {
        Assert.Equal(@"\\?\Volume{0a1b-2c}\", JumpBag.Core.Insight.RecoveryCollector.VolumeIn(@"\\PC\root\cimv2:Win32_Volume.DeviceID=""\\\\?\\Volume{0a1b-2c}\\"""));
        Assert.Null(JumpBag.Core.Insight.RecoveryCollector.VolumeIn("Win32_Volume"));
    }

    [Fact]
    public void RecoveryTriageDescribesTheDrives()
    {
        var report = JumpBag.Core.Insight.RecoveryCollector.Collect();

        Assert.NotEmpty(report.Volumes);
        Assert.Contains(report.Volumes, v => v.IsSystemDrive);
        Assert.NotEmpty(report.Notes);
    }

    [Fact]
    public void EmptyingTheRecycleBinNeedsApproval()
    {
        // Never approved in tests: this would delete the user's files.
        var run = engine.Run("storage.recycle-bin.empty", new Dictionary<string, string>(), new RunRequest(Approved: false));

        Assert.Equal(Outcomes.Refused, run.Outcome);
    }
}
