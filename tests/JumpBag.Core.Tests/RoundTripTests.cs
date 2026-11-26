using JumpBag.Core.Packs;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>Round trips: only on a disposable machine, and every reversible action covered or skipped with a reason.</summary>
public sealed class RoundTripTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void RunsInWindowsSandbox() => Assert.Null(RoundTrip.WhyNotDisposable(Env(), "WDAGUtilityAccount", () => true, () => true));

    [Fact]
    public void RunsOnAGitHubHostedRunner() =>
        Assert.Null(RoundTrip.WhyNotDisposable(Env(("GITHUB_ACTIONS", "true"), ("RUNNER_ENVIRONMENT", "github-hosted")), "runneradmin", () => true, () => false));

    [Fact]
    public void RunsInAVirtualMachineMarkedDisposable() =>
        Assert.Null(RoundTrip.WhyNotDisposable(Env(("JUMPBAG_DISPOSABLE_VM", "1")), "alex", () => true, () => false));

    [Theory]
    [InlineData("1", false)] // marked disposable, but it's a physical PC
    [InlineData(null, true)] // a VM nobody said is disposable
    public void RefusesEverywhereElse(string? marked, bool isVirtual)
    {
        var why = RoundTrip.WhyNotDisposable(Env(("JUMPBAG_DISPOSABLE_VM", marked!), ("GITHUB_ACTIONS", "true"), ("RUNNER_ENVIRONMENT", "self-hosted")), "alex", () => isVirtual, () => false);

        Assert.NotNull(why);
        Assert.Contains("Windows Sandbox", why, StringComparison.Ordinal);
    }

    // Anyone can set environment variables or name an account, including an agent that read the refusal and
    // the source. On a physical PC none of that may unlock a run that changes Windows for real.
    [Fact]
    public void ForgedSignalsDontPassOnAPhysicalPc()
    {
        var env = Env(("GITHUB_ACTIONS", "true"), ("RUNNER_ENVIRONMENT", "github-hosted"), ("JUMPBAG_DISPOSABLE_VM", "1"));

        Assert.NotNull(RoundTrip.WhyNotDisposable(env, "WDAGUtilityAccount", () => false, () => true));
    }

    [Fact]
    public void TheSandboxUserNameAloneIsNotEnough() =>
        Assert.NotNull(RoundTrip.WhyNotDisposable(Env(), "WDAGUtilityAccount", () => true, () => false));

    [Fact]
    public void FillsInPlaceholders()
    {
        var resolved = RoundTrip.Resolve(new() { ["adapter"] = "{adapter}", ["entry"] = @"{scratch}\bin" }, new() { ["{adapter}"] = "Ethernet", ["{scratch}"] = @"C:\t" });

        Assert.Equal("Ethernet", resolved["adapter"]);
        Assert.Equal(@"C:\t\bin", resolved["entry"]);
    }

    private const string ActionWithParameter = """
        id: demo.flag.set
        version: 1.0.0
        title: Set a flag
        tier: auto-undo
        elevation: none
        reboot: none
        touches: [registry]
        params:
          value: { type: string, required: true }
        set_registry:
          - path: 'HKCU:\Software\JumpBagRoundTripTests'
            name: Flag
            type: String
            value: $value
        """;

    private static List<string> Codes(TempPack pack) =>
        PackValidator.Validate(pack.Dir).Issues.Where(i => i.Code.StartsWith("roundtrip.", StringComparison.Ordinal)).Select(i => i.Code).ToList();

    private static TempPack Pack(string? roundTrip)
    {
        var pack = new TempPack().Write("pack.yaml", TempPack.PackYaml).Write("actions/flag.set.yaml", ActionWithParameter);
        return roundTrip is null ? pack : pack.Write("tests/roundtrip.yaml", roundTrip);
    }

    [Fact]
    public void AnActionNeedingParametersMustBeCoveredOrSkipped()
    {
        using var missing = Pack(null);
        using var covered = Pack("cases:\n  - action: demo.flag.set\n    params: { value: x }\n");
        using var skipped = Pack("skip:\n  - action: demo.flag.set\n    reason: needs a printer\n");

        Assert.Equal(["roundtrip.missing"], Codes(missing));
        Assert.Empty(Codes(covered));
        Assert.Empty(Codes(skipped));
    }

    [Theory]
    [InlineData("cases:\n  - action: demo.other\n    params: { value: x }\n", "roundtrip.unknown")]
    [InlineData("cases:\n  - action: demo.flag.set\n    params: { value: x, colour: blue }\n", "roundtrip.param")]
    [InlineData("cases:\n  - action: demo.flag.set\n", "roundtrip.param")]
    [InlineData("skip:\n  - action: demo.flag.set\n", "roundtrip.reason")]
    public void CaseFilesAreChecked(string yaml, string code)
    {
        using var pack = Pack(yaml);
        Assert.Contains(code, Codes(pack));
    }

    [Fact]
    public void AMissingCaseDoesNotStopThePackFromLoading()
    {
        // Coverage is how a pack is tested, not whether it's safe: CI enforces it, the catalog doesn't.
        using var pack = Pack(null);
        var catalog = ActionCatalog.Load(Path.GetDirectoryName(pack.Dir)!);

        Assert.Empty(catalog.Problems);
        Assert.NotNull(catalog.Find("demo.flag.set"));
    }
}
