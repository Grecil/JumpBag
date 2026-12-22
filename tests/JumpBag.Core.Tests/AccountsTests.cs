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
        Assert.StartsWith("Windows lets Spare have an empty password", finding, StringComparison.Ordinal);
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
        Assert.Contains(AccountsCollector.Problems(report), f => f.Contains("temporary profile", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains(@"C:\Users\defaultuser100000", StringComparison.Ordinal) && f.Contains("User Profiles", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadsThisMachine()
    {
        var report = AccountsCollector.Collect();

        Assert.NotNull(report.Uac);
        Assert.Contains(report.Accounts, a => a.Name.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExplainsEmptyAccountListFromStderrOrTimeout()
    {
        var timeoutNotes = new List<string>();
        Assert.Empty(AccountsCollector.ParseAccounts(new ProcessResult(-1, "", "", TimedOut: true), timeoutNotes));
        Assert.Contains(timeoutNotes, n => n.Contains("timed out after 15 s", StringComparison.Ordinal));

        var stderrNotes = new List<string>();
        var err = "The specified module 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\Modules\\Microsoft.PowerShell.LocalAccounts' was not loaded because no valid module file was found in any module directory.\r\n";
        Assert.Empty(AccountsCollector.ParseAccounts(new ProcessResult(1, "", err, TimedOut: false), stderrNotes));
        Assert.Single(stderrNotes);
        Assert.Equal($"Couldn't list local accounts ({err.Trim()}).", stderrNotes[0]);

        var missingModuleNotes = new List<string>();
        Assert.Empty(AccountsCollector.Accounts(missingModuleNotes, null, Path.Combine(scratch, "no-powershell")));
        Assert.Equal(["Windows PowerShell's LocalAccounts module isn't on this PC (some Windows editions leave it out), so local accounts can't be listed."], missingModuleNotes);

        var emptyNotes = new List<string>();
        Assert.Empty(AccountsCollector.ParseAccounts(new ProcessResult(0, "", "", TimedOut: false), emptyNotes));
        Assert.Contains(emptyNotes, n => n.Contains("returned no output", StringComparison.Ordinal));

        var nullNotes = new List<string>();
        Assert.Empty(AccountsCollector.ParseAccounts(null, nullNotes));
        Assert.Contains(nullNotes, n => n.Contains("didn't start", StringComparison.Ordinal));

        var emptyJsonNotes = new List<string>();
        Assert.Empty(AccountsCollector.ParseAccounts(new ProcessResult(0, "[]", "", TimedOut: false), emptyJsonNotes));
        Assert.Contains(emptyJsonNotes, n => n.Contains("returned no accounts", StringComparison.Ordinal));
    }

    [Fact]
    public void ParsesSingleObjectAndArrayAccountJson()
    {
        var single = """{"Name":"Sam","Sid":"S-1-5-21-1-1001","Enabled":true,"Source":"MicrosoftAccount","PasswordRequired":true,"LastLogon":null}""";
        var singleNotes = new List<string>();
        var singleParsed = AccountsCollector.ParseAccounts(new ProcessResult(0, single, "", TimedOut: false), singleNotes, ["S-1-5-21-1-1001"]);
        Assert.Empty(singleNotes);
        var sam = Assert.Single(singleParsed);
        Assert.Equal(("S-1-5-21-1-1001", "Sam", "Microsoft account", true, false),
            (sam.Sid, sam.Account.Name, sam.Account.Source, sam.Account.Administrator, sam.Account.BuiltIn));

        var array = """[{"Name":"AdminLocal","Sid":"S-1-5-21-1-500","Enabled":false,"Source":"Local","PasswordRequired":true,"LastLogon":"2026-12-01T10:00:00.0000000Z"},{"Name":"WorkUser","Sid":"S-1-12-1-2","Enabled":true,"Source":"AzureAD","PasswordRequired":true,"LastLogon":null}]""";
        var arrayNotes = new List<string>();
        var arrayParsed = AccountsCollector.ParseAccounts(new ProcessResult(0, array, "", TimedOut: false), arrayNotes);
        Assert.Empty(arrayNotes);
        Assert.Equal(2, arrayParsed.Count);
        Assert.True(arrayParsed[0].Account.BuiltIn);
        Assert.Equal("local", arrayParsed[0].Account.Source);
        Assert.NotNull(arrayParsed[0].Account.LastSignIn);
        Assert.Equal("work or school account", arrayParsed[1].Account.Source);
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
