using JumpBag.Core.Sharing;

namespace JumpBag.Core.Tests;

/// <summary>Whether other PCs can reach this one: from the firewall as it is, not from what a Public network usually means.</summary>
public sealed class SharingReachabilityTests
{
    private static SharingReport Report(string category, params FirewallGroup[] groups) => new()
    {
        Networks = [new("Ethernet", category, "internet")],
        Firewall = [.. groups],
        FirewallOn = new() { ["domain"] = true, ["private"] = true, ["public"] = true },
        Services = new() { ["FDResPub"] = new("Running", "Auto"), ["LanmanServer"] = new("Running", "Auto") },
        Shares = [new("Projects", @"D:\Projects", null)],
        RemoteDesktop = new RemoteDesktopInfo { CanHost = true, Edition = "Professional", NetworkLevelAuthentication = true },
    };

    private static FirewallGroup Files(params string[] on) => new("File and Printer Sharing", 19, on.Length, [.. on]);

    private static FirewallGroup Discovery(params string[] on) => new("Network Discovery", 27, on.Length, [.. on]);

    [Fact]
    public void APublicNetworkHidesThePcOnlyWhenTheRulesSaySo()
    {
        var hidden = SharingCollector.Findings(Report("Public", Files("Private"), Discovery("Private")));
        Assert.Contains(hidden, f => f.Contains("hides from other PCs", StringComparison.Ordinal));

        var open = SharingCollector.Findings(Report("Public", Files("Private", "Public"), Discovery("Private")));
        Assert.DoesNotContain(open, f => f.Contains("hides from other PCs", StringComparison.Ordinal) || f.Contains("they can't", StringComparison.Ordinal));
        Assert.Contains(open, f => f.StartsWith("File and Printer Sharing is open on Public networks", StringComparison.Ordinal));

        var seen = Assert.Single(SharingCollector.Findings(Report("Public", Files("Private"), Discovery("Private", "Public"))), f => f.Contains("Ethernet", StringComparison.Ordinal));
        Assert.DoesNotContain("hides", seen, StringComparison.Ordinal);
        Assert.Contains("can't open its shares", seen, StringComparison.Ordinal);
    }

    [Fact]
    public void WithTheFirewallOffNothingIsBlocked()
    {
        var report = Report("Private", Files(), Discovery()) with
        {
            FirewallOn = new() { ["domain"] = true, ["private"] = false, ["public"] = true },
            RemoteDesktop = new RemoteDesktopInfo { CanHost = true, Enabled = true, NetworkLevelAuthentication = true, Firewall = new("Remote Desktop", 3, 0, []) },
        };

        var finding = Assert.Single(SharingCollector.Findings(report));

        Assert.StartsWith("Windows Firewall is off for Private networks, so other PCs on Ethernet can reach Remote Desktop and the shared folders (Projects)", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void RemoteDesktopBehindClosedRulesTimesOut()
    {
        var report = Report("Private", Files("Private"), Discovery("Private")) with
        {
            RemoteDesktop = new RemoteDesktopInfo { CanHost = true, Enabled = true, NetworkLevelAuthentication = true, Firewall = new("Remote Desktop", 3, 0, []) },
        };

        Assert.Contains("connections time out", Assert.Single(SharingCollector.Findings(report)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, 0, true, false)]
    [InlineData(null, 1, false, false)]
    [InlineData(1, 0, false, true)]
    [InlineData(0, 1, true, true)]
    public void APolicyDecidesWhetherRemoteDesktopIsOn(int? policy, int local, bool on, bool byPolicy) =>
        Assert.Equal((on, byPolicy), SharingCollector.RemoteDesktop(policy, local));

    [Fact]
    public void SaysWhenAPolicyDecides()
    {
        var report = Report("Private", Files("Private"), Discovery("Private")) with
        {
            RemoteDesktop = new RemoteDesktopInfo { CanHost = true, Enabled = true, SetByPolicy = true, NetworkLevelAuthentication = true, Firewall = new("Remote Desktop", 3, 3, ["Private"]) },
        };

        Assert.Contains("A policy turns Remote Desktop on", Assert.Single(SharingCollector.Findings(report)), StringComparison.Ordinal);
    }
}
