using JumpBag.Core.Settings;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>get_everyday_settings, keyboard layout planning, and the guards of the updates, time and keyboard packs.</summary>
public sealed class EverydaySettingsTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-settings-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(scratch))
            Directory.Delete(scratch, recursive: true);
    }

    private static string Packs() => Path.Combine(Repo.Root, "packs");

    private TransactionEngine Engine() =>
        new(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

    private static List<(string Tag, List<string> Layouts)> TwoLanguages() =>
    [
        ("en-GB", ["0809:00000809"]),
        ("fr-FR", ["040C:0000040C", "0409:00000409"]),
    ];

    [Fact]
    public void ReportsThisPc()
    {
        var report = EverydaySettingsCollector.Collect("united states-international");

        Assert.False(string.IsNullOrEmpty(report.Time.TimeZone));
        Assert.Matches(@"^[+-]\d\d:\d\d$", report.Time.UtcOffset);
        Assert.NotEmpty(report.Keyboard.Languages);
        Assert.Contains(report.Keyboard.Matches!, l => l.Id == "0409:00020409");
    }

    [Fact]
    public void ReportsOnlyAPauseThatHasNotEnded()
    {
        var now = new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal("2026-12-02 10:00 UTC", EverydaySettingsCollector.PausedUntil("2026-12-02T10:00:00Z", now));
        Assert.Null(EverydaySettingsCollector.PausedUntil("2026-11-01T10:00:00Z", now));
        Assert.Null(EverydaySettingsCollector.PausedUntil(null, now));
    }

    [Theory]
    [InlineData("0409:00020409", true)]
    [InlineData("0411:{03B5835F-F03C-411B-9CE2-AA23E1171E36}{A76C93D9-5523-4E90-AAFA-4DB112F9AC76}", true)]
    [InlineData("CachedLanguageName", false)]
    public void RecognisesKeyboardIds(string name, bool expected) => Assert.Equal(expected, EverydaySettingsCollector.IsLayoutId(name));

    [Fact]
    public void ExplainsAutomaticTimeZoneWithoutLocation()
    {
        var findings = EverydaySettingsCollector.Findings(
            new UpdateSettings { RestartPending = true },
            new TimeSettings { AutomaticTimeZone = true, AutomaticTime = true, LocationAccess = "Deny" },
            new KeyboardSettings());

        Assert.Contains(findings, f => f.Contains("location access is off", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("updates.restart-notifications.enable", StringComparison.Ordinal));
    }

    [Fact]
    public void AddsANewLanguageAtTheEnd()
    {
        var plan = KeyboardLayoutCommand.Plan(TwoLanguages(), "Add", "de-de", null);

        Assert.Equal(["en-GB", "fr-FR", "de-DE"], plan.Select(l => l.Tag));
        Assert.Empty(plan[2].Layouts); // Windows' default keyboard for German
    }

    [Fact]
    public void AddsAKeyboardToALanguageItHas()
    {
        var plan = KeyboardLayoutCommand.Plan(TwoLanguages(), "Add", "en-GB", "0409:00020409");

        Assert.Equal(["0809:00000809", "0409:00020409"], plan[0].Layouts);
        Assert.Throws<InvalidOperationException>(() => KeyboardLayoutCommand.Plan(TwoLanguages(), "Add", "fr-FR", "0409:00000409"));
        Assert.Throws<InvalidOperationException>(() => KeyboardLayoutCommand.Plan(TwoLanguages(), "Add", "en-GB", null));
    }

    [Fact]
    public void RemovingALanguagesLastKeyboardRemovesTheLanguage()
    {
        var plan = KeyboardLayoutCommand.Plan([("en-GB", ["0809:00000809"]), ("fr-FR", ["040C:0000040C"])], "Remove", null, "040c:0000040c");

        Assert.Equal(["en-GB"], plan.Select(l => l.Tag));
    }

    [Fact]
    public void NeverRemovesTheDisplayLanguagesLastKeyboardOrTheOnlyOne()
    {
        var first = Assert.Throws<InvalidOperationException>(() => KeyboardLayoutCommand.Plan(TwoLanguages(), "Remove", null, "0809:00000809"));
        Assert.Contains("display language", first.Message, StringComparison.Ordinal);

        var only = Assert.Throws<InvalidOperationException>(() => KeyboardLayoutCommand.Plan([("en-GB", ["0809:00000809"])], "Remove", null, "0809:00000809"));
        Assert.Contains("only keyboard", only.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0409")]
    [InlineData("0409:0002040")]
    [InlineData("0409:00020409; x")]
    public void RefusesMalformedKeyboardIds(string layout) =>
        Assert.Throws<InvalidOperationException>(() => KeyboardLayoutCommand.CheckLayout(layout));

    [Theory]
    [InlineData("en-US' -Force")]
    [InlineData("xx-QQ")]
    public void RefusesUnknownLanguages(string tag) =>
        Assert.Throws<InvalidOperationException>(() => KeyboardLayoutCommand.CheckLanguage(tag));

    [Theory]
    [InlineData("ja", "ja-JP", true)]
    [InlineData("zh-Hans-CN", "zh-CN", true)]
    [InlineData("zh-Hans-CN", "zh-TW", false)]
    [InlineData("sr-Latn-RS", "sr-Cyrl-RS", false)]
    [InlineData("en-GB", "en-US", false)]
    public void KnowsALanguageThatWindowsRenamed(string listed, string asked, bool same)
    {
        Assert.Equal(same, KeyboardLayoutCommand.SameLanguage(listed, asked));
        Assert.Equal(same ? 1 : 2, KeyboardLayoutCommand.Plan([(listed, [])], "Add", asked, "0409:00000409").Count);
    }

    [Fact]
    public void RefusesRemovingAKeyboardThatIsNotThereBeforeAnythingChanges()
    {
        // Runs Windows' language list commands in the engine's session, through Edit-KeyboardLayout -Check.
        var run = Engine().Run("keyboard.layout.remove", new Dictionary<string, string> { ["layout"] = "0425:00000425" }, new RunRequest { Approved = true });

        Assert.Equal(Outcomes.PreconditionFailed, run.Outcome);
        Assert.True(run.Error!.Contains("isn't in the language list", StringComparison.Ordinal), run.Error);
    }

    [Fact]
    public void RefusesActiveHoursLongerThanWindowsAllows()
    {
        var run = Engine().Run("updates.active-hours.set", new Dictionary<string, string> { ["start"] = "6", ["end"] = "2" }, new RunRequest { Approved = true });

        Assert.Equal(Outcomes.PreconditionFailed, run.Outcome);
        Assert.True(run.Error!.Contains("at most 18", StringComparison.Ordinal), run.Error);
    }

    [Fact]
    public void RefusesAnUnknownTimeZone()
    {
        var run = Engine().Run("time.zone.set", new Dictionary<string, string> { ["id"] = "Mars Standard Time" }, new RunRequest { Approved = true });

        Assert.Equal(Outcomes.PreconditionFailed, run.Outcome);
        Assert.True(run.Error!.Contains("isn't a Windows time zone id", StringComparison.Ordinal), run.Error);
    }
    [Fact]
    public void ReadsASavedListWhetherHashtableOrObject()
    {
        var table = new System.Collections.Hashtable { ["tag"] = "en-GB", ["layouts"] = new object[] { "0809:00000809" } };
        var obj = new System.Management.Automation.PSObject();
        obj.Properties.Add(new System.Management.Automation.PSNoteProperty("tag", "fr-FR"));

        Assert.Equal("en-GB", KeyboardLayoutCommand.Field(table, "tag"));
        Assert.Equal("fr-FR", KeyboardLayoutCommand.Field(obj, "tag"));
        Assert.Null(KeyboardLayoutCommand.Field(obj, "layouts"));
    }

    [Fact]
    public void RestoresInputMethodsAsWindowsWroteThem()
    {
        const string Japanese = "0411:{03B5835F-F03C-411B-9CE2-AA23E1171E36}{A76C93D9-5523-4E90-AAFA-4DB112F9AC76}";

        Assert.Equal(Japanese, KeyboardLayoutCommand.CheckSaved(Japanese));
        Assert.Equal("0409:00020409", KeyboardLayoutCommand.CheckSaved("0409:00020409"));
        Assert.Throws<InvalidOperationException>(() => KeyboardLayoutCommand.CheckSaved("0411:{x}"));
    }
    [Fact]
    public void CapturesEachLanguageSeparately()
    {
        // The capture runs Windows' own language list command in the engine's session; it must list
        // languages one by one, as the registry does, or undo would put back a garbled list.
        using var session = new ScriptSession();
        var script = Path.Combine(Packs(), "keyboard", "actions", "keyboard.ps1");
        var captured = ScriptHost.ToJson(Assert.Single(session.Invoke(script, "GetLayouts", new Dictionary<string, object?>(), ["Get-WinUserLanguageList", "Edit-KeyboardLayout"])))!;

        var tags = captured["languages"]!.AsArray().Select(l => l!["tag"]!.ToString()).ToList();
        Assert.Equal(EverydaySettingsCollector.Languages().Select(l => l.Tag), tags);
        var layouts = captured["languages"]!.AsArray().SelectMany(l => l!["layouts"]!.AsArray().Select(t => t!.ToString())).Order().ToList();
        Assert.Equal(EverydaySettingsCollector.Languages().SelectMany(l => l.Layouts.Select(k => k.Id)).Order(), layouts);
    }
}
