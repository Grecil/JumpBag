using System.Text.Json.Nodes;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>What a snapshot made for posting in public leaves out, and that the rest still makes sense.</summary>
public sealed class RedactorPrivacyTests
{
    private static Redactor New(string maker = "LENOVO") =>
        new("samantha", @"C:\Users\sam_000", "DESKTOP-9Q2", "CONTOSO", [@"C:\Users\Alex Lee", @"C:\Users\kid"], maker);

    [Fact]
    public void AddressesAreHiddenAndSayWhatKindTheyWere()
    {
        var node = JsonNode.Parse("""
            {"networkAdapters":[
              {"name":"Wi-Fi","ipv4Addresses":["192.168.0.100"],"gateways":["192.168.0.1","fe80::1c2d:3e4f%12"],"dnsServers":["192.168.0.1","8.8.8.8","2606:4700:4700::1111"]},
              {"name":"Ethernet","ipv4Addresses":["169.254.110.9","100.101.5.6","81.2.69.142","127.0.0.1","0.0.0.0","255.255.255.0"],"gateways":[],"dnsServers":["2a02:c7c:1234::53"]}]}
            """)!;

        New().Apply(node);

        var wifi = node["networkAdapters"]![0]!;
        var ethernet = node["networkAdapters"]![1]!;
        Assert.Equal(["<private ip>"], Strings(wifi["ipv4Addresses"]));
        Assert.Equal(["<private ip 2>", "<link-local ip>"], Strings(wifi["gateways"]));
        Assert.Equal(["<private ip 2>", "8.8.8.8", "2606:4700:4700::1111"], Strings(wifi["dnsServers"])); // the router is the DNS server too
        Assert.Equal(["<link-local ip 2>", "<private ip 3>", "<public ip>", "127.0.0.1", "0.0.0.0", "255.255.255.0"], Strings(ethernet["ipv4Addresses"]));
        Assert.Equal(["<public ip 2>"], Strings(ethernet["dnsServers"]));
    }

    [Fact]
    public void AnAddressInASentenceIsHiddenButAVersionIsNot()
    {
        var redactor = New();

        Assert.Equal("--host=<private ip>:8080 --peer [<public ip>]", redactor.Apply("--host=10.1.2.3:8080 --peer [2a02:c7c:1234::7]"));
        Assert.Equal(@"C:\Tools\5.1.26.12\tool.exe, version: 10.0.1.5, v2.2.11.7", redactor.Apply(@"C:\Tools\5.1.26.12\tool.exe, version: 10.0.1.5, v2.2.11.7"));
        Assert.Equal(@"\\<private ip>\media", redactor.Apply(@"\\10.1.2.3\media"));
        Assert.Equal("Crashed at 12:30:45 in std::vector", redactor.Apply("Crashed at 12:30:45 in std::vector"));

        var node = JsonNode.Parse("""{"name":"Game 2.55.0.3","version":"2.55.0.3","driverVersion":"10.0.22.5"}""")!;
        redactor.Apply(node);
        Assert.Equal("Game 2.55.0.3", node["name"]!.GetValue<string>());
        Assert.Equal("2.55.0.3", node["version"]!.GetValue<string>());
        Assert.Equal("10.0.22.5", node["driverVersion"]!.GetValue<string>());
    }

    [Fact]
    public void OtherAccountsAreToldApartButNotNamed()
    {
        var redactor = New();

        Assert.Equal(@"C:\Users\<user>\x and C:\Users\<user 2>\Videos and C:\Users\<user 3>", redactor.Apply(@"C:\Users\sam_000\x and C:\Users\Alex Lee\Videos and C:\Users\kid"));
        Assert.Equal(@"D:/Users/<user 4>/y", redactor.Apply("D:/Users/jo/y"));
        Assert.Equal(@"C:\Users\Public\Desktop, C:\Users\Default", redactor.Apply(@"C:\Users\Public\Desktop, C:\Users\Default"));
        Assert.Equal(@"<computer>\<user 3>, <domain>\<user>, <domain>\<user 5>", redactor.Apply(@"DESKTOP-9Q2\kid, CONTOSO\samantha, contoso\j.smith"));
        Assert.Equal(@"NT AUTHORITY\SYSTEM", redactor.Apply(@"NT AUTHORITY\SYSTEM"));
    }

    [Fact]
    public void TheUserNameIsHiddenAnywhereUnlessItIsAlsoThePcsBrand()
    {
        Assert.Equal(@"\Backup <user>", New().Apply(@"\Backup Samantha"));
        Assert.Equal("samanthas", New().Apply("samanthas")); // part of a longer word

        var brand = new Redactor("Lenovo", @"C:\Users\Lenovo", "DESKTOP-9Q2", null, [], "LENOVO 82NL");
        Assert.Equal("Lenovo Vantage", brand.Apply("Lenovo Vantage"));
        Assert.Equal(@"C:\Users\<user>", brand.Apply(@"C:\Users\Lenovo"));
    }

    [Fact]
    public void AccountIdsAreHiddenAndWindowsOwnAreNot()
    {
        var redactor = New();

        Assert.Equal("MicrosoftEdgeUpdateTaskUser<sid>Core", redactor.Apply("MicrosoftEdgeUpdateTaskUserS-1-5-21-1004336348-1177238915-682003330-1001Core"));
        Assert.Equal("<sid>, <sid 2>, S-1-5-18, S-1-5-32-544", redactor.Apply("S-1-5-21-1004336348-1177238915-682003330-1001, S-1-12-1-11-22-33-44, S-1-5-18, S-1-5-32-544"));
    }

    [Fact]
    public void NamesThatAPersonGaveToDrivesAndConnectionsAreHidden()
    {
        var node = JsonNode.Parse("""
            {"volumes":[{"drive":"D:\\","label":"Alex photos"},{"drive":"E:\\","label":"Work"}],
             "disk":{"volumes":[{"drive":"D:\\","label":"Alex photos"}],"hotspots":[{"label":"cache"}]},
             "networkAdapters":[{"name":"Contoso VPN","description":"Contoso VPN","type":"Ppp"},{"name":"vEthernet (Default Switch)","description":"Hyper-V Virtual Ethernet Adapter"},{"name":"Ethernet 2","description":"TAP-Windows Adapter V9"},{"name":"home-wg","description":"WireGuard Tunnel"}],
             "apps":[{"name":"Contoso VPN"}]}
            """)!;

        New().Apply(node);

        Assert.Equal("<volume>", (string?)node["volumes"]![0]!["label"]);
        Assert.Equal("<volume 2>", (string?)node["volumes"]![1]!["label"]);
        Assert.Equal("<volume>", (string?)node["disk"]!["volumes"]![0]!["label"]);
        Assert.Equal("cache", (string?)node["disk"]!["hotspots"]![0]!["label"]);
        var adapters = node["networkAdapters"]!;
        Assert.Equal(("<adapter>", "<adapter>"), ((string?)adapters[0]!["name"], (string?)adapters[0]!["description"])); // a Windows VPN repeats its name
        Assert.Equal("vEthernet (Default Switch)", (string?)adapters[1]!["name"]);
        Assert.Equal(("Ethernet 2", "TAP-Windows Adapter V9"), ((string?)adapters[2]!["name"], (string?)adapters[2]!["description"]));
        Assert.Equal(("<adapter 2>", "WireGuard Tunnel"), ((string?)adapters[3]!["name"], (string?)adapters[3]!["description"]));
    }

    [Fact]
    public void TheSameThingKeepsItsPlaceholder()
    {
        var node = JsonNode.Parse("""{"a":{"ssid":"Home"},"b":{"networkName":"Cafe"},"c":{"ssid":"Home","macAddress":"AA-BB-CC-DD-EE-FF"},"d":"aa:bb:cc:dd:ee:ff and 11:22:33:44:55:66, me@example.com, you@example.com, ME@example.com"}""")!;

        New().Apply(node);

        Assert.Equal("<network>", (string?)node["a"]!["ssid"]);
        Assert.Equal("<network 2>", (string?)node["b"]!["networkName"]);
        Assert.Equal("<network>", (string?)node["c"]!["ssid"]);
        Assert.Equal("<address>", (string?)node["c"]!["macAddress"]);
        Assert.Equal("<address> and <address 2>, <email>, <email 2>, <email>", (string?)node["d"]);
    }

    private static string[] Strings(JsonNode? node) => [.. node!.AsArray().Select(n => n!.GetValue<string>())];
}
