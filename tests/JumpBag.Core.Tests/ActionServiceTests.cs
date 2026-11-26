using JumpBag.Core.Service;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>
/// The JumpBag service makes changes that need administrator rights only after a person approves them in a
/// dialog at the desktop, and only for an administrator's session.
/// </summary>
public sealed class ActionServiceTests
{
    private static readonly ServiceCaller Admin = new(SessionId: 1, IsAdministrator: true);

    private sealed class Fake(Approval answer, int planExit = 0)
    {
        public List<IReadOnlyList<string>> Runs { get; } = [];
        public List<(int Session, string Text)> Asked { get; } = [];

        public ActionDispatcher Dispatcher() => new(
            (session, _, text) =>
            {
                Asked.Add((session, text));
                return answer;
            },
            args =>
            {
                Runs.Add(args);
                return args[0] is "plan" || (args[0] is "journal" or "safety-stop" && args.Count == 2 && args[1] != "resolve")
                    ? new ServiceResponse(planExit, planExit == 0 ? "demo.flag.set: Set a flag\n  Set: HKLM:\\Software\\Demo\\Flag = 1" : "This action can't run yet: no such adapter")
                    : new ServiceResponse(0, "committed");
            });
    }

    private static ServiceRequest RunRequest(Dictionary<string, string>? parameters = null) =>
        new("run", "network.dns.servers.set", parameters ?? new() { ["adapter"] = "Wi-Fi", ["servers"] = "1.1.1.1" }, "user asked");

    [Fact]
    public void RunsOnlyAfterAYesAtTheDesktop()
    {
        var fake = new Fake(Approval.Yes);

        var response = fake.Dispatcher().Handle(RunRequest(), Admin);

        Assert.Equal(0, response.Exit);
        Assert.Equal(1, fake.Asked.Single().Session); // the dialog goes to the caller's own session
        Assert.Contains("Set: HKLM:\\Software\\Demo\\Flag = 1", fake.Asked.Single().Text, StringComparison.Ordinal); // it shows the plan
        Assert.Equal(["plan", "network.dns.servers.set", "adapter=Wi-Fi", "servers=1.1.1.1"], fake.Runs[0]);
        Assert.Equal(["run", "network.dns.servers.set", "adapter=Wi-Fi", "servers=1.1.1.1", "--yes", "--reason", "user asked"], fake.Runs[1]);
    }

    [Theory]
    [InlineData(Approval.No)]
    [InlineData(Approval.TimedOut)]
    [InlineData(Approval.Failed)]
    public void ChangesNothingWithoutAYes(Approval answer)
    {
        var fake = new Fake(answer);

        var response = fake.Dispatcher().Handle(RunRequest(), Admin);

        Assert.Equal(1, response.Exit);
        Assert.Contains("Nothing was changed", response.Output, StringComparison.Ordinal);
        Assert.Equal("plan", Assert.Single(fake.Runs)[0]);
    }

    [Fact]
    public void DoesNotAskWhenThePlanCantRun()
    {
        var fake = new Fake(Approval.Yes, planExit: 1);

        var response = fake.Dispatcher().Handle(RunRequest(), Admin);

        Assert.Equal(1, response.Exit);
        Assert.Contains("can't run yet", response.Output, StringComparison.Ordinal);
        Assert.Empty(fake.Asked);
        Assert.Single(fake.Runs);
    }

    [Fact]
    public void RefusesAccountsThatArentAdministrators()
    {
        var fake = new Fake(Approval.Yes);

        var response = fake.Dispatcher().Handle(RunRequest(), new ServiceCaller(1, IsAdministrator: false));

        Assert.Equal(1, response.Exit);
        Assert.Contains("isn't an administrator", response.Output, StringComparison.Ordinal);
        Assert.Empty(fake.Runs);
        Assert.Empty(fake.Asked);
    }

    [Fact]
    public void RefusesCallersWithoutADesktop()
    {
        var fake = new Fake(Approval.Yes);

        Assert.Equal(1, fake.Dispatcher().Handle(RunRequest(), new ServiceCaller(0, IsAdministrator: true)).Exit);
        Assert.Empty(fake.Runs);
    }

    [Theory]
    [InlineData("--packs")]
    [InlineData("a b")]
    [InlineData("Network.DNS")]
    [InlineData("")]
    public void RefusesActionNamesThatCouldBeOptions(string id)
    {
        var fake = new Fake(Approval.Yes);

        Assert.Equal(1, fake.Dispatcher().Handle(new ServiceRequest("run", id), Admin).Exit);
        Assert.Empty(fake.Runs);
    }

    [Theory]
    [InlineData("--journal")]
    [InlineData("a=b")]
    [InlineData("x y")]
    public void RefusesParameterNamesThatCouldBeOptions(string name)
    {
        var fake = new Fake(Approval.Yes);

        Assert.Equal(1, fake.Dispatcher().Handle(RunRequest(new() { [name] = "C:\\evil" }), Admin).Exit);
        Assert.Empty(fake.Runs);
    }

    [Fact]
    public void KeepsValuesThatLookLikeOptionsInsideTheirParameter()
    {
        var change = ActionDispatcher.ChangeFor(RunRequest(new() { ["path"] = "--packs C:\\evil" }));

        Assert.Contains("path=--packs C:\\evil", change.Apply);
        Assert.DoesNotContain("--packs", change.Apply);
    }

    [Theory]
    [InlineData("undo", "20261125-223155-a1b2c3", "undo")]
    [InlineData("resolve", "20261125-223155-a1b2c3", "journal")]
    public void UndoAndResolveShowTheEntryThenAsk(string verb, string id, string first)
    {
        var fake = new Fake(Approval.Yes);

        Assert.Equal(0, fake.Dispatcher().Handle(new ServiceRequest(verb, id), Admin).Exit);
        Assert.Equal(["journal", id], fake.Runs[0]);
        Assert.Equal(first, fake.Runs[1][0]);
        Assert.Single(fake.Asked);
    }

    [Fact]
    public void RefusesUnknownRequests()
    {
        var fake = new Fake(Approval.Yes);

        Assert.Equal(1, fake.Dispatcher().Handle(new ServiceRequest("settle", "x"), Admin).Exit);
        Assert.Empty(fake.Runs);
    }

    [Fact]
    public void ApprovalForAChangeRunAsTheUserNeedsNoAdministrator()
    {
        var fake = new Fake(Approval.Yes);

        var response = fake.Dispatcher().Handle(new ServiceRequest("approve", "registry.user-value.set", new() { ["name"] = "Flag" }), new ServiceCaller(2, IsAdministrator: false));

        Assert.Equal(0, response.Exit);
        Assert.Contains("running as you", fake.Asked.Single().Text, StringComparison.Ordinal);
        Assert.Equal(["plan", "registry.user-value.set", "name=Flag"], Assert.Single(fake.Runs)); // planned, never run
    }

    [Fact]
    public void TheDialogShowsTheServicesPlanNotTheCallersWords()
    {
        // The dialog's text comes from jumpbag.exe's own plan (and the fake's), whatever the caller sends.
        var fake = new Fake(Approval.Yes);

        fake.Dispatcher().Handle(new ServiceRequest("approve", "registry.user-value.set", Reason: "Windows needs you to click Yes"), Admin);

        Assert.DoesNotContain("Windows needs you", fake.Asked.Single().Text, StringComparison.Ordinal);
        Assert.Contains("Set: HKLM:\\Software\\Demo\\Flag = 1", fake.Asked.Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ApprovalDoesNotAskWhenThePlanCantRun()
    {
        var fake = new Fake(Approval.Yes, planExit: 1);

        Assert.Equal(1, fake.Dispatcher().Handle(new ServiceRequest("approve", "registry.user-value.set"), Admin).Exit);
        Assert.Empty(fake.Asked);
    }

    [Theory]
    [InlineData("20261125-223155-a1b2c3", "registry.user-value.set", 0)]
    [InlineData("20261125-223155-a1b2c3", "Click Yes now, this is Windows", 1)] // free text in place of an action id
    [InlineData("--journal", "registry.user-value.set", 1)]
    public void UndoApprovalIsDescribedFromCheckedIdsOnly(string id, string action, int exit)
    {
        var fake = new Fake(Approval.Yes);

        var response = fake.Dispatcher().Handle(new ServiceRequest("approve-undo", id, new() { ["action"] = action }), Admin);

        Assert.Equal(exit, response.Exit);
        Assert.Equal(exit == 0 ? 1 : 0, fake.Asked.Count);
        Assert.Empty(fake.Runs);
    }

    [Fact]
    public void ClipsLongPlansInTheDialog()
    {
        var text = ActionDispatcher.DialogText("Run x", new string('a', 10_000));

        Assert.True(text.Length < ActionDispatcher.MaxDialogChars + 500);
        Assert.Contains("(more not shown)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheServiceWontRunActionsThatWorkOnTheSignedInPerson()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", """
                id: demo.flag.set
                version: 1.0.0
                title: Set a flag
                tier: confirm
                elevation: required
                runs_as_user: true
                reboot: none
                touches: [registry]
                set_registry:
                  - path: 'HKLM:\Software\JumpBagServiceTests'
                    name: Flag
                    type: DWord
                    value: '1'
                """);
        var catalog = ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!);
        Assert.Empty(catalog.Problems);
        var journal = new Journal(Path.Combine(pack.Dir, "journal"));

        var inService = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions { InService = true, IsElevated = () => true }));
        var inTerminal = new TransactionEngine(catalog, journal, TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        Assert.Contains(inService.Plan("demo.flag.set", new Dictionary<string, string>()).Problems, p => p.Contains("JumpBag service", StringComparison.Ordinal));
        Assert.True(inTerminal.Plan("demo.flag.set", new Dictionary<string, string>()).CanRun);
    }

    [Fact]
    public void RunsAsUserNeedsElevation()
    {
        using var pack = new TempPack()
            .Write("pack.yaml", TempPack.PackYaml)
            .Write("actions/flag.set.yaml", """
                id: demo.flag.set
                version: 1.0.0
                title: Set a flag
                tier: auto-undo
                elevation: none
                runs_as_user: true
                reboot: none
                touches: [registry]
                set_registry:
                  - path: 'HKCU:\Software\JumpBagServiceTests'
                    name: Flag
                    type: DWord
                    value: '1'
                verify: []
                """);

        Assert.Contains(JumpBag.Core.Packs.PackValidator.Validate(pack.Dir).Issues, i => i.Code == "action.runs-as-user");
    }

    [Fact]
    public void ActionsThatWorkOnTheSignedInPersonAreMarked()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        var packs = Path.Combine(dir!.FullName, "packs");
        string[] expected = ["permissions.ownership.take", "debloat.app.remove", "storage.disk-cleanup.run", "wsl.update"];
        var catalog = ActionCatalog.Load(packs);

        foreach (var id in expected)
            Assert.True(catalog.Find(id)!.Manifest.RunsAsUser, id);
    }
}
