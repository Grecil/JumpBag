using JumpBag.Core.Checkup;
using JumpBag.Core.Insight;
using JumpBag.Core.Network;

namespace JumpBag.Core.Tests;

/// <summary>The security report says what's off that Windows turns on, and the checkup passes it on.</summary>
public sealed class SecurityFindingsTests
{
    private static SecurityReport Protected() => new()
    {
        Antivirus = [new("Windows Defender", true, true)],
        Defender = new DefenderStatus(true, true, true, 0, 2),
        FirewallService = "running",
        FirewallEnabled = new() { ["domain"] = true, ["private"] = true, ["public"] = true },
        SecureBoot = true,
        BitLockerSystemDrive = "on",
        UacEnabled = true,
        LastWindowsUpdate = new(DateTime.Now.AddDays(-9), "2026-12 Cumulative Update"),
    };

    [Fact]
    public void AProtectedPcHasNoFindings()
    {
        Assert.Empty(SecurityCollector.Problems(Protected()));
        Assert.Empty(SecurityCollector.Findings(Protected(), DateTime.Now));
    }

    [Fact]
    public void WithoutItsServiceTheFirewallIsOffWhateverTheSettingsSay()
    {
        Assert.False(FirewallRules.On("disabled", policy: 1, local: 1));
        Assert.False(FirewallRules.On("stopped", policy: null, local: 1));
        Assert.True(FirewallRules.On("running", policy: null, local: 1));
        Assert.False(FirewallRules.On("running", policy: 0, local: 1)); // a policy wins
        Assert.Null(FirewallRules.On("running", policy: null, local: null));
        Assert.True(FirewallRules.On(null, policy: null, local: 1)); // the service couldn't be read

        var off = Protected() with { FirewallService = "disabled", FirewallEnabled = new() { ["domain"] = false, ["private"] = false, ["public"] = false } };
        var finding = Assert.Single(SecurityCollector.Problems(off));
        Assert.StartsWith("Windows Firewall's service (mpssvc) is disabled", finding, StringComparison.Ordinal);
        Assert.Contains("registry.machine-value.set", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void NamesTheNetworksThatTheFirewallIsOffFor()
    {
        var report = Protected() with { FirewallEnabled = new() { ["domain"] = true, ["private"] = false, ["public"] = false } };

        var finding = Assert.Single(SecurityCollector.Problems(report));

        Assert.StartsWith("Windows Firewall is off for private and public networks", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("Other Firewall", false, true)]
    [InlineData("Other Firewall", true, false)]
    [InlineData("Windows Firewall", true, true)] // not another one
    public void AnotherFirewallThatIsOnDoesTheJob(string? product, bool enabled, bool problem)
    {
        var off = Protected() with
        {
            FirewallEnabled = new() { ["domain"] = false, ["private"] = false, ["public"] = false },
            FirewallProducts = product is null ? [] : [new(product, enabled)],
        };
        Assert.Equal(problem ? 1 : 0, SecurityCollector.Problems(off).Count);
        Assert.Empty(SecurityCollector.Findings(off, DateTime.Now));

        // Without mpssvc Windows' own rules don't work, whatever else is on.
        var noService = off with { FirewallService = "disabled" };
        var (told, silent) = problem
            ? (SecurityCollector.Problems(noService), SecurityCollector.Findings(noService, DateTime.Now))
            : (SecurityCollector.Findings(noService, DateTime.Now), SecurityCollector.Problems(noService));
        Assert.StartsWith("Windows Firewall's service (mpssvc) is disabled", Assert.Single(told), StringComparison.Ordinal);
        Assert.Empty(silent);
    }

    [Fact]
    public void AnotherAntivirusCountsAndNoneIsAProblem()
    {
        var other = Protected() with { Antivirus = [new("Windows Defender", false, true), new("Other AV", true, true)], Defender = new DefenderStatus(false, false, false, 40, null) };
        Assert.Empty(SecurityCollector.Problems(other)); // Defender steps aside for it

        var none = Protected() with { Antivirus = [new("Windows Defender", false, true)], Defender = new DefenderStatus(true, false, true, 0, 2) };
        var finding = Assert.Single(SecurityCollector.Problems(none));
        Assert.StartsWith("No antivirus is on", finding, StringComparison.Ordinal);

        // Windows Server has no Security Center, so only Defender's own state is known.
        var server = Protected() with { Antivirus = [], Defender = new DefenderStatus(true, false, true, 0, 2) };
        Assert.StartsWith("No antivirus is on", Assert.Single(SecurityCollector.Problems(server)), StringComparison.Ordinal);
        Assert.Empty(SecurityCollector.Problems(Protected() with { Antivirus = [], Defender = null })); // nothing was read
    }

    [Fact]
    public void SaysWhatElseIsOffOrOld()
    {
        var report = Protected() with
        {
            Antivirus = [new("Windows Defender", true, false)],
            Defender = new DefenderStatus(true, true, false, 21, 2),
            SecureBoot = false,
            BitLockerSystemDrive = "suspended",
            UacEnabled = false,
            LastWindowsUpdate = new(DateTime.Now.AddDays(-100), "2026-09 Cumulative Update"),
        };

        var findings = SecurityCollector.Findings(report, DateTime.Now);

        Assert.Contains(findings, f => f.StartsWith("Windows Defender's virus definitions are out of date (21 days old)", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.StartsWith("Tamper protection is off", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.StartsWith("Secure Boot is off", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.StartsWith("BitLocker is suspended", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.StartsWith("User Account Control is off", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.StartsWith("The last Windows update was installed 100 days ago", StringComparison.Ordinal));
        Assert.Equal(6, findings.Count);
    }

    [Fact]
    public void TheCheckupShowsThem()
    {
        var off = Protected() with { FirewallEnabled = new() { ["public"] = false } };
        var json = System.Text.Json.Nodes.JsonNode.Parse(InsightJson.Serialize(off with { Problems = SecurityCollector.Problems(off), Findings = SecurityCollector.Findings(off, DateTime.Now) }))!;
        var source = new Checkup.Checkup.Source("security", "get_security_status", TimeSpan.FromSeconds(5), () => new object());

        var report = Checkup.Checkup.Build([(source, json)], [], [], DateTimeOffset.Now, 1);

        var finding = Assert.Single(report.Findings, f => !f.Cause);
        Assert.Equal(("security", "problem"), (finding.Area, finding.Severity));
    }

    [Fact]
    public void TheCheckupCountsTheNotesItLeavesOut()
    {
        var notes = string.Join(",", Enumerable.Range(1, 15).Select(i => $"\"Thing {i}: needs administrator rights.\""));
        var source = new Checkup.Checkup.Source("boot", "get_boot_performance", TimeSpan.FromSeconds(5), () => new object());

        var report = Checkup.Checkup.Build([(source, System.Text.Json.Nodes.JsonNode.Parse($$"""{ "findings": [], "notes": [{{notes}}] }""")!)], [], [], DateTimeOffset.Now, 1);

        Assert.Contains("Boot: Thing 12: needs administrator rights.", report.NotChecked);
        Assert.Contains("3 more notes like these. Each area's own tool has them.", report.NotChecked);
        Assert.DoesNotContain(report.NotChecked, n => n.Contains("Thing 13", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsThisPc()
    {
        var report = SecurityCollector.Collect();

        Assert.Equal(["domain", "private", "public"], report.FirewallEnabled.Keys.Order());
        Assert.NotNull(report.FirewallService);
    }
}
