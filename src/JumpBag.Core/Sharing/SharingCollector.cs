using JumpBag.Core.Insight;
using JumpBag.Core.Network;
using Microsoft.Win32;

namespace JumpBag.Core.Sharing;

/// <summary>A connected network's firewall profile and its name (for Wi-Fi, usually the network's SSID).</summary>
public sealed record NetworkProfile(string Adapter, string Category, string Internet, string? NetworkName = null);

/// <summary>A Windows firewall rule group (inbound) and the profiles its enabled rules cover.</summary>
public sealed record FirewallGroup(string Name, int Rules, int Enabled, List<string> EnabledFor);

public sealed record ShareInfo(string Name, string? Path, string? Description);

public sealed record SmbSettings
{
    public bool ClientRequiresSigning { get; init; }
    public bool GuestLogonsAllowed { get; init; }
    public bool ServerRequiresSigning { get; init; }
    public string Smb1 { get; init; } = "unknown";
}

public sealed record RemoteDesktopInfo
{
    /// <summary>Windows Home can connect to other PCs but can't be connected to.</summary>
    public bool CanHost { get; init; }

    public string Edition { get; init; } = "";
    public bool Enabled { get; init; }

    /// <summary>A policy decides whether it's on, and the setting on this PC doesn't count.</summary>
    public bool SetByPolicy { get; init; }

    public bool NetworkLevelAuthentication { get; init; }
    public int Port { get; init; } = 3389;
    public string? Service { get; init; }
    public FirewallGroup? Firewall { get; init; }

    /// <summary>Credential Guard blocks saved passwords for Remote Desktop connections from this PC.</summary>
    public bool? CredentialGuard { get; init; }
}

public sealed record SharingReport
{
    public List<NetworkProfile> Networks { get; init; } = [];

    /// <summary>Whether the firewall is on at all, for each kind of network. Where it's off, the rules block nothing.</summary>
    public Dictionary<string, bool?> FirewallOn { get; init; } = [];

    public List<FirewallGroup> Firewall { get; init; } = [];
    public List<string> Services { get; init; } = [];
    public List<ShareInfo> Shares { get; init; } = [];
    public List<string> MappedDrives { get; init; } = [];
    public SmbSettings Smb { get; init; } = new();
    public RemoteDesktopInfo RemoteDesktop { get; init; } = new();

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>File sharing between PCs and Remote Desktop: what lets other PCs see and reach this one, and what lets it reach them. Read-only.</summary>
public static class SharingCollector
{
    // Firewall rule groups by their resource names, which don't change with the display language.
    public const string FileSharingGroup = "@FirewallAPI.dll,-28502";
    public const string DiscoveryGroup = "@FirewallAPI.dll,-32752";
    public const string RemoteDesktopGroup = "@FirewallAPI.dll,-28752";

    private const string StandardCimv2 = @"root\StandardCimv2";

    public static SharingReport Collect()
    {
        var notes = new List<string>();

        var networks = Wmi.Query(StandardCimv2, "SELECT Name, InterfaceAlias, NetworkCategory, IPv4Connectivity FROM MSFT_NetConnectionProfile", notes, "Network profiles")
            .Select(p => new NetworkProfile(
                Wmi.Str(p, "InterfaceAlias") ?? "",
                Wmi.Int(p, "NetworkCategory") switch { 0 => "Public", 1 => "Private", 2 => "Domain", _ => "unknown" },
                Wmi.Int(p, "IPv4Connectivity") switch { 4 => "internet", 3 => "local network only", 1 => "none", _ => "limited" },
                Wmi.Str(p, "Name")))
            .ToList();

        var groups = new[] { ("File and Printer Sharing", FileSharingGroup), ("Network Discovery", DiscoveryGroup), ("Remote Desktop", RemoteDesktopGroup) }
            .Select(g => Group(g.Item1, g.Item2, notes))
            .ToList();

        var services = Wmi.Query(Wmi.Cimv2, "SELECT Name, State, StartMode FROM Win32_Service WHERE Name = 'LanmanServer' OR Name = 'LanmanWorkstation' OR Name = 'FDResPub' OR Name = 'fdPHost' OR Name = 'SSDPSRV' OR Name = 'TermService'", notes, "Sharing services")
            .Select(s => $"{Wmi.Str(s, "Name")}: {Wmi.Str(s, "State")?.ToLowerInvariant()}, start {Wmi.Str(s, "StartMode")?.ToLowerInvariant()}")
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Type 0 = a folder shared by someone; the administrative shares (C$, ADMIN$, IPC$) are left out.
        var shares = Wmi.Query(Wmi.Cimv2, "SELECT Name, Path, Description, Type FROM Win32_Share WHERE Type = 0", notes, "Shares")
            .Select(s => new ShareInfo(Wmi.Str(s, "Name") ?? "", Wmi.Str(s, "Path"), Wmi.Str(s, "Description")))
            .Where(s => !s.Name.EndsWith('$'))
            .ToList();

        var mapped = Wmi.Query(Wmi.Cimv2, "SELECT Name, ProviderName FROM Win32_MappedLogicalDisk", notes, "Mapped drives")
            .Select(d => $"{Wmi.Str(d, "Name")} {Wmi.Str(d, "ProviderName")}")
            .ToList();

        var smb = new SmbSettings
        {
            ClientRequiresSigning = Flag(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature")
                || Flag(@"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "RequireSecuritySignature"),
            GuestLogonsAllowed = Policy(@"SOFTWARE\Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth")
                ?? Flag(@"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters", "AllowInsecureGuestAuth"),
            ServerRequiresSigning = Flag(@"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "RequireSecuritySignature"),
            Smb1 = Wmi.Query(Wmi.Cimv2, "SELECT InstallState FROM Win32_OptionalFeature WHERE Name = 'SMB1Protocol'", notes, "SMB1")
                .Select(f => Wmi.Int(f, "InstallState") switch { 1 => "on", 2 => "off", 3 => "not available", _ => "unknown" })
                .FirstOrDefault() ?? "unknown",
        };

        var edition = Reg.Str(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID") ?? "";
        var guard = Wmi.Query(@"root\Microsoft\Windows\DeviceGuard", "SELECT SecurityServicesRunning FROM Win32_DeviceGuard", notes, "Device Guard").FirstOrDefault();
        var (rdpOn, rdpByPolicy) = RemoteDesktop();
        var rdp = new RemoteDesktopInfo
        {
            Edition = edition,
            CanHost = !edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase),
            Enabled = rdpOn == true,
            SetByPolicy = rdpByPolicy,
            NetworkLevelAuthentication = (Reg.Int(RegistryHive.LocalMachine, RdpPolicy, "UserAuthentication")
                ?? Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication")) != 0,
            Port = Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "PortNumber") ?? 3389,
            Service = services.FirstOrDefault(s => s.StartsWith("TermService", StringComparison.OrdinalIgnoreCase)),
            Firewall = groups.FirstOrDefault(g => g.Name == "Remote Desktop"),
            CredentialGuard = guard is null ? null : Wmi.Value(guard, "SecurityServicesRunning") is Array a && a.Cast<object>().Select(Convert.ToInt32).Contains(1),
        };

        var report = new SharingReport
        {
            Networks = networks,
            FirewallOn = FirewallRules.State(notes).On,
            Firewall = groups,
            Services = services,
            Shares = shares,
            MappedDrives = mapped,
            Smb = smb,
            RemoteDesktop = rdp,
            Notes = notes,
        };
        return report with { Problems = Problems(report), Findings = Findings(report) };
    }

    private const string RdpPolicy = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";

    /// <summary>Whether this PC accepts Remote Desktop (null when Windows doesn't say), and whether a policy decides it.</summary>
    internal static (bool? On, bool ByPolicy) RemoteDesktop() => RemoteDesktop(
        Reg.Int(RegistryHive.LocalMachine, RdpPolicy, "fDenyTSConnections"),
        Reg.Int(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections"));

    internal static (bool? On, bool ByPolicy) RemoteDesktop(int? policy, int? local) =>
        ((policy ?? local) is { } denied ? denied == 0 : null, policy is not null);

    private static bool Flag(string path, string name) => Reg.Int(RegistryHive.LocalMachine, path, name) == 1;

    private static bool? Policy(string path, string name) => Reg.Int(RegistryHive.LocalMachine, path, name) is { } v ? v == 1 : null;

    private static FirewallGroup Group(string name, string group, List<string> notes) =>
        Group(name, Wmi.Query(StandardCimv2, $"SELECT InstanceID, Enabled, Profiles, Direction, Action FROM MSFT_NetFirewallRule WHERE RuleGroup = '{group}'", notes, $"{name} firewall rules")
            .Where(r => Wmi.Int(r, "Direction") == 1) // inbound
            .Where(r => Wmi.Int(r, "Action") != 4) // a block rule opens nothing
            .Select(r => (Wmi.Str(r, "InstanceID"), Wmi.Int(r, "Enabled") == 1, Wmi.Int(r, "Profiles") ?? 0))
            .ToList());

    /// <summary>
    /// Network Discovery's Teredo rules, which a clean Windows 11 turns on for Public networks only. They don't make
    /// discovery open on Public networks, so they don't count toward the profiles a group is on for.
    /// </summary>
    private static readonly HashSet<string> WindowsDefaultPublicRules = new(StringComparer.OrdinalIgnoreCase)
    {
        "NETDIS-SSDPSrv-In-UDP-Teredo",
        "NETDIS-UPnPHost-In-TCP-Teredo",
    };

    /// <summary>A group's inbound rules (ID, enabled, profile bits): how many are on, and for which profiles.</summary>
    internal static FirewallGroup Group(string name, IReadOnlyList<(string? Id, bool Enabled, int Profiles)> rules)
    {
        var enabled = rules.Where(r => r.Enabled).ToList();
        var profiles = enabled.Where(r => r.Id is null || !WindowsDefaultPublicRules.Contains(r.Id))
            .Aggregate(0, (all, r) => all | (r.Profiles == 0 ? 7 : r.Profiles));
        return new FirewallGroup(name, rules.Count, enabled.Count, ProfileNames(profiles));
    }

    /// <summary>Firewall profile bits: 1 Domain, 2 Private, 4 Public (0 means all).</summary>
    internal static List<string> ProfileNames(int bits)
    {
        var names = new List<string>();
        if ((bits & 1) != 0)
            names.Add("Domain");
        if ((bits & 2) != 0)
            names.Add("Private");
        if ((bits & 4) != 0)
            names.Add("Public");
        return names;
    }

    internal static List<string> Problems(SharingReport r)
    {
        var problems = new List<string>();
        if (r.Services.Any(s => s.StartsWith("LanmanServer", StringComparison.OrdinalIgnoreCase) && s.Contains("disabled", StringComparison.Ordinal)))
            problems.Add("The Server service (LanmanServer) is disabled, so nothing on this PC can be shared, often after a tuning tool: services.start-type.set name=LanmanServer start_type=Automatic.");
        return problems;
    }

    internal static List<string> Findings(SharingReport r)
    {
        var findings = new List<string>();
        var current = r.Networks.Select(n => n.Category).Distinct().ToList();
        FirewallGroup? Find(string name) => r.Firewall.FirstOrDefault(g => g.Name == name);
        bool Filtered(string category) => r.FirewallOn.GetValueOrDefault(category.ToLowerInvariant()) != false;
        bool OnFor(FirewallGroup? g, string profile) => !Filtered(profile) || (g is not null && g.EnabledFor.Contains(profile));

        var unfiltered = r.Networks.Where(n => !Filtered(n.Category)).ToList();
        var reachable = new[] { r.RemoteDesktop.Enabled ? "Remote Desktop" : null, r.Shares.Count > 0 ? $"the shared folders ({string.Join(", ", r.Shares.Select(s => s.Name))})" : null }.OfType<string>().ToList();
        if (unfiltered.Count > 0 && reachable.Count > 0)
            findings.Add($"Windows Firewall is off for {string.Join(" and ", unfiltered.Select(n => n.Category).Distinct())} networks, so other PCs on {string.Join(" and ", unfiltered.Select(n => n.Adapter))} can reach {string.Join(" and ", reachable)}, whatever the firewall's rules say. Windows Security > Firewall & network protection turns it on.");

        foreach (var network in r.Networks.Where(n => n.Category == "Public" && r.Shares.Count > 0 && !OnFor(Find("File and Printer Sharing"), "Public")))
            findings.Add($"{network.Adapter} is on a Public network, {(OnFor(Find("Network Discovery"), "Public") ? "where the firewall blocks File and Printer Sharing, so other PCs can't open its shares" : "so this PC hides from other PCs and they can't reach its shares")}. On your own home or office network, sharing.network-profile.set adapter=\"{network.Adapter}\" category=Private; leave it Public on networks you don't trust.");

        var onPrivate = current.Contains("Private");
        if (onPrivate && !OnFor(Find("Network Discovery"), "Private"))
            findings.Add("Network Discovery is off for Private networks, so this PC doesn't appear in other PCs' Network folder and doesn't see theirs: sharing.discovery.enable.");
        if (onPrivate && r.Shares.Count > 0 && !OnFor(Find("File and Printer Sharing"), "Private"))
            findings.Add($"This PC shares {string.Join(", ", r.Shares.Select(s => s.Name))}, but File and Printer Sharing is blocked by the firewall on Private networks, so other PCs can't open them: sharing.file-sharing.enable.");
        // Stopped is Windows' default; it only matters where this PC should be listed: a Private network with discovery on.
        if (onPrivate && OnFor(Find("Network Discovery"), "Private") && r.Services.Any(s => s.StartsWith("FDResPub", StringComparison.OrdinalIgnoreCase) && !s.Contains("running", StringComparison.Ordinal)))
            findings.Add("Function Discovery Resource Publication isn't running, so other PCs don't list this one in Network even though sharing works by \\\\name: sharing.discovery.enable starts it.");

        if (r.Smb.Smb1 == "on")
            findings.Add("SMB1 is on. It's the protocol WannaCry spread through, and Windows turns it off by default. Very old NAS boxes and printers need it; update or replace them and turn SMB1 off.");
        if (r.Smb.ClientRequiresSigning && !r.Smb.GuestLogonsAllowed)
            findings.Add("This PC requires SMB signing and refuses guest (no-password) logons, the Windows 11 24H2 defaults. NAS boxes and routers that share without a user name fail with \"You can't access this shared folder because your organization's security policies block unauthenticated guest access\" or 0x80070035. Best fix: give the share a user name and password on the NAS.");

        foreach (var g in r.Firewall.Where(g => g.Name is "File and Printer Sharing" or "Network Discovery" && g.EnabledFor.Contains("Public")))
            findings.Add($"{g.Name} is open on Public networks too, such as café or hotel Wi-Fi. {(g.Name == "Network Discovery" ? "sharing.discovery.enable" : "sharing.file-sharing.enable")} limits it to Private networks.");

        var rdp = r.RemoteDesktop;
        if (rdp.SetByPolicy)
            findings.Add($"A policy turns Remote Desktop {(rdp.Enabled ? "on" : "off")}, so Windows ignores the switch in Settings, which sharing.rdp.enable and sharing.rdp.disable change. get_policies shows who manages this PC.");
        if (rdp.Enabled)
        {
            if (!rdp.NetworkLevelAuthentication)
                findings.Add("Remote Desktop accepts connections without Network Level Authentication, which lets anyone who reaches the port load the sign-in screen and probe it. Turn NLA on (sharing.rdp.enable keeps it on).");
            if (rdp.Firewall is { } fw && fw.Enabled == 0 && (current.Count == 0 || current.Any(Filtered)))
                findings.Add("Remote Desktop is on but its firewall rules are off, so connections time out: sharing.rdp.enable opens them for Private and Domain networks.");
            if (rdp.Firewall is { } open && open.EnabledFor.Contains("Public"))
                findings.Add("Remote Desktop is open on Public networks too, such as café or hotel Wi-Fi. sharing.rdp.enable limits it to Private and Domain networks.");
            if (rdp.Port != 3389)
                findings.Add($"Remote Desktop listens on port {rdp.Port}, not 3389; connect with <pc>:{rdp.Port}, and the firewall rules must allow that port.");
        }
        else if (!rdp.CanHost)
        {
            findings.Add($"This is Windows {rdp.Edition} (Home), which can connect to other PCs but can't be connected to by Remote Desktop. Quick Assist (built in) or another remote-access app works instead, or an upgrade to Pro.");
        }

        if (rdp.CredentialGuard == true)
            findings.Add("Credential Guard is on, so Remote Desktop from this PC can't use saved passwords (\"Windows Defender Credential Guard does not allow using saved credentials\"). Type the password when asked, or sign in with Windows Hello or a smart card; turning Credential Guard off to keep saving passwords weakens protection against credential theft.");

        return findings;
    }
}
