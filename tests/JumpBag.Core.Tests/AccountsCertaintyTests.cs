using JumpBag.Core.Accounts;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>What the accounts report claims only when it knows it: no administrator, a deleted account, no password.</summary>
public sealed class AccountsCertaintyTests
{
    private const string Pc = "S-1-5-21-100-200-300";

    private static LocalAccount Person(string name, bool? admin, bool enabled = true, bool builtIn = false) =>
        new(name, enabled, "local", admin, true, null) { BuiltIn = builtIn };

    private static List<string> Findings(List<string>? otherAdministrators, params LocalAccount[] accounts) =>
        AccountsCollector.Findings(new AccountsReport { Accounts = [.. accounts], OtherAdministrators = otherAdministrators });

    [Fact]
    public void SaysThatNobodyIsAnAdministratorOnlyWhenTheWholeGroupIsKnown()
    {
        Assert.Contains(Findings([], Person("Sam", false), Person("Administrator", true, enabled: false, builtIn: true)), f => f.StartsWith("No enabled account is an administrator", StringComparison.Ordinal));

        Assert.Empty(Findings(null, Person("Sam", null))); // the group couldn't be read
        Assert.Empty(Findings([@"CONTOSO\Domain Admins"], Person("Sam", false))); // somebody else can approve
        Assert.Empty(Findings([], Person("Sam", false), Person("Administrator", true, builtIn: true))); // the built-in account is on
    }

    [Fact]
    public void ReadsThePcsAdministratorsEvenWhenSomeAreUnknown()
    {
        var sids = AccountsCollector.Administrators();

        Assert.NotNull(sids);
        Assert.Contains(sids, s => s.EndsWith("-500", StringComparison.Ordinal)); // the built-in account is always a member

        var all = AccountsCollector.ParseAccounts(new ProcessResult(0, $$"""[{"Name":"Sam","Sid":"{{Pc}}-1001","Enabled":true,"Source":"Local","PasswordRequired":true,"LastLogon":null},{"Name":"Kid","Sid":"{{Pc}}-1002","Enabled":true,"Source":"Local","PasswordRequired":true,"LastLogon":null}]""", "", TimedOut: false), [], [$"{Pc}-1001", $"{Pc}-9999"]);
        Assert.Equal([true, false], all.Select(a => a.Account.Administrator));

        var unknown = AccountsCollector.ParseAccounts(new ProcessResult(0, $$"""{"Name":"Sam","Sid":"{{Pc}}-1001","Enabled":true,"Source":"Local","PasswordRequired":true,"LastLogon":null}""", "", TimedOut: false), [], administrators: null);
        Assert.Null(Assert.Single(unknown).Account.Administrator);
    }

    [Theory]
    [InlineData(Pc + "-1001", "Sam")] // a local account
    [InlineData(Pc + "-1007", "(no account)")] // this PC made the ID, and the account is gone
    [InlineData("S-1-5-21-7-8-9-1105", "(unknown account)")] // a domain account that can't be looked up now
    [InlineData("S-1-5-21-7-8-9-1106", @"CONTOSO\j.smith")]
    [InlineData("S-1-12-1-1-2-3-4", "(unknown account)")] // a work or school account
    [InlineData("S-1-5-80-1-2-3-4-5", "(service)")]
    public void AProfileBelongsToADeletedAccountOnlyWhenThisPcMadeTheAccount(string sid, string expected)
    {
        Dictionary<string, LocalAccount> accounts = new() { [$"{Pc}-500"] = Person("Administrator", true), [$"{Pc}-1001"] = Person("Sam", true) };

        Assert.Equal(expected, AccountsCollector.Owner(sid, accounts, s => s.EndsWith("1106", StringComparison.Ordinal) ? @"CONTOSO\j.smith" : null));
        if (expected == "(no account)") // without the list of accounts, nothing is known to be gone
            Assert.Equal("(unknown account)", AccountsCollector.Owner(sid, new Dictionary<string, LocalAccount>(), _ => null));
    }

    [Fact]
    public void ADeletedAdministratorIsNoAdministrator()
    {
        Dictionary<string, LocalAccount> accounts = new() { [$"{Pc}-500"] = Person("Administrator", true), [$"{Pc}-1001"] = Person("Sam", false) };

        Assert.Equal([@"CONTOSO\Domain Admins", "S-1-12-1-1-2-3-4"], AccountsCollector.Others([$"{Pc}-500", $"{Pc}-1007", "S-1-5-21-7-8-9-512", "S-1-12-1-1-2-3-4"], accounts, s => s.EndsWith("-512", StringComparison.Ordinal) ? @"CONTOSO\Domain Admins" : null));
        Assert.Null(AccountsCollector.Others(null, accounts, _ => null));
    }

    [Fact]
    public void AnAccountThatMayHaveAnEmptyPasswordIsntSaidToHaveOne()
    {
        var finding = Assert.Single(Findings([], Person("Sam", true) , Person("Spare", false) with { PasswordRequired = false }));

        Assert.StartsWith("Windows lets Spare have an empty password", finding, StringComparison.Ordinal);
        Assert.Contains("If it has none", finding, StringComparison.Ordinal);
    }
}
