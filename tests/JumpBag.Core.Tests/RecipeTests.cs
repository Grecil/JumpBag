using System.Text.Json;
using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;
using JumpBag.Engine.Recipes;
using JumpBag.Engine.Session;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>
/// Recipes: the YAML round trip, export from the journal, and drift and apply against a test action that sets a
/// value under HKCU\Software\JumpBagPlaceholder\Tests (removed afterwards).
/// </summary>
public sealed class RecipeTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly string root = Path.Combine(Path.GetTempPath(), "agent-recipe-tests", Guid.NewGuid().ToString("N"));
    private readonly string keyName = Guid.NewGuid().ToString("N");

    private string KeySubpath => $@"Software\JumpBagPlaceholder\Tests\{keyName}";
    private string KeyPath => $@"HKCU:\{KeySubpath}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(KeySubpath, throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ----- the file -----

    [Fact]
    public void RoundTripsThroughYaml()
    {
        var recipe = new Recipe
        {
            Title = "Dev box: it's mine",
            Description = "Two lines\nof description.",
            Steps =
            [
                new RecipeStep { Action = "dev.path.add", Params = new() { ["path"] = @"C:\tools\bin", ["scope"] = "yes", ["layout"] = "0409:00020409", ["note"] = " leading space" } },
                new RecipeStep { Action = "explorer.file-extensions.show" },
                new RecipeStep { Exec = ["winget", "install", "--id", "Git.Git", "-e"], Check = ["where.exe", "git"] },
                new RecipeStep { Ps = "Set-Content x 'a'\n  indented line\n\nafter a blank\n", CheckPs = "Test-Path x" },
                new RecipeStep { Ps = "no trailing newline" },
                new RecipeStep { Ps = " starts with a space\nand two lines" },
                new RecipeStep { Ps = "windows\r\nline ends" },
                new RecipeStep { Exec = ["cmd", "/c", "echo \"quoted\" and 'single' and\ttab"] },
                new RecipeStep { Exec = ["cmd", "/c", "echo", ""], Check = ["cmd", "/c", ""] }, // an empty argument is still one
            ],
        };

        var back = Recipe.Parse(recipe.ToYaml(), "test");

        Assert.Equal(recipe.Title, back.Title);
        Assert.Equal(recipe.Description, back.Description);
        Assert.Equal(recipe.Steps.Count, back.Steps.Count);
        for (var i = 0; i < recipe.Steps.Count; i++)
        {
            Assert.True(recipe.Steps[i].SameAs(back.Steps[i]), $"step {i + 1} differs");
            Assert.Equal(recipe.Steps[i].Check, back.Steps[i].Check);
            Assert.Equal(recipe.Steps[i].CheckPs, back.Steps[i].CheckPs);
        }
    }

    /// <summary>PowerShell also ends a string at a curly quote, and would run what follows it.</summary>
    [Theory]
    [InlineData("C:\\It's")]
    [InlineData("C:\\a\u2019; 'ran'; \u2018b")]
    [InlineData("\u201Ax\u201By")]
    public void AQuotedValueStaysOneValue(string value)
    {
        var result = JumpBag.Engine.Checkpoints.AreaFile.PowerShell($"$v = @({JumpBag.Engine.Checkpoints.AreaFile.Quote(value)}); [Console]::Write(\"$($v.Count) \" + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($v[0])))");
        Assert.Equal($"1 {Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(value))}", result!.Output.Trim());
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("ends with one\n")]
    [InlineData("ends with three\n\n\n")]
    [InlineData("windows\r\nlines\r\n")]
    [InlineData("\nstarts with one")]
    [InlineData("blank\n   \nline")]
    [InlineData("nothing but spaces at the end  ")]
    [InlineData("next line\u0085, line\u2028 and paragraph\u2029 separators")]
    [InlineData("\u001b[2K \u0000 \u007f \ufeff")]
    [InlineData("a, b] # c: {d} & *e !f %g @h `i |j >k")]
    [InlineData("\"double\" 'single' \\ back")]
    public void AnyTextComesBackAsItWas(string text)
    {
        var recipe = new Recipe
        {
            Title = text,
            Description = text,
            Steps =
            [
                new RecipeStep { Exec = ["cmd", text, "last"], Check = ["cmd", text, "last"] },
                new RecipeStep { Action = "a.b", Params = new() { ["value"] = text, [text] = "x" } },
                new RecipeStep { Ps = text + "x\n", CheckPs = text + "x" },
                new RecipeStep { Ps = "x" + text },
            ],
        };

        var back = Recipe.Parse(recipe.ToYaml(), "test");

        Assert.Equal(text, back.Title);
        Assert.Equal(text, back.Description);
        Assert.Equal(recipe.Steps[0].Exec, back.Steps[0].Exec);
        Assert.Equal(recipe.Steps[0].Check, back.Steps[0].Check);
        Assert.Equal(recipe.Steps[1].Params, back.Steps[1].Params);
        Assert.Equal(recipe.Steps[2].Ps, back.Steps[2].Ps);
        Assert.Equal(recipe.Steps[2].CheckPs, back.Steps[2].CheckPs);
        Assert.Equal(recipe.Steps[3].Ps, back.Steps[3].Ps);

        // Commented out, none of it may escape the comment.
        foreach (var step in recipe.Steps)
            (step.Commented, step.Note) = (true, text);
        Assert.Empty(Recipe.Parse(recipe.ToYaml(), "test").Steps);
    }

    [Fact]
    public void CommentedOutStepsAreNotSteps()
    {
        var recipe = new Recipe
        {
            Title = "t",
            Steps = [new RecipeStep { Exec = ["whoami"], Commented = true, Note = "only looked?" }, new RecipeStep { Action = "a.b.c" }],
        };

        var yaml = recipe.ToYaml();
        Assert.Contains("  # - exec: [whoami]", yaml);
        var back = Recipe.Parse(yaml, "test");
        Assert.Equal("a.b.c", Assert.Single(back.Steps).Action);
        Assert.Empty(Recipe.Parse(new Recipe { Title = "t", Steps = [new RecipeStep { Exec = ["x"], Commented = true }] }.ToYaml(), "test").Steps);
    }

    [Theory]
    [InlineData("format: 1\nsteps:\n  - action: a.b\n    exec: [x]\n", "exactly one of action, exec or ps")]
    [InlineData("format: 1\nsteps:\n  - {}\n", "exactly one of action, exec or ps")]
    [InlineData("format: 1\nsteps:\n  - exec: []\n", "exec is a list")]
    [InlineData("format: 1\nsteps:\n  - exec: ['', a]\n", "exec is a list")]
    [InlineData("format: 1\nsteps:\n  - exec: [x]\n    check: ['']\n", "check is a list")]
    [InlineData("format: 1\nsteps:\n  - exec: [x]\n    check: []\n", "check is a list")]
    [InlineData("format: 1\nsteps:\n  - ps: x\n    check_ps: ' '\n", "check_ps is empty")]
    [InlineData("format: 1\nsteps:\n  - exec: [x]\n    params: { a: b }\n", "params go with an action")]
    [InlineData("format: 1\nsteps:\n  - action: a.b\n    check: [x]\n", "an action checks itself")]
    [InlineData("format: 1\nsteps:\n  - ps: x\n    check: [y]\n    check_ps: z\n", "not both")]
    [InlineData("format: 2\nsteps: []\n", "format 2")]
    [InlineData("format: 1\nstepz: []\n", "line")]
    [InlineData("format: 1\nsteps:\n  - ps: x\n    ps: y\n", "recipe.yaml, line 4: Encountered duplicate key ps")]
    [InlineData("format: 1\nsteps:\n  - action: a.b.c\n    params: { name: x, name: y }\n", "uplicate key")]
    public void RefusesBadRecipes(string yaml, string expected)
    {
        var error = Assert.Throws<RecipeException>(() => Recipe.Parse(yaml, "recipe.yaml"));
        Assert.Contains(expected, error.Message);
    }

    // ----- sources -----

    [Theory]
    [InlineData("https://github.com/someone/dotfiles", true)]
    [InlineData("git@github.com:someone/dotfiles.git", true)]
    [InlineData("file:///C:/recipes/mine", true)]
    [InlineData("someone/dotfiles.git", true)]
    [InlineData(@"C:\definitely\not\here", false)]
    [InlineData("my-recipe", false)]
    public void TellsGitUrlsFromFolders(string source, bool git) => Assert.Equal(git, RecipeSource.IsGit(source));

    [Fact]
    public void ClonesIntoAShortFolderNamedForTheRepository()
    {
        Assert.Contains(@"\github.com_someone_dotfiles-", RecipeSource.CloneFolder("https://github.com/someone/dotfiles.git"), StringComparison.Ordinal);
        Assert.Equal(RecipeSource.CloneFolder("git@github.com:someone/dotfiles.git"), RecipeSource.CloneFolder("git@github.com:someone/dotfiles"));

        var longUrl = "https://example.com/" + string.Join('/', Enumerable.Repeat("a-rather-long-segment", 8)) + "/recipe";
        var name = Path.GetFileName(RecipeSource.CloneFolder(longUrl));
        Assert.True(name.Length <= 49, name);
        Assert.EndsWith("_recipe-" + name[^8..], name);
        Assert.NotEqual(name, Path.GetFileName(RecipeSource.CloneFolder(longUrl + "2")));
    }

    [Theory]
    [InlineData("https://git.example.com/a_b/c", "https://git.example.com/a/b_c")]
    [InlineData("https://git.example.com:8080/a/b", "https://git.example.com/8080/a/b")]
    [InlineData("https://git.example.com/a~b", "https://git.example.com/a+b")]
    [InlineData("https://git.example.com/a:b/c", "https://git.example.com/a/b/c")]
    [InlineData("https://git.example.com/a/b.", "https://git.example.com/a/b")]
    [InlineData("https://git.example.com/Org/Repo", "https://git.example.com/org/repo")]
    [InlineData("https://git.example.com/a/b", "http://git.example.com/a/b")]
    [InlineData("file:///C:/foo/bar", "https://C/foo/bar")]
    public void TwoRepositoriesNeverShareAFolder(string one, string other) =>
        Assert.NotEqual(RecipeSource.CloneFolder(one), RecipeSource.CloneFolder(other), StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void AParameterWithoutAValueIsAProblemNotACrash()
    {
        var ex = Assert.Throws<RecipeException>(() => Recipe.Parse("format: 1\nsteps:\n  - action: a.b.c\n    params: { name: }\n", "recipe.yaml"));

        Assert.Contains("step 1: name has no value", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyRefusesAGitRecipeNeverShown()
    {
        var previous = Environment.GetEnvironmentVariable("JUMPBAG_RECIPES");
        Environment.SetEnvironmentVariable("JUMPBAG_RECIPES", Path.Combine(root, "cache"));
        try
        {
            var error = Assert.Throws<RecipeException>(() => RecipeSource.Open("https://example.invalid/never/fetched.git", fetch: false));
            Assert.Contains("recipe show", error.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("JUMPBAG_RECIPES", previous);
        }
    }

    // ----- export -----

    private static JournalEntry Entry(string id, int minute, string action, Dictionary<string, string>? parameters = null, string outcome = Outcomes.Committed, bool irreversible = false, string? undoOf = null, string? undoneBy = null) => new()
    {
        Id = id,
        ActionId = action,
        Started = T0.AddMinutes(minute),
        Outcome = outcome,
        Irreversible = irreversible,
        UndoOf = undoOf,
        UndoneBy = undoneBy,
        Parameters = parameters ?? [],
    };

    private static JournalEntry Exec(string id, int minute, string[] argv, string outcome = Outcomes.Committed) =>
        Entry(id, minute, ExecRunner.ActionId, new() { ["command"] = string.Join(' ', argv), ["argv"] = JsonSerializer.Serialize(argv) }, outcome, irreversible: true);

    [Fact]
    public void ExportsSettingsStillInPlaceAndLeavesOutTheRest()
    {
        var (catalog, _, _, _) = Setup();
        var entries = new[]
        {
            Entry("set", 1, "test.flag.set", new() { ["value"] = "1" }),
            Entry("undone", 2, "test.flag.set", new() { ["value"] = "2" }, undoneBy: "undo-2"),
            Entry("undo-2", 3, "test.flag.set", outcome: Outcomes.Undone, undoOf: "undone"),
            Entry("refused", 4, "test.flag.set", new() { ["value"] = "3" }, outcome: Outcomes.Refused),
            Entry("rolled-back", 5, "test.flag.set", new() { ["value"] = "4" }, outcome: Outcomes.RolledBack),
            Entry("pause", 6, "test.pause.set"),
            Entry("cleanup", 7, "gone.cleanup.run", irreversible: true),
            Entry("again", 8, "test.flag.set", new() { ["value"] = "1" }), // the same as "set": once, here
        };

        var result = RecipeExport.Export(entries, catalog, new ExportOptions("t"));

        var step = Assert.Single(result.Recipe.Steps);
        Assert.Equal("test.flag.set", step.Action);
        Assert.Equal("1", step.Params["value"]);
        Assert.Equal(["undone", "pause", "cleanup"], result.LeftOut.Select(l => l.Entry.Id));
        Assert.Contains("temporary", result.LeftOut[1].Why);
        Assert.Contains("one-off", result.LeftOut[2].Why);
    }

    [Fact]
    public void ExportLeavesOutARollbackToACheckpoint()
    {
        var (catalog, _, _, _) = Setup();
        var entries = new[]
        {
            Entry("set", 1, "test.flag.set", new() { ["value"] = "1" }),
            Entry("rollback", 2, TimeMachine.RollbackActionId),
        };

        var result = RecipeExport.Export(entries, catalog, new ExportOptions("t"));

        Assert.Equal("test.flag.set", Assert.Single(result.Recipe.Steps).Action);
        Assert.Equal("rollback", Assert.Single(result.LeftOut).Entry.Id);
    }

    [Fact]
    public void ExportLeavesOutACommandWhoseArgumentsTheJournalLacks()
    {
        var (catalog, _, _, _) = Setup();
        var entry = Entry("old", 1, ExecRunner.ActionId, new() { ["command"] = "cmd /c echo x" }, irreversible: true);

        var result = RecipeExport.Export([entry], catalog, new ExportOptions("t"));

        Assert.Empty(result.Recipe.Steps);
        Assert.Contains("doesn't say what it ran", Assert.Single(result.LeftOut).Why, StringComparison.Ordinal);
    }

    [Fact]
    public void DropsAnEarlierValueALaterRunReplaced()
    {
        var (catalog, _, _, _) = Setup();
        var entries = new[]
        {
            Entry("first", 1, "test.flag.set", new() { ["value"] = "1" }),
            Entry("second", 2, "test.flag.set", new() { ["value"] = "2" }),
        };

        // Without a way to check, both stay; with one, the value that isn't in place goes.
        Assert.Equal(2, RecipeExport.Export(entries, catalog, new ExportOptions("t")).Recipe.Steps.Count);
        var result = RecipeExport.Export(entries, catalog, new ExportOptions("t", InPlace: s => s.Params["value"] == "2"));
        Assert.Equal("2", Assert.Single(result.Recipe.Steps).Params["value"]);
        Assert.Contains("superseded", Assert.Single(result.LeftOut).Why);

        // Both in place (two different paths added, say): both stay. Can't tell: both stay.
        Assert.Equal(2, RecipeExport.Export(entries, catalog, new ExportOptions("t", InPlace: _ => true)).Recipe.Steps.Count);
        Assert.Equal(2, RecipeExport.Export(entries, catalog, new ExportOptions("t", InPlace: _ => null)).Recipe.Steps.Count);
    }

    [Fact]
    public void KeepsASettingThatChangedBackWhenALaterRunChangedAnotherOne()
    {
        var (catalog, _, _, _) = Setup();
        var entries = new[]
        {
            Entry("a", 1, "test.entry.add", new() { ["entry"] = "A" }),
            Entry("b", 2, "test.entry.add", new() { ["entry"] = "B" }),
        };

        // A was removed since (Windows, or the user in Settings); B is still there. A later run added something
        // else, so A wasn't replaced: it stays in the recipe, where drift reports it.
        var result = RecipeExport.Export(entries, catalog, new ExportOptions("t", InPlace: s => s.Params["entry"] == "B"));

        Assert.Equal(["A", "B"], result.Recipe.Steps.Select(s => s.Params["entry"]));
        Assert.Empty(result.LeftOut);
    }

    [Fact]
    public void ExportCommentsOutSettingsNoLongerInPlace()
    {
        var (catalog, _, _, _) = Setup();
        var entries = new[]
        {
            Entry("superseded", 1, "test.flag.set", new() { ["value"] = "1" }),
            Entry("current", 2, "test.flag.set", new() { ["value"] = "2" }),
            Entry("reverted", 3, "test.entry.add", new() { ["entry"] = "A" }),
        };

        var result = RecipeExport.Export(entries, catalog, new ExportOptions("t", InPlace: s => s.Action == "test.flag.set" && s.Params["value"] == "2"));

        Assert.Equal("superseded", Assert.Single(result.LeftOut).Entry.Id);
        Assert.Equal(2, result.Recipe.Steps.Count);
        var active = Assert.Single(result.Recipe.Steps, s => s.Action == "test.flag.set");
        Assert.False(active.Commented);
        var commented = Assert.Single(result.Recipe.Steps, s => s.Action == "test.entry.add");
        Assert.True(commented.Commented);
        Assert.Contains("isn't in place", commented.Note, StringComparison.Ordinal);
        Assert.Contains("a boot change before its restart", commented.Note, StringComparison.Ordinal); // not only "rolled back"
    }

    [Fact]
    public void TheSettingKeySaysWhichRunsChangedTheSameSetting()
    {
        var (catalog, _, _, _) = Setup();
        var entries = new[]
        {
            Entry("a1", 1, "test.named.set", new() { ["name"] = "A", ["value"] = "1" }),
            Entry("b1", 2, "test.named.set", new() { ["name"] = "B", ["value"] = "1" }),
            Entry("a2", 3, "test.named.set", new() { ["name"] = "A", ["value"] = "2" }),
            Entry("c1", 4, "test.named.set", new() { ["name"] = "C", ["value"] = "1" }),
            Entry("d1", 5, "test.named.set", new() { ["name"] = "D", ["value"] = "1" }),
        };

        // A=1 was replaced by A=2. C changed back since; D, set after it, is another value, so C stays.
        var result = RecipeExport.Export(entries, catalog, new ExportOptions("t", InPlace: s => !(s.Params["name"] is "A" or "C" && s.Params["value"] == "1")));

        Assert.Equal(["B", "A", "C", "D"], result.Recipe.Steps.Select(s => s.Params["name"]));
        Assert.Equal("a1", Assert.Single(result.LeftOut).Entry.Id);
        Assert.Contains("superseded", result.LeftOut[0].Why);
    }

    [Fact]
    public void TwoSpellingsOfARegistryKeyAreTheSameSetting()
    {
        // The real action: the registry pack accepts HKCU\, HKCU:\ and HKEY_CURRENT_USER\, any case, / for \ and a
        // trailing \, so these two runs changed one value, and the first was replaced.
        var catalog = ActionCatalog.Load(RepoPacks());
        static Dictionary<string, string> Flag(string path, string value) => new() { ["path"] = path, ["name"] = "Flag", ["type"] = "DWord", ["value"] = value };
        var entries = new[]
        {
            Entry("old", 1, "registry.user-value.set", Flag(@"HKEY_CURRENT_USER/Software/X/", "1")),
            Entry("new", 2, "registry.user-value.set", Flag(@"hkcu:\Software\x", "2")),
        };

        var result = RecipeExport.Export(entries, catalog, new ExportOptions("t", InPlace: s => s.Params["value"] == "2"));

        Assert.Equal("2", Assert.Single(result.Recipe.Steps).Params["value"]);
        Assert.Contains("superseded", Assert.Single(result.LeftOut).Why);
    }

    private static string RepoPacks() => Path.Combine(Repo.Root, "packs");

    [Fact]
    public void ExportsCommandsCommentedOutUnlessAsked()
    {
        var (catalog, _, _, _) = Setup();
        var entries = new[]
        {
            Exec("look", 1, ["whoami.exe", "/groups"]),
            Exec("failed", 2, ["winget", "install", "x"], Outcomes.Failed),
            Exec("self", 3, [@"C:\Tools\jumpbag.exe", "run", "a.b"]),
            Exec("ps", 4, ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "Set-Thing 1"]),
        };

        var commented = RecipeExport.Export(entries, catalog, new ExportOptions("t"));
        Assert.All(commented.Recipe.Steps, s => Assert.True(s.Commented));
        Assert.Equal(["failed", "self"], commented.LeftOut.Select(l => l.Entry.Id));

        var included = RecipeExport.Export(entries, catalog, new ExportOptions("t", IncludeCommands: true));
        Assert.Equal(2, included.Recipe.Steps.Count);
        Assert.False(included.Recipe.Steps[0].Commented);
        Assert.Equal(["whoami.exe", "/groups"], included.Recipe.Steps[0].Exec);
        Assert.Equal("Set-Thing 1", included.Recipe.Steps[1].Ps); // exec --ps comes back as a script
    }

    [Fact]
    public void SaysWhichFolderACommandRanIn()
    {
        var (catalog, _, _, _) = Setup();
        var command = Exec("cmd", 1, ["cmd.exe", "/c", "echo one\necho two"]);
        command.Parameters["directory"] = @"D:\work\site";

        var recipe = RecipeExport.Export([command], catalog, new ExportOptions("t", IncludeCommands: true)).Recipe;

        Assert.Contains(@"D:\work\site", Assert.Single(recipe.Steps).Note);
        Assert.Equal(["cmd.exe", "/c", "echo one\necho two"], Assert.Single(Recipe.Parse(recipe.ToYaml(), "test").Steps).Exec);
    }

    [Fact]
    public void AStepAnotherRecipeRanComesBackWithItsFolderAsRecipe()
    {
        var (catalog, engine, journal, folder) = Setup();
        var other = new RecipeRunner(catalog, journal, engine, folder);
        var (program, arguments) = other.Command(new RecipeStep { Ps = "Copy-Item (Join-Path $Recipe 'a.txt') ~" });
        var script = Exec("ps", 1, [program, .. arguments]);
        var (exeProgram, exeArguments) = other.Command(new RecipeStep { Exec = ["cmd.exe", "/c", @"type {recipe}\a.txt"] });
        var command = Exec("exe", 2, [exeProgram, .. exeArguments]);
        foreach (var entry in new[] { script, command })
        {
            entry.RequestedBy = "recipe";
            entry.Parameters["directory"] = folder;
        }

        var steps = RecipeExport.Export([script, command], catalog, new ExportOptions("t", IncludeCommands: true)).Recipe.Steps;

        Assert.Equal("Copy-Item (Join-Path $Recipe 'a.txt') ~", steps[0].Ps);
        Assert.Equal(["cmd.exe", "/c", @"type {recipe}\a.txt"], steps[1].Exec);
        Assert.All(steps, s => Assert.Contains(folder, s.Note));
    }

    [Fact]
    public void CarriesTheScriptACommandRan()
    {
        var (catalog, _, _, _) = Setup();
        var scripts = Path.Combine(root, "elsewhere");
        Directory.CreateDirectory(scripts);
        File.WriteAllText(Path.Combine(scripts, "tweak.ps1"), "Set-Thing 2");
        var entry = Exec("file", 1, ["powershell.exe", "-File", "tweak.ps1", "-Fast"]);
        entry.Parameters["directory"] = scripts;

        var folder = Path.Combine(root, "recipe");
        var result = RecipeExport.Export([entry], catalog, new ExportOptions("t", folder, IncludeCommands: true));

        Assert.Equal(["powershell.exe", "-File", @"{recipe}\scripts\tweak.ps1", "-Fast"], Assert.Single(result.Recipe.Steps).Exec);
        var copied = Assert.Single(result.Scripts);
        Assert.Equal(Path.Combine(scripts, "tweak.ps1"), copied.From);
        Assert.Equal(Path.Combine(folder, "scripts", "tweak.ps1"), copied.To);
    }

    // ----- drift and apply -----

    private (ActionCatalog Catalog, TransactionEngine Engine, Journal Journal, string Folder) Setup()
    {
        var pack = Path.Combine(root, "packs", "test");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "tests", "flag.Tests.ps1"), "Describe 'x' { }");
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flag.set.yaml"), $"""
            id: test.flag.set
            version: 1.0.0
            title: Set a test flag
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Out-Null]
            params:
              value:
                type: string
                required: true
            setting_key: []
            capture:
              - registry_value: {"{"} path: '{KeyPath}', name: Flag {"}"}
            apply: flag.ps1#Apply
            verify:
              - registry_value_equals: {"{"} path: '{KeyPath}', name: Flag, value: $value {"}"}
            rollback: flag.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "pause.set.yaml"), """
            id: test.pause.set
            version: 1.0.0
            title: Pause something
            tier: auto-undo
            elevation: none
            reboot: none
            recipe: temporary
            touches: [registry]
            commands: [Test-Path]
            capture:
              - script: flag.ps1#Nothing
            apply: flag.ps1#Nothing
            verify:
              - script: flag.ps1#Nothing
            rollback: flag.ps1#Nothing
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "entry.add.yaml"), """
            id: test.entry.add
            version: 1.0.0
            title: Add an entry to a list
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path]
            params:
              entry:
                type: string
                required: true
            capture:
              - script: flag.ps1#Nothing
            apply: flag.ps1#Nothing
            verify:
              - script: flag.ps1#Nothing
            rollback: flag.ps1#Nothing
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "named.set.yaml"), """
            id: test.named.set
            version: 1.0.0
            title: Set a named value
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path]
            params:
              name:
                type: string
                required: true
              value:
                type: string
                required: true
            setting_key: [name]
            capture:
              - script: flag.ps1#Nothing
            apply: flag.ps1#Nothing
            verify:
              - script: flag.ps1#Nothing
            rollback: flag.ps1#Nothing
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "needs.set.yaml"), $"""
            id: test.needs.set
            version: 1.0.0
            title: Needs a key this PC doesn't have
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path]
            preconditions:
              - registry_key_exists: {"{"} path: '{KeyPath}\Missing' {"}"}
            capture:
              - script: flag.ps1#Nothing
            apply: flag.ps1#Nothing
            verify:
              - registry_value_equals: {"{"} path: '{KeyPath}', name: Never, value: '1' {"}"}
            rollback: flag.ps1#Nothing
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "flag.ps1"), $$"""
            function Apply {
                param([string] $Value)
                if (-not (Test-Path -Path '{{KeyPath}}')) { New-Item -Path '{{KeyPath}}' -Force | Out-Null }
                Set-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -Value $Value
            }
            function Rollback { param([hashtable] $Captured) Remove-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -ErrorAction SilentlyContinue }
            function Nothing { return $true }
            """);

        var catalog = ActionCatalog.Load(Path.Combine(root, "packs"));
        Assert.True(catalog.Problems.Count == 0, string.Join(Environment.NewLine, catalog.Problems));
        var journal = new Journal(Path.Combine(root, "journal"));
        var folder = Path.Combine(root, "recipe");
        Directory.CreateDirectory(folder);
        return (catalog, new TransactionEngine(catalog, journal, TestEngineOptions.Safe()), journal, folder);
    }

    private RecipeRunner Runner(out Journal journal)
    {
        var (catalog, engine, j, folder) = Setup();
        journal = j;
        return new RecipeRunner(catalog, j, engine, folder);
    }

    private static RecipeStep Flag(string value) => new() { Action = "test.flag.set", Params = new() { ["value"] = value } };

    [Fact]
    public void TellsWhatIsInPlace()
    {
        var runner = Runner(out _);
        var steps = new[]
        {
            Flag("1"),
            new RecipeStep { Action = "no.such.action" },
            new RecipeStep { Action = "test.pause.set" },
            new RecipeStep { Exec = ["cmd.exe", "/c", "exit 0"], Check = ["cmd.exe", "/c", "exit 0"] },
            new RecipeStep { Exec = ["cmd.exe", "/c", "exit 0"], Check = ["cmd.exe", "/c", "exit 1"] },
            new RecipeStep { Ps = "1", CheckPs = "$false" },
            new RecipeStep { Ps = "1", CheckPs = "Write-Output 'noise'; $true" },
            new RecipeStep { Ps = "1" },
        };

        var states = runner.Drift(new Recipe { Steps = [.. steps] }).Select(s => s.State).ToList();

        Assert.Equal([StepState.Drifted, StepState.Error, StepState.Unknown, StepState.InPlace, StepState.Drifted, StepState.Drifted, StepState.InPlace, StepState.Unknown], states);
    }

    [Fact]
    public void AppliesWhatIsNotInPlaceAndSkipsWhatIs()
    {
        var runner = Runner(out var journal);
        var marker = Path.Combine(root, "recipe", "marker.txt");
        var recipe = new Recipe
        {
            Title = "t",
            Steps =
            [
                Flag("5"),
                new RecipeStep { Ps = "Set-Content -Path (Join-Path $Recipe 'marker.txt') -Value made", CheckPs = "Test-Path (Join-Path $Recipe 'marker.txt')" },
            ],
        };

        var first = runner.Apply(recipe, "test", keepGoing: false, _ => { });

        Assert.Equal([StepResults.Applied, StepResults.Applied], first.Select(o => o.Result));
        Assert.Equal("5", Registry.GetValue($@"HKEY_CURRENT_USER\{KeySubpath}", "Flag", null));
        Assert.True(File.Exists(marker));
        var entries = journal.List(10);
        Assert.Contains(entries, e => e.ActionId == "test.flag.set" && e.Outcome == Outcomes.Committed && e.RequestedBy == "recipe" && e.Reason == "test");
        Assert.Contains(entries, e => e.ActionId == ExecRunner.ActionId && e.Outcome == Outcomes.Committed);

        var second = runner.Apply(recipe, "test", keepGoing: false, _ => { });
        Assert.Equal([StepResults.InPlace, StepResults.InPlace], second.Select(o => o.Result));
        Assert.Equal(entries.Count, journal.List(10).Count); // nothing ran
    }

    [Fact]
    public void StopsAtTheFirstFailureUnlessToldToKeepGoing()
    {
        var runner = Runner(out _);
        var recipe = new Recipe
        {
            Title = "t",
            Steps = [new RecipeStep { Exec = ["cmd.exe", "/c", "exit 3"] }, Flag("6")],
        };

        var stopped = runner.Apply(recipe, "test", keepGoing: false, _ => { });
        Assert.Equal([StepResults.Failed, StepResults.NotRun], stopped.Select(o => o.Result));
        Assert.Contains("exit code 3", stopped[0].Detail);
        Assert.Null(Registry.GetValue($@"HKEY_CURRENT_USER\{KeySubpath}", "Flag", null));

        var kept = runner.Apply(recipe, "test", keepGoing: true, _ => { });
        Assert.Equal([StepResults.Failed, StepResults.Applied], kept.Select(o => o.Result));
    }

    [Fact]
    public void AStepItsOwnActionRefusesIsSkippedAndTheRestRun()
    {
        var runner = Runner(out _);
        var outcomes = runner.Apply(new Recipe { Title = "t", Steps = [new RecipeStep { Action = "test.needs.set" }, Flag("7")] }, "test", keepGoing: false, _ => { });

        Assert.Equal([StepResults.Skipped, StepResults.Applied], outcomes.Select(o => o.Result));
        Assert.Contains("Missing", outcomes[0].Detail);
    }

    [Fact]
    public void DriftDoesntRunACheckThatWouldChangeSomething()
    {
        var runner = Runner(out _);
        var marker = Path.Combine(root, "check-ran.txt");
        // A check that would set test signing (a boot hazard), and writes a marker first if it runs at all.
        var step = new RecipeStep { Ps = "1", CheckPs = $"Set-Content -Path '{marker}' -Value ran; bcdedit.exe /set '{{current}}' testsigning on" };

        Assert.NotEmpty(runner.CheckHazards(step));
        var status = Assert.Single(runner.Drift(new Recipe { Steps = [step] }));
        Assert.Equal(StepState.Unknown, status.State);
        Assert.Contains("wasn't run", status.Detail);
        Assert.False(File.Exists(marker));
        Assert.Empty(runner.CheckHazards(new RecipeStep { Ps = "1", CheckPs = @"Test-Path C:\" }));
    }

    [Fact]
    public void ACommandWhoseCheckStillFailsHasFailed()
    {
        var runner = Runner(out _);
        var outcome = Assert.Single(runner.Apply(new Recipe { Title = "t", Steps = [new RecipeStep { Exec = ["cmd.exe", "/c", "exit 0"], Check = ["cmd.exe", "/c", "exit 1"] }] }, "test", false, _ => { }));
        Assert.Equal(StepResults.Failed, outcome.Result);
        Assert.Contains("check still fails", outcome.Detail);
    }

    [Fact]
    public void CommandsFindTheRecipeFolder()
    {
        var runner = Runner(out _);
        var (program, arguments) = runner.Command(new RecipeStep { Exec = ["powershell.exe", "-File", @"{recipe}\scripts\a.ps1"] });
        Assert.Equal("powershell.exe", program);
        Assert.Equal(Path.Combine(root, "recipe") + @"\scripts\a.ps1", arguments[1]);
        Assert.StartsWith("$Recipe = '", runner.Command(new RecipeStep { Ps = "x" }).Arguments[^1]);
    }
}
