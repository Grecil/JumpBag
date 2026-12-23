using System.Globalization;
using System.Runtime.InteropServices;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Network;

/// <summary>
/// An enabled outbound block rule in an active firewall profile. <see cref="Id"/> is the rule's name
/// (as in Get-NetFirewallRule -Name) when it is a local rule that can be changed on this PC.
/// </summary>
public sealed record FirewallRule(
    string? Id,
    string DisplayName,
    string Protocol,
    string? Program,
    string? Service,
    string RemoteAddresses,
    string RemotePorts,
    string? Group,
    bool AppliesToAllPrograms,
    bool BlocksWeb,
    bool BlocksDns);

public sealed record FirewallReport
{
    public Dictionary<string, bool?> Enabled { get; init; } = [];

    /// <summary>Another firewall app that's on, read only when Windows Firewall is off for some kind of network.</summary>
    public string? OtherFirewall { get; init; }

    public List<string> ActiveProfiles { get; init; } = [];

    /// <summary>Active profiles that block outgoing connections unless a rule allows them.</summary>
    public List<string> BlockOutboundByDefault { get; init; } = [];

    public List<FirewallRule> OutboundBlockRules { get; init; } = [];
    public int InboundBlockRules { get; init; }
    public List<string> Notes { get; init; } = [];
}

/// <summary>Reads firewall profiles and block rules. Read-only.</summary>
public static class FirewallRules
{
    private static readonly (string Label, int Bit, string LocalKey, string PolicyKey)[] Profiles =
    [
        ("domain", 1, "DomainProfile", "DomainProfile"),
        ("private", 2, "StandardProfile", "PrivateProfile"),
        ("public", 4, "PublicProfile", "PublicProfile"),
    ];

    private const string LocalPolicy = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
    private const string GroupPolicy = @"SOFTWARE\Policies\Microsoft\WindowsFirewall";

    /// <summary>
    /// The firewall's service ("running", "stopped" or "disabled", null when it can't be read), and whether the
    /// firewall is on for each kind of network.
    /// </summary>
    internal static (string? Service, Dictionary<string, bool?> On) State(List<string> notes)
    {
        var service = Wmi.Query(Wmi.Cimv2, "SELECT State, StartMode FROM Win32_Service WHERE Name = 'mpssvc'", notes, "Firewall service")
            .Select(s => Wmi.Str(s, "State") is { } state && state != "Stopped" ? state.ToLowerInvariant() : Wmi.Str(s, "StartMode") == "Disabled" ? "disabled" : "stopped")
            .FirstOrDefault();
        return (service, Profiles.ToDictionary(p => p.Label, p =>
            On(service, Policy(p.PolicyKey, p.LocalKey, "EnableFirewall"), Reg.Int(RegistryHive.LocalMachine, $@"{LocalPolicy}\{p.LocalKey}", "EnableFirewall"))));
    }

    /// <summary>The settings keep saying "on" when the service is off, and then nothing is filtered. Group Policy wins over the local setting.</summary>
    internal static bool? On(string? service, int? policy, int? local) =>
        service is "stopped" or "disabled" ? false : (policy ?? local) is { } value ? value == 1 : null;

    /// <summary>The older firewall policy calls the private profile StandardProfile, as the local settings do.</summary>
    private static int? Policy(string key, string olderKey, string name) =>
        Reg.Int(RegistryHive.LocalMachine, $@"{GroupPolicy}\{key}", name) ?? Reg.Int(RegistryHive.LocalMachine, $@"{GroupPolicy}\{olderKey}", name);

    public static FirewallReport Read()
    {
        var notes = new List<string>();
        var (_, enabled) = State(notes);
        var blockByDefault = new List<string>();
        foreach (var (label, _, local, policy) in Profiles)
        {
            var outbound = Policy(policy, local, "DefaultOutboundAction") ?? Reg.Int(RegistryHive.LocalMachine, $@"{LocalPolicy}\{local}", "DefaultOutboundAction");
            if (outbound == 1 && enabled[label] != false)
                blockByDefault.Add(label);
        }

        var active = new List<string>();
        var outboundBlocks = new List<FirewallRule>();
        var inboundBlocks = 0;
        try
        {
            dynamic? policy = Com.Create("HNetCfg.FwPolicy2");
            if (policy is null)
            {
                notes.Add("Firewall rules could not be read.");
            }
            else
            {
                int current = policy.CurrentProfileTypes;
                active.AddRange(Profiles.Where(p => (current & p.Bit) != 0).Select(p => p.Label));

                foreach (dynamic rule in policy.Rules)
                {
                    // NET_FW_ACTION_BLOCK is 0; directions are 1 (in) and 2 (out).
                    if (!(bool)rule.Enabled || (int)rule.Action != 0 || ((int)rule.Profiles & current) == 0)
                        continue;

                    if ((int)rule.Direction == 1)
                    {
                        inboundBlocks++;
                        continue;
                    }

                    outboundBlocks.Add(Describe((object)rule));
                }
            }
        }
        catch (COMException)
        {
            notes.Add("Firewall rules could not be read (is the Windows Defender Firewall service running?).");
        }

        blockByDefault.RemoveAll(label => active.Count > 0 && !active.Contains(label));
        return new FirewallReport
        {
            Enabled = enabled,
            OtherFirewall = SecurityCollector.OtherFirewall(enabled, notes),
            ActiveProfiles = active,
            BlockOutboundByDefault = blockByDefault,
            OutboundBlockRules = WithLocalIds(outboundBlocks, notes),
            InboundBlockRules = inboundBlocks,
            Notes = notes,
        };
    }

    internal static FirewallRule Describe(object comRule)
    {
        dynamic rule = comRule;
        var program = Text((object?)rule.ApplicationName);
        var service = Text((object?)rule.serviceName);
        var protocol = ProtocolName((int)rule.Protocol);
        var remoteAddresses = Text((object?)rule.RemoteAddresses) ?? "*";
        var remotePorts = protocol is "TCP" or "UDP" ? Text((object?)rule.RemotePorts) ?? "*" : "*";
        // A rule can name a Store app instead of a program. One for a local address, a kind of adapter or some users
        // doesn't block everything either.
        var allPrograms = program is null && service is null && Text((object?)rule.LocalAppPackageId) is null;
        var everywhere = remoteAddresses == "*" && Text((object?)rule.LocalAddresses) is null && Text((object?)rule.LocalPorts) is null
            && Text((object?)rule.LocalUserAuthorizedList) is null && rule.Interfaces is null && Text((object?)rule.InterfaceTypes) is null or "All";

        return new FirewallRule(
            Id: null,
            DisplayName: Text((object?)rule.Name) ?? "(unnamed)",
            Protocol: protocol,
            Program: program,
            Service: service,
            RemoteAddresses: remoteAddresses,
            RemotePorts: remotePorts,
            Group: Text((object?)rule.Grouping),
            AppliesToAllPrograms: allPrograms,
            BlocksWeb: allPrograms && everywhere && (protocol is "TCP" or "Any") && (CoversPort(remotePorts, 443) || CoversPort(remotePorts, 80)),
            BlocksDns: allPrograms && everywhere && (protocol is "UDP" or "Any") && CoversPort(remotePorts, 53));
    }

    /// <summary>
    /// The COM interface has no rule IDs, so local rules' IDs come from WMI, matched by display name.
    /// Rules from Group Policy have no local ID and can only be changed by whoever manages the policy.
    /// </summary>
    private static List<FirewallRule> WithLocalIds(List<FirewallRule> rules, List<string> notes)
    {
        if (rules.Count == 0)
            return rules;

        var ids = Wmi.Query(@"root\StandardCimv2", "SELECT InstanceID, DisplayName FROM MSFT_NetFirewallRule WHERE Action = 4 AND Enabled = 1 AND Direction = 2", notes, "Firewall rule names")
            .Select(rule => (Id: Wmi.Str(rule, "InstanceID"), Name: Wmi.Str(rule, "DisplayName")))
            .Where(rule => rule.Id is not null && rule.Name is not null)
            .ToLookup(rule => rule.Name!, rule => rule.Id!, StringComparer.Ordinal);

        return rules.Select(rule => ids[rule.DisplayName].ToList() is [var id] ? rule with { Id = id } : rule).ToList();
    }

    /// <summary>True when a port list such as "80,443,8000-8080" or "*" includes the port.</summary>
    internal static bool CoversPort(string ports, int port)
    {
        foreach (var part in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*")
                return true;

            var range = part.Split('-', 2);
            if (int.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out var low)
                && int.TryParse(range[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var high)
                && port >= low && port <= high)
            {
                return true;
            }
        }

        return false;
    }

    internal static string ProtocolName(int protocol) => protocol switch
    {
        6 => "TCP",
        17 => "UDP",
        256 => "Any",
        1 => "ICMPv4",
        58 => "ICMPv6",
        _ => protocol.ToString(CultureInfo.InvariantCulture),
    };

    private static string? Text(object? value) => value is string { Length: > 0 } text && text != "*" ? text : null;
}
