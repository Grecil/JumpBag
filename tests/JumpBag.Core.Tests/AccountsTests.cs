using JumpBag.Core.Accounts;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>Account findings, and the accounts pack's guards run for real. Nothing is changed.</summary>
public sealed class AccountsTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-accounts-tests", Guid.NewGuid().ToString("N"));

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

    private static LocalAccount Person(string name, bool admin, string source = "Microsoft account", bool password = true) =>
        new(name, true, source, admin, password, null);

    [Fact]
    public void ExplainsTheGreyedOutPinRemoveButton()
    {
        var report = new AccountsReport { Accounts = [Person("Sam", true)], SignIn = new SignInInfo { HelloOnlyForMicrosoftAccounts = true } };

        var finding = Assert.Single(AccountsCollector.Findings(report));
        Assert.Contains("Remove button is greyed out", finding, StringComparison.Ordinal);
        Assert.Contains("accounts.hello-only.disable", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void SuggestsStandardUsersWhenEveryoneIsAnAdmin()
    {
        var report = new AccountsReport { Accounts = [Person("Sam", true), Person("Kid", true)] };

        Assert.Contains(AccountsCollector.Findings(report), f => f.Contains("Every account on this PC is an administrator", StringComparison.Ordinal));
    }

    [Fact]
    public void FlagsLocalAccountsWithoutAPasswordButNotMicrosoftAccounts()
    {
        var report = new AccountsReport { Accounts = [Person("Sam", true), Person("Spare", false, "local", password: false)] };

        var finding = Assert.Single(AccountsCollector.Findings(report));
        Assert.StartsWith("Spare can be signed in without a password", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void FlagsTemporaryProfilesAndLeftoverFolders()
    {
        var report = new AccountsReport
        {
            Accounts = [Person("Sam", true)],
            Profiles = [new(@"C:\Users\TEMP", true, null, "Sam") { Problem = "temporary" }, new(@"C:\Users\defaultuser100000", false, null, "(no account)")],
        };

        var findings = AccountsCollector.Findings(report);
        Assert.Contains(findings, f => f.Contains("temporary profile", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains(@"C:\Users\defaultuser100000", StringComparison.Ordinal) && f.Contains("User Profiles", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsThisMachine()
    {
        var report = AccountsCollector.Collect();

        Assert.NotNull(report.Uac);
        Assert.Contains(report.Accounts, a => a.Name.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase));
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    [Fact]
    public void NeverDemotesTheSignedInAccount()
    {
        var action = ActionCatalog.Load(Packs()).Find("accounts.admin.revoke")!;
        using var session = new ScriptSession();

        var error = Assert.Throws<ScriptFailedException>(() => session.Invoke(Path.Combine(action.ActionsDirectory, "accounts.ps1"), "CanRevoke", new Dictionary<string, object?> { ["name"] = Environment.UserName }, action.Manifest.Commands));

        Assert.Contains("signed in with", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsAdminMembershipByGroupSid()
    {
        var action = ActionCatalog.Load(Packs()).Find("accounts.admin.grant")!;
        using var session = new ScriptSession();

        var state = Assert.IsType<System.Collections.Hashtable>(session.Invoke(Path.Combine(action.ActionsDirectory, "accounts.ps1"), "GetAdmin", new Dictionary<string, object?> { ["name"] = Environment.UserName }, action.Manifest.Commands).Last());

        Assert.Equal(JumpBag.Core.Insight.Elevation.UserIsAdministrator(), state["administrator"]);
    }

    [Fact]
    public void RefusesNamesThatCouldEscapeAFilter()
    {
        var action = ActionCatalog.Load(Packs()).Find("accounts.admin.grant")!;
        using var session = new ScriptSession();

        Assert.Throws<ScriptFailedException>(() => session.Invoke(Path.Combine(action.ActionsDirectory, "accounts.ps1"), "CanGrant", new Dictionary<string, object?> { ["name"] = "x' OR Name<>'" }, action.Manifest.Commands));
    }

    [Theory]
    [InlineData("accounts.hello-only.disable", "")]
    [InlineData("accounts.admin.grant", "name=Someone")]
    [InlineData("accounts.admin.revoke", "name=Someone")]
    public void EveryActionPlansCleanly(string actionId, string raw)
    {
        var parameters = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        Assert.True(engine.Plan(actionId, parameters).CanRun);
    }

    [Fact]
    public void ListsEnabledAdministratorsOneByOne()
    {
        // The live revoke test found Get-AdminNames' list reaching Where-Object as one item, so no one
        // counted as an administrator. Run the real helper in the engine's constrained session.
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return; // only an administrator is sure to be in the list

        using var session = new ScriptSession();
        var script = Path.Combine(Packs(), "accounts", "actions", "accounts.ps1");
        var names = session.Invoke(script, "Get-EnabledAdminNames", new Dictionary<string, object?>(), ["Get-CimInstance", "Where-Object", "ForEach-Object"])
            .SelectMany(o => o is System.Collections.IEnumerable list and not string ? list.Cast<object>() : [o!])
            .Select(o => o.ToString()!)
            .ToList();

        Assert.Contains(Environment.UserName, names, StringComparer.OrdinalIgnoreCase);
        Assert.All(names, n => Assert.DoesNotContain(" ", n.Trim(), StringComparison.Ordinal));
    }
}
