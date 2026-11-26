using JumpBag.Core.Service;
using JumpBag.Engine;
using Microsoft.Win32;

namespace JumpBag.Core.Tests;

/// <summary>jumpbag undo --since: the range across both journals, newest first, one approval, and stopping at a failure.</summary>
public sealed class GroupUndoTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static JournalEntry Entry(string id, int minute, string outcome = Outcomes.Committed, bool irreversible = false, string? undoOf = null, string? undoneBy = null, string tier = "auto-undo") => new()
    {
        Id = id,
        ActionId = "demo.flag.set",
        Started = T0.AddMinutes(minute),
        Outcome = outcome,
        Irreversible = irreversible,
        UndoOf = undoOf,
        UndoneBy = undoneBy,
        Tier = tier,
    };

    // ----- the plan -----

    [Fact]
    public void InterleavesBothJournalsNewestFirst()
    {
        var user = new[] { Entry("u1", 1), Entry("u3", 3), Entry("u5", 5) };
        var machine = new[] { Entry("m2", 2), Entry("m4", 4) };

        var plan = GroupUndo.Plan("u1", user, machine);

        Assert.Null(plan.Error);
        Assert.Equal(["u5", "m4", "u3", "m2", "u1"], plan.ToUndo.Select(i => i.Entry.Id));
        Assert.Equal(JournalSide.Machine, plan.ToUndo[1].Side);
    }

    [Fact]
    public void StartsAtTheNamedChangeEvenInTheOtherJournal()
    {
        var plan = GroupUndo.Plan("m2", [Entry("u1", 1), Entry("u3", 3)], [Entry("m2", 2)]);

        Assert.Equal(["u3", "m2"], plan.ToUndo.Select(i => i.Entry.Id));
    }

    [Fact]
    public void LeavesOutUndosUndoneAndUnfinishedChanges()
    {
        var user = new[]
        {
            Entry("a", 1),
            Entry("b", 2, undoneBy: "b-undo"),           // already undone
            Entry("b-undo", 3, Outcomes.Undone, undoOf: "b"),
            Entry("c", 4, Outcomes.RolledBack),           // never kept
            Entry("d", 5, Outcomes.Refused),
            Entry("e", 6),
        };

        Assert.Equal(["e", "a"], GroupUndo.Plan("a", user, null).ToUndo.Select(i => i.Entry.Id));
    }

    [Fact]
    public void ListsIrreversibleChangesWithoutUndoingThem()
    {
        var plan = GroupUndo.Plan("a", [Entry("a", 1), Entry("sfc", 2, irreversible: true), Entry("c", 3)], null);

        Assert.Equal(["c", "a"], plan.ToUndo.Select(i => i.Entry.Id));
        Assert.Equal("sfc", Assert.Single(plan.Irreversible).Entry.Id);
    }

    [Fact]
    public void ARangeCanStartAtATime()
    {
        var plan = GroupUndo.Plan(T0.AddMinutes(3).ToString("o"), [], [Entry("m2", 2), Entry("m4", 4)]);

        Assert.Equal(["m4"], plan.ToUndo.Select(i => i.Entry.Id));
    }

    [Theory]
    [InlineData("nope", "No change nope")]
    [InlineData("a-undo", "itself an undo")]
    public void SaysWhyThereIsNoPlan(string since, string error)
    {
        var plan = GroupUndo.Plan(since, [Entry("a", 1, undoneBy: "a-undo"), Entry("a-undo", 2, Outcomes.Undone, undoOf: "a")], null);

        Assert.Contains(error, plan.Error, StringComparison.Ordinal);
        Assert.Empty(plan.ToUndo);
    }

    [Fact]
    public void NothingLeftToUndoIsSaid() =>
        Assert.Contains("Nothing to undo", GroupUndo.Plan("a", [Entry("a", 1, undoneBy: "x")], null).Error, StringComparison.Ordinal);

    // ----- running it -----

    [Fact]
    public void StopsAtTheFirstFailureAndReportsWhatsLeft()
    {
        var plan = GroupUndo.Plan("a", [Entry("a", 1), Entry("b", 2), Entry("c", 3), Entry("d", 4)], null);
        var tried = new List<string>();

        var result = GroupUndo.Run(plan, item =>
        {
            tried.Add(item.Entry.Id);
            return item.Entry.Id == "c" ? (false, "rollback failed") : (true, "undone");
        });

        Assert.Equal(["d", "c"], tried); // nothing older is touched after the failure
        Assert.False(result.Complete);
        Assert.Equal(["d"], result.Undone.Select(i => i.Entry.Id));
        Assert.Equal("c", result.FailedAt!.Entry.Id);
        Assert.Equal(["b", "a"], result.Left.Select(i => i.Entry.Id));
    }

    // ----- end to end, through the engine: three changes to one value, undone as a group -----

    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-group-undo", Guid.NewGuid().ToString("N"));
    private readonly string keyName = Guid.NewGuid().ToString("N");
    private string KeyPath => $@"HKCU:\Software\JumpBagPlaceholder\GroupUndo\{keyName}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\JumpBagPlaceholder\GroupUndo\{keyName}", throwOnMissingSubKey: false);
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private (TransactionEngine Engine, Journal Journal) Setup()
    {
        var pack = Path.Combine(root, "packs", "test");
        Directory.CreateDirectory(Path.Combine(pack, "actions"));
        Directory.CreateDirectory(Path.Combine(pack, "tests"));
        File.WriteAllText(Path.Combine(pack, "pack.yaml"), "name: test\nversion: 0.1.0\ntitle: Test\nmaintainers: [tester]\nmin_windows_build: 19045\n");
        File.WriteAllText(Path.Combine(pack, "actions", "flag.set.yaml"), $$"""
            id: test.flag.set
            version: 1.0.0
            title: Set a test flag
            tier: auto-undo
            elevation: none
            reboot: none
            touches: [registry]
            commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Remove-Item, Out-Null]
            params:
              value:
                type: string
                required: true
            capture:
              - registry_value: { path: '{{KeyPath}}', name: Flag }
            apply: flag.ps1#Apply
            verify:
              - registry_value_equals: { path: '{{KeyPath}}', name: Flag, value: $value }
            rollback: flag.ps1#Rollback
            """);
        File.WriteAllText(Path.Combine(pack, "actions", "flag.ps1"), $$"""
            function Apply {
                param([string] $Value)
                if (-not (Test-Path -Path '{{KeyPath}}')) { New-Item -Path '{{KeyPath}}' -Force | Out-Null }
                Set-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -Value $Value
            }

            function Rollback {
                param([hashtable] $Captured)
                if ($Captured.ValueExists) { Set-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' -Value $Captured.Value; return }
                if (Test-Path -Path '{{KeyPath}}') { Remove-ItemProperty -Path '{{KeyPath}}' -Name 'Flag' }
            }
            """);
        File.WriteAllText(Path.Combine(pack, "tests", "flag.Tests.ps1"), "Describe 'x' { }");

        var catalog = ActionCatalog.Load(Path.Combine(root, "packs"));
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(root, "journal"));
        return (new TransactionEngine(catalog, journal, TestEngineOptions.Safe()), journal);
    }

    private object? Flag()
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"Software\JumpBagPlaceholder\GroupUndo\{keyName}");
        return key?.GetValue("Flag");
    }

    [Fact]
    public void UndoesAGroupForRealAndPutsBackTheFirstState()
    {
        var (engine, journal) = Setup();
        var first = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "one" }, new RunRequest());
        engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "two" }, new RunRequest());
        var third = engine.Run("test.flag.set", new Dictionary<string, string> { ["value"] = "three" }, new RunRequest());
        Assert.Equal("three", Flag());

        // The newest was already undone by itself: the group skips it and still ends where the first began.
        Assert.Equal(Outcomes.Undone, engine.Undo(third.Id, new RunRequest()).Outcome);
        var plan = GroupUndo.Plan(first.Id, journal.Since(first.Started.AddSeconds(-1)), null);
        Assert.Equal(2, plan.ToUndo.Count);

        var result = GroupUndo.Run(plan, item =>
        {
            var undo = engine.Undo(item.Entry.Id, new RunRequest());
            return (undo.Outcome == Outcomes.Undone, undo.Error ?? undo.Outcome);
        });

        Assert.True(result.Complete);
        Assert.Null(Flag()); // before the first change there was no value
        Assert.All(journal.Since(first.Started.AddSeconds(-1)).Where(e => e.UndoOf is null), e => Assert.NotNull(e.UndoneBy));
    }

    // ----- the service: one dialog for the group, from its own journal -----

    private sealed class Service(Approval answer)
    {
        public List<string> Asked { get; } = [];
        public List<IReadOnlyList<string>> Runs { get; } = [];
        public DateTimeOffset Now { get; set; } = T0;

        public ActionDispatcher Dispatcher() => new(
            (_, _, text) =>
            {
                Asked.Add(text);
                return answer;
            },
            args =>
            {
                Runs.Add(args);
                return args switch
                {
                    ["undo", "--since", _, "--list", "--ids"] => new ServiceResponse(0, "m2\nm4\n"),
                    ["undo", "--since", _, "--list", "--ids", "--only", var only] => new ServiceResponse(0, string.Join("\n", new[] { "m2", "m4" }.Where(only.Split(',').Contains))),
                    ["undo", "--since", _, "--list", "--only", var only] => new ServiceResponse(0, string.Join("\n", new[] { "m2", "m4" }.Where(only.Split(',').Contains).Select(id => $"  {id}  demo.flag.set"))),
                    ["undo", "--since", _, "--list"] => new ServiceResponse(0, "  m4  network.dns.servers.set adapter=Wi-Fi\n  m2  services.start-type.set name=Fax start_type=Manual\n"),
                    ["journal", var id] => new ServiceResponse(0, $"{id}  committed"),
                    _ => new ServiceResponse(0, "undone"),
                };
            },
            () => Now);
    }

    private static readonly ServiceCaller Admin = new(SessionId: 1, IsAdministrator: true);

    private static ServiceRequest Batch(params (string Key, string Value)[] mine) =>
        new("approve-undo-batch", "2026-11-26T10:01:00.0000000+00:00", mine.ToDictionary(m => m.Key, m => m.Value));

    [Fact]
    public void OneDialogListsTheServicesChangesFromItsJournalAndTheUsersAsIds()
    {
        var service = new Service(Approval.Yes);

        var response = service.Dispatcher().Handle(Batch(("u0", "u5 demo.flag.set"), ("u1", "u1 storage.temp.clear")), Admin);

        Assert.Equal(0, response.Exit);
        var text = Assert.Single(service.Asked);
        Assert.Contains("m4  network.dns.servers.set adapter=Wi-Fi", text, StringComparison.Ordinal); // from its own jumpbag.exe
        Assert.Contains("u5  demo.flag.set", text, StringComparison.Ordinal);
        Assert.Contains("u1  storage.temp.clear", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("u0", "u5 demo.flag.set; Yes approves everything")] // text in the action slot
    [InlineData("u0", "u5\nInjected line")]
    [InlineData("note", "u5 demo.flag.set")]                        // an unexpected key
    public void RefusesTextTheCallerWrote(string key, string value)
    {
        var service = new Service(Approval.Yes);

        var response = service.Dispatcher().Handle(Batch((key, value)), Admin);

        Assert.Equal(1, response.Exit);
        Assert.Empty(service.Asked);
    }

    [Fact]
    public void AfterYesEachListedChangeIsUndoneOnceWithoutAskingAgain()
    {
        var service = new Service(Approval.Yes);
        var dispatcher = service.Dispatcher();
        dispatcher.Handle(Batch(), Admin);
        service.Asked.Clear();

        Assert.Equal(0, dispatcher.Handle(new ServiceRequest("undo", "m4", new() { ["batch"] = "1" }), Admin).Exit);
        Assert.Empty(service.Asked);
        Assert.Equal(["undo", "m4", "--yes"], service.Runs[^1]);

        // The same change again, or one the dialog didn't list, asks as usual.
        dispatcher.Handle(new ServiceRequest("undo", "m4", new() { ["batch"] = "1" }), Admin);
        dispatcher.Handle(new ServiceRequest("undo", "m9", new() { ["batch"] = "1" }), Admin);
        Assert.Equal(2, service.Asked.Count);
    }

    [Fact]
    public void TheApprovalBelongsToTheSessionThatGotItAndExpires()
    {
        var service = new Service(Approval.Yes);
        var dispatcher = service.Dispatcher();
        dispatcher.Handle(Batch(), Admin);
        service.Asked.Clear();

        dispatcher.Handle(new ServiceRequest("undo", "m4", new() { ["batch"] = "1" }), new ServiceCaller(2, true));
        Assert.Single(service.Asked); // another session is asked

        service.Now = T0 + ActionDispatcher.BatchLifetime + TimeSpan.FromSeconds(1);
        dispatcher.Handle(new ServiceRequest("undo", "m2", new() { ["batch"] = "1" }), Admin);
        Assert.Equal(2, service.Asked.Count); // expired: asked again
    }

    [Fact]
    public void NoMeansNoBatch()
    {
        var service = new Service(Approval.No);
        var dispatcher = service.Dispatcher();

        Assert.Equal(1, dispatcher.Handle(Batch(), Admin).Exit);
        dispatcher.Handle(new ServiceRequest("undo", "m4", new() { ["batch"] = "1" }), Admin);

        Assert.Equal(2, service.Asked.Count); // the undo still asks (and this fake says No again)
        Assert.DoesNotContain(service.Runs, r => r is ["undo", "m4", "--yes"]);
    }

    [Fact]
    public void OnlyNarrowsTheGroupToTheseChanges()
    {
        var plan = GroupUndo.Only(GroupUndo.Plan("u1", [Entry("u1", 1), Entry("u3", 3)], [Entry("m2", 2), Entry("m4", 4)]), new HashSet<string> { "u1", "m4" });

        Assert.Equal(["m4", "u1"], plan.ToUndo.Select(i => i.Entry.Id)); // u3 and m2, made meanwhile, stay
    }

    [Fact]
    public void WithOnlyTheDialogAndTheApprovalCoverOnlyThoseChanges()
    {
        var service = new Service(Approval.Yes);
        var dispatcher = service.Dispatcher();

        Assert.Equal(0, dispatcher.Handle(Batch(("only", "m4,u1")), Admin).Exit);
        var text = Assert.Single(service.Asked);
        Assert.Contains("m4", text, StringComparison.Ordinal);
        Assert.DoesNotContain("m2", text, StringComparison.Ordinal);

        dispatcher.Handle(new ServiceRequest("undo", "m2", new() { ["batch"] = "1" }), Admin);
        Assert.Equal(2, service.Asked.Count); // m2 wasn't approved: it asks
    }

    [Theory]
    [InlineData("m4,bad id")]
    [InlineData("m4;Yes")]
    public void RefusesOnlyWithAnythingButIds(string only)
    {
        var service = new Service(Approval.Yes);

        Assert.Equal(1, service.Dispatcher().Handle(Batch(("only", only)), Admin).Exit);
        Assert.Empty(service.Asked);
    }

    // A standard account's group that includes admin changes would undo its own and then be refused the rest.
    [Fact]
    public void RefusesAStandardAccountsGroupWithAdminChangesBeforeAsking()
    {
        var service = new Service(Approval.Yes);

        var response = service.Dispatcher().Handle(Batch(("u0", "u5 demo.flag.set")), new ServiceCaller(1, false));

        Assert.Equal(1, response.Exit);
        Assert.Empty(service.Asked);
    }

    [Fact]
    public void ClearingEndsWhatIsLeftOfTheApproval()
    {
        var service = new Service(Approval.Yes);
        var dispatcher = service.Dispatcher();
        dispatcher.Handle(Batch(), Admin);
        service.Asked.Clear();

        Assert.Equal(0, dispatcher.Handle(new ServiceRequest("undo-batch-clear"), Admin).Exit);
        dispatcher.Handle(new ServiceRequest("undo", "m4", new() { ["batch"] = "1" }), Admin);

        Assert.Single(service.Asked); // asked again
    }

    // ----- the fixers offer to put their fixes back -----

    [Fact]
    public void AFixerOffersToPutBackFixesThatDidntHelp()
    {
        var output = new StringWriter();
        var fixes = 0;
        IReadOnlyList<string>? putBack = null;
        var broken = new DoctorReport([new DoctorCheck("dns", "failed", ["DNS doesn't work."])], "broken", true,
            [new JumpBag.Core.Network.SuggestedFix("network.dns.flush", [], "Clear the DNS cache.")]);
        var doctor = new Doctor("intro", "working", () => broken,
            fix => new ActionPlan(new CatalogAction("network", "", "", new JumpBag.Core.Packs.ActionManifest { Id = fix.Action, Tier = "auto-undo" }), new Dictionary<string, object>(), [], []),
            _ => new FixOutcome(true, "Done.") { EntryId = $"fix{++fixes}" },
            new StringReader("y\ny\ny\ny\n"),
            output)
        {
            PutBack = ids =>
            {
                putBack = ids;
                return new FixOutcome(true, "All 3 change(s) undone.");
            },
        };

        Assert.Equal(1, doctor.Run());
        Assert.Equal(["fix1", "fix2", "fix3"], putBack); // exactly the run's own fixes
        Assert.Contains("Put back the 3 change(s) this run made?", output.ToString(), StringComparison.Ordinal);
    }
}
