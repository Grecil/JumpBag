using JumpBag.Core.Sharing;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>Sharing findings, and the sharing pack's read-only steps on this PC. Nothing is shared, opened or changed.</summary>
public sealed class SharingTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-sharing-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static SharingReport Healthy(Func<SharingReport, SharingReport>? change = null)
    {
        var report = new SharingReport
        {
            Networks = [new("Wi-Fi", "Private", "internet")],
            Firewall = [new("File and Printer Sharing", 19, 4, ["Private"]), new("Network Discovery", 27, 10, ["Private"]), new("Remote Desktop", 3, 0, [])],
            Services = new() { ["FDResPub"] = new("Running", "Auto"), ["LanmanServer"] = new("Running", "Auto") },
            RemoteDesktop = new RemoteDesktopInfo { CanHost = true, Edition = "Professional", NetworkLevelAuthentication = true },
        };
        return change is null ? report : change(report);
    }

    [Fact]
    public void AHealthySetupHasNoFindings() => Assert.Empty(SharingCollector.Problems(Healthy()).Concat(SharingCollector.Findings(Healthy())));

    [Fact]
    public void ADisabledServerServiceIsAProblem()
    {
        var problem = Assert.Single(SharingCollector.Problems(Healthy(r => r with { Services = new() { ["LanmanServer"] = new("Stopped", "Disabled") } })));

        Assert.Contains("services.start-type.set name=LanmanServer start_type=Automatic", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AFreshPcThatSharesNothingHasNoSharingFindings()
    {
        // Windows' defaults: a new network is Public, nothing is shared, and FDResPub isn't running.
        var report = Healthy(r => r with
        {
            Networks = [new("Ethernet", "Public", "internet")],
            Services = new() { ["FDResPub"] = new("Stopped", "Manual"), ["LanmanServer"] = new("Running", "Auto") },
        });

        Assert.Empty(SharingCollector.Findings(report)); // the networks list still shows it's Public
    }

    [Fact]
    public void AStoppedFdResPubIsReportedOnAPrivateNetworkWithDiscoveryOn()
    {
        var report = Healthy(r => r with { Services = new() { ["FDResPub"] = new("Stopped", "Manual"), ["LanmanServer"] = new("Running", "Auto") } });

        Assert.Contains(SharingCollector.Findings(report), f => f.StartsWith("Function Discovery Resource Publication isn't running", StringComparison.Ordinal));
    }

    [Fact]
    public void APublicNetworkExplainsWhySharingIsInvisible()
    {
        var report = Healthy(r => r with { Networks = [new("Ethernet", "Public", "internet")], Shares = [new("Projects", @"D:\Projects", null)] });

        var finding = Assert.Single(SharingCollector.Findings(report));

        Assert.Contains("sharing.network-profile.set adapter=\"Ethernet\" category=Private", finding, StringComparison.Ordinal);
        Assert.Contains("networks you don't trust", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedFoldersBlockedByTheFirewallAreFlagged()
    {
        var report = Healthy(r => r with
        {
            Shares = [new("Projects", @"D:\Projects", null)],
            Firewall = [new("File and Printer Sharing", 19, 0, []), new("Network Discovery", 27, 10, ["Private"])],
        });

        Assert.Contains(SharingCollector.Findings(report), f => f.Contains("shares Projects", StringComparison.Ordinal) && f.Contains("sharing.file-sharing.enable", StringComparison.Ordinal));
    }

    [Fact]
    public void FlagsFileSharingOpenOnPublicNetworks()
    {
        var report = Healthy(r => r with { Firewall = [new("File and Printer Sharing", 19, 15, ["Private", "Public"]), new("Network Discovery", 27, 10, ["Private"])] });

        Assert.Contains(SharingCollector.Findings(report), f => f.StartsWith("File and Printer Sharing is open on Public networks", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsWhyANasStoppedWorking()
    {
        var report = Healthy(r => r with { Smb = new SmbSettings { ClientRequiresSigning = true, GuestLogonsAllowed = false, Smb1 = "off" } });

        Assert.Contains(SharingCollector.Findings(report), f => f.Contains("unauthenticated guest access", StringComparison.Ordinal) && f.Contains("user name and password on the NAS", StringComparison.Ordinal));
    }

    [Fact]
    public void FlagsRemoteDesktopOpenOnPublicNetworksOrWithoutNla()
    {
        var report = Healthy(r => r with
        {
            RemoteDesktop = new RemoteDesktopInfo { CanHost = true, Enabled = true, NetworkLevelAuthentication = false, Firewall = new("Remote Desktop", 3, 2, ["Domain", "Private", "Public"]) },
        });

        var findings = SharingCollector.Findings(report);
        Assert.Contains(findings, f => f.Contains("without Network Level Authentication", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("open on Public networks", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, true)] // none, or not known
    [InlineData("Another Firewall", false)]
    public void WindowsFirewallOffIsFineWhenAnotherOneIsOn(string? other, bool warns)
    {
        var report = Healthy(r => r with { FirewallOn = new() { ["private"] = false }, OtherFirewall = other, RemoteDesktop = r.RemoteDesktop with { Enabled = true } });

        Assert.Equal(warns, SharingCollector.Findings(report).Any(f => f.StartsWith("Windows Firewall is off", StringComparison.Ordinal)));
    }

    [Fact]
    public void HomeEditionCantHostRemoteDesktop()
    {
        var report = Healthy(r => r with { RemoteDesktop = new RemoteDesktopInfo { CanHost = false, Edition = "Core" } });

        Assert.Contains(SharingCollector.Findings(report), f => f.Contains("Quick Assist", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainsCredentialGuardBlockingSavedPasswords()
    {
        var report = Healthy(r => r with { RemoteDesktop = r.RemoteDesktop with { CredentialGuard = true } });

        Assert.Contains(SharingCollector.Findings(report), f => f.Contains("does not allow using saved credentials", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(2, "Private")]
    [InlineData(7, "Domain,Private,Public")]
    public void NamesFirewallProfiles(int bits, string names) => Assert.Equal(names, string.Join(",", SharingCollector.ProfileNames(bits)));

    /// <summary>
    /// A clean Windows 11 turns on two Network Discovery rules for Teredo on Public networks only; every other
    /// discovery rule is on for Private. Those two don't make discovery "open on Public networks".
    /// </summary>
    [Theory]
    [InlineData("NETDIS-SSDPSrv-In-UDP-Teredo,NETDIS-UPnPHost-In-TCP-Teredo", "Private")]
    [InlineData("NETDIS-SSDPSrv-In-UDP-Teredo,NETDIS-UPnPHost-In-TCP-Teredo,NETDIS-UPnPHost-In-TCP", "Private,Public")]
    public void WindowsDefaultTeredoDiscoveryRulesDontOpenDiscoveryOnPublic(string onForPublic, string enabledFor)
    {
        List<(string?, bool, int)> rules = [.. onForPublic.Split(',').Select(id => ((string?)id, true, 4)), ("NETDIS-UPnPHost-In-TCP-Active", true, 2), ("NETDIS-SSDPSrv-In-UDP-Active", true, 2)];

        var group = SharingCollector.Group("Network Discovery", rules);

        Assert.Equal(enabledFor, string.Join(",", group.EnabledFor));
        var findings = SharingCollector.Findings(Healthy(r => r with { Firewall = [r.Firewall[0], group, r.Firewall[2]] }));
        Assert.Equal(enabledFor.Contains("Public", StringComparison.Ordinal), findings.Any(f => f.StartsWith("Network Discovery is open on Public networks", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReadsThisMachineWithoutChangingIt()
    {
        var report = SharingCollector.Collect();

        Assert.Contains(report.Firewall, g => g.Name == "Remote Desktop");
        Assert.DoesNotContain(report.Shares, s => s.Name.EndsWith('$'));
    }

    private static string Packs() => Path.Combine(Repo.Root, "packs");

    [Theory]
    [InlineData("sharing.rdp.enable", "GetRdp", null)]
    [InlineData("sharing.discovery.enable", "GetDiscovery", "HasDiscoveryRules")]
    [InlineData("sharing.file-sharing.enable", "GetFileSharing", "HasFileSharingRules")]
    public void CapturesReadTheRealRulesAndCompareEqual(string actionId, string function, string? check)
    {
        var action = ActionCatalog.Load(Packs()).Find(actionId)!;
        using var session = new ScriptSession();
        var script = Path.Combine(action.ActionsDirectory, "sharing.ps1");

        var first = ScriptHost.ToJson(session.Invoke(script, function, new Dictionary<string, object?>(), action.Manifest.Commands).Last());
        var second = ScriptHost.ToJson(session.Invoke(script, function, new Dictionary<string, object?>(), action.Manifest.Commands).Last());

        Assert.NotNull(first);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(first, second), $"{first} vs {second}");
        if (check is null || first!["rules"]!.AsArray().Count > 0)
        {
            Assert.NotEmpty(first!["rules"]!.AsArray());
            return;
        }

        // Windows Server has no such rules for Private networks: the check before the change must say so.
        var refused = Assert.ThrowsAny<Exception>(() => session.Invoke(script, check, new Dictionary<string, object?>(), action.Manifest.Commands));
        Assert.Contains("firewall rules for Private networks, so there is nothing to turn on", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sharing.network-profile.set", "adapter=Wi-Fi;category=Private")]
    [InlineData("sharing.discovery.enable", "")]
    [InlineData("sharing.file-sharing.enable", "")]
    [InlineData("sharing.rdp.enable", "")]
    [InlineData("sharing.rdp.disable", "")]
    public void EveryActionPlansCleanly(string actionId, string raw)
    {
        var parameters = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        Assert.True(engine.Plan(actionId, parameters).CanRun);
    }
}
