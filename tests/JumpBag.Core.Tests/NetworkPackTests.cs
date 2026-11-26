using System.Net.NetworkInformation;
using JumpBag.Core.Packs;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>The network pack against the real engine. Only reads: nothing here changes network settings.</summary>
public sealed class NetworkPackTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-network-tests", Guid.NewGuid().ToString("N"));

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

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static CatalogAction Action(string id)
    {
        var catalog = ActionCatalog.Load(Path.Combine(RepositoryRoot(), "packs"));
        Assert.Empty(catalog.Problems);
        return catalog.Find(id)!;
    }

    private static string? ConnectedAdapter() =>
        NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Count > 0)?.Name;

    [Theory]
    [InlineData("network.dns.flush", "")]
    [InlineData("network.dns.servers.set", "adapter=Wi-Fi servers=1.1.1.1,8.8.8.8")]
    [InlineData("network.dns.automatic", "adapter=Wi-Fi")]
    [InlineData("network.proxy.disable", "")]
    [InlineData("network.ip.automatic", "adapter=Wi-Fi")]
    [InlineData("network.adapter.restart", "adapter=Wi-Fi")]
    [InlineData("network.firewall.block-rule.disable", "rule=agent-test-block")]
    public void EveryActionPlansCleanly(string actionId, string parameters)
    {
        var catalog = ActionCatalog.Load(Path.Combine(RepositoryRoot(), "packs"));
        var engine = new TransactionEngine(catalog, new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));
        var raw = parameters.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);

        var plan = engine.Plan(actionId, raw);

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
        if (plan.Action.Manifest.Touches.Contains("network"))
            Assert.Contains(plan.Steps, s => s.StartsWith("Dead-man's switch", StringComparison.Ordinal));
    }

    [Fact]
    public void ProxyStateIsReadInsideTheLockedDownSession()
    {
        var action = Action("network.proxy.disable");
        using var session = new ScriptSession();

        var state = Assert.IsType<System.Collections.Hashtable>(Assert.Single(session.Invoke(Path.Combine(action.ActionsDirectory, "network.ps1"), "GetProxyState", new Dictionary<string, object?>(), action.Manifest.Commands)));

        Assert.True(state.ContainsKey("flags"));
        Assert.True(state.ContainsKey("proxyEnable"));
    }

    [Fact]
    public void IpSettingsAreReadInsideTheLockedDownSession()
    {
        var adapter = ConnectedAdapter();
        if (adapter is null)
            return; // offline test machine

        var action = Action("network.ip.automatic");
        using var session = new ScriptSession();

        var state = Assert.IsType<System.Collections.Hashtable>(Assert.Single(session.Invoke(Path.Combine(action.ActionsDirectory, "network.ps1"), "GetIpConfig", new Dictionary<string, object?> { ["adapter"] = adapter }, action.Manifest.Commands)));

        Assert.Equal(true, state["exists"]);
        Assert.Contains(state["dhcp"]?.ToString(), new[] { "Enabled", "Disabled" });
    }

    [Fact]
    public void FirewallRulesAreReadInsideTheLockedDownSession()
    {
        var action = Action("network.firewall.block-rule.disable");
        using var session = new ScriptSession();

        var state = Assert.IsType<System.Collections.Hashtable>(Assert.Single(session.Invoke(Path.Combine(action.ActionsDirectory, "network.ps1"), "GetRuleState", new Dictionary<string, object?> { ["rule"] = $"agent-no-such-rule-{Guid.NewGuid():N}" }, action.Manifest.Commands)));

        Assert.Equal(false, state["exists"]);
    }

    [Fact]
    public void PackScriptsStayConstrainedAfterWindowsModulesLoad()
    {
        Directory.CreateDirectory(scratch);
        var script = Path.Combine(scratch, "probe.ps1");
        File.WriteAllText(script, "function Probe {\n    Get-NetIPInterface -ErrorAction SilentlyContinue | Out-Null\n    [System.IO.Path]::GetTempPath()\n}\n");
        using var session = new ScriptSession();

        var error = Assert.Throws<ScriptFailedException>(() => session.Invoke(script, "Probe", new Dictionary<string, object?>(), ["Get-NetIPInterface", "Out-Null"]));

        Assert.Contains("language mode", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefusesWildcardFirewallRuleNames()
    {
        var action = Action("network.firewall.block-rule.disable");
        using var session = new ScriptSession();

        var error = Assert.Throws<ScriptFailedException>(() => session.Invoke(Path.Combine(action.ActionsDirectory, "network.ps1"), "TestBlockRule", new Dictionary<string, object?> { ["rule"] = "*" }, action.Manifest.Commands));
        Assert.Contains("wildcards", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DnsServersAreCapturedForARealAdapterAndMatchThemselves()
    {
        var adapter = ConnectedAdapter();
        if (adapter is null)
            return;

        var state = StepRunnerAccess.Capture("dns_servers", adapter);

        Assert.True(state["exists"]!.GetValue<bool>());
        Assert.False(StepRunnerAccess.Capture("dns_servers", "no such adapter")["exists"]!.GetValue<bool>());
    }
}

/// <summary>Reaches the engine's internal capture providers for read-only tests.</summary>
internal static class StepRunnerAccess
{
    public static System.Text.Json.Nodes.JsonObject Capture(string provider, string adapter) => provider switch
    {
        "dns_servers" => StepRunner.DnsServersState(adapter),
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };
}

public class NetworkValidationTests
{
    [Theory]
    [InlineData("resolve")]
    [InlineData("file_exists")]
    [InlineData("script")]
    public void DeadmanChecksMustTakeNoArguments(string check)
    {
        Assert.DoesNotContain(check, Vocabulary.DeadmanChecks);
    }

    [Fact]
    public void DeadmanChecksAreAllImplementedChecks()
    {
        Assert.All(Vocabulary.DeadmanChecks, check => Assert.Contains(check, Vocabulary.Checks));
    }
}
