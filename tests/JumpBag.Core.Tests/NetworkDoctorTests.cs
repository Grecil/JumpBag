using JumpBag.Core.Network;
using JumpBag.Core.Packs;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>The offline fixer's conversation, with planted diagnoses and fake actions: nothing real changes.</summary>
public class NetworkDoctorTests
{
    private static readonly NetworkDiagnosis Healthy = new() { Summary = "The network works: no problems found.", Layers = [new LayerResult("dns", "ok", ["DNS works."], [])] };

    private static NetworkDiagnosis Broken(string action) => new()
    {
        Summary = "Problem at the dns layer: the DNS servers in use don't work.",
        FirstBrokenLayer = "dns",
        Layers = [new LayerResult("dns", "failed", ["The DNS servers in use don't work."], [])],
        Fixes = [new SuggestedFix(action, new() { ["adapter"] = "Wi-Fi" }, "Go back to the router's DNS servers.")],
    };

    private sealed class Fake
    {
        private readonly Queue<NetworkDiagnosis> diagnoses;

        public Fake(params NetworkDiagnosis[] sequence) => diagnoses = new Queue<NetworkDiagnosis>(sequence);

        public List<SuggestedFix> Ran { get; } = [];
        public string Outcome { get; init; } = Outcomes.Committed;
        public string Tier { get; init; } = "auto-undo";
        public List<string> Problems { get; init; } = [];
        public StringWriter Output { get; } = new();

        public int Run(string answers) => new NetworkDoctor(
            () => diagnoses.Count > 1 ? diagnoses.Dequeue() : diagnoses.Peek(),
            fix => new ActionPlan(new CatalogAction("network", "", "", new ActionManifest { Id = fix.Action, Tier = Tier }), new Dictionary<string, object>(), ["Apply: something"], Problems),
            fix =>
            {
                Ran.Add(fix);
                return Outcome == Outcomes.Committed
                    ? new FixOutcome(true, "Done. To undo it: jumpbag undo 20261122-000000-abcdef") { EntryId = "20261122-000000-abcdef" }
                    : new FixOutcome(false, "That didn't help, so it was put back as it was. Dead-man's switch reverted it.");
            },
            new StringReader(answers),
            Output).Run();
    }

    [Fact]
    public void AHealthyNetworkNeedsNoQuestions()
    {
        var fake = new Fake(Healthy);

        Assert.Equal(0, fake.Run(""));
        Assert.Empty(fake.Ran);
        Assert.Contains("[ok]", fake.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RunsTheFixAfterYesAndChecksAgain()
    {
        var fake = new Fake(Broken("network.dns.automatic"), Healthy);

        Assert.Equal(0, fake.Run("y\n"));
        Assert.Equal("network.dns.automatic", Assert.Single(fake.Ran).Action);
        Assert.Contains("jumpbag undo 20261122-000000-abcdef", fake.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptsAnswersPipedFromWindowsPowerShell()
    {
        // Windows PowerShell 5.1 sends a byte-order mark before text it pipes to a program.
        var fake = new Fake(Broken("network.dns.automatic"), Healthy);

        Assert.Equal(0, fake.Run("﻿y\r\n"));
        Assert.Single(fake.Ran);
    }

    [Theory]
    [InlineData("n\n")]
    [InlineData("\n")]
    [InlineData("")] // input closed: no one to ask
    public void ChangesNothingWithoutAYes(string answers)
    {
        var fake = new Fake(Broken("network.dns.automatic"));

        Assert.Equal(1, fake.Run(answers));
        Assert.Empty(fake.Ran);
        Assert.Contains("Nothing was changed.", fake.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ConfirmTierChangesNeedATypedYes()
    {
        var shortAnswer = new Fake(Broken("network.ip.automatic")) { Tier = "confirm" };
        Assert.Equal(1, shortAnswer.Run("y\n"));
        Assert.Empty(shortAnswer.Ran);

        var typed = new Fake(Broken("network.ip.automatic"), Healthy) { Tier = "confirm" };
        Assert.Equal(0, typed.Run("yes\n"));
        Assert.Single(typed.Ran);
    }

    [Fact]
    public void SaysSoWhenTheDeadmanSwitchPutsThingsBack()
    {
        var fake = new Fake(Broken("network.dns.automatic")) { Outcome = Outcomes.RolledBack };

        Assert.Equal(1, fake.Run("y\n"));
        Assert.Contains("put back as it was", fake.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainsWhyAFixCantRunInsteadOfRunningIt()
    {
        var fake = new Fake(Broken("network.dns.automatic")) { Problems = ["This action needs administrator rights. Run it from an elevated terminal."] };

        Assert.Equal(1, fake.Run("y\n"));
        Assert.Empty(fake.Ran);
        Assert.Contains("administrator rights", fake.Output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WithSeveralFixesThePersonPicksOne()
    {
        var broken = Broken("network.dns.automatic") with
        {
            Fixes = [new SuggestedFix("network.dns.automatic", [], "first"), new SuggestedFix("network.dns.flush", [], "second")],
        };
        var fake = new Fake(broken, Healthy);

        Assert.Equal(0, fake.Run("2\ny\n"));
        Assert.Equal("network.dns.flush", Assert.Single(fake.Ran).Action);
    }

    [Fact]
    public void StopsAfterAFewFixesRatherThanLooping()
    {
        var fake = new Fake(Broken("network.dns.automatic"));

        Assert.Equal(1, fake.Run(string.Concat(Enumerable.Repeat("y\n", 10))));
        Assert.Equal(NetworkDoctor.MaxFixes, fake.Ran.Count);
    }
}
