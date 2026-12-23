using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Accounts;

public sealed record LocalAccount(string Name, bool Enabled, string Source, bool? Administrator, bool PasswordRequired, DateTime? LastSignIn)
{
    public bool BuiltIn { get; init; }
}

public sealed record ProfileInfo(string Path, bool Loaded, DateTime? LastUsed, string Account)
{
    /// <summary>Windows signed in with a temporary profile, or marked the profile as corrupt.</summary>
    public string? Problem { get; init; }
}

public sealed record SignInInfo
{
    /// <summary>"Only allow Windows Hello sign-in for Microsoft accounts": on means the PIN can't be removed and the password option is hidden.</summary>
    public bool HelloOnlyForMicrosoftAccounts { get; init; }

    public bool? BiometricService { get; init; }
}

public sealed record UacInfo(bool On, string Level);

public sealed record AccountsReport
{
    public string CurrentUser { get; init; } = "";
    public bool CurrentUserIsAdministrator { get; init; }
    public bool RunningElevated { get; init; }
    public List<LocalAccount> Accounts { get; init; } = [];

    /// <summary>Members of the Administrators group that aren't local accounts, such as a domain group. Null when the group couldn't be read.</summary>
    public List<string>? OtherAdministrators { get; init; }

    public SignInInfo SignIn { get; init; } = new();
    public UacInfo? Uac { get; init; }
    public List<ProfileInfo> Profiles { get; init; } = [];

    /// <summary>What is broken now. Findings has the rest: advice and possible causes.</summary>
    public List<string> Problems { get; init; } = [];
    public List<string> Findings { get; init; } = [];
    public List<string> Notes { get; init; } = [];
}

/// <summary>Local accounts, administrators, sign-in options, UAC and user profiles. Read-only.</summary>
public static class AccountsCollector
{
    internal static readonly string[] BuiltInNames = ["Administrator", "Guest", "DefaultAccount", "WDAGUtilityAccount"];

    public static AccountsReport Collect()
    {
        var notes = new List<string>();
        var administrators = Administrators();
        if (administrators is null)
            notes.Add("The Administrators group couldn't be read, so it isn't known who is an administrator.");
        var accounts = Accounts(notes, administrators);
        var bySid = accounts.ToDictionary(a => a.Sid, a => a.Account, StringComparer.OrdinalIgnoreCase);

        var profiles = Wmi.Query(Wmi.Cimv2, "SELECT SID, LocalPath, Loaded, LastUseTime, Special, Status FROM Win32_UserProfile", notes, "User profiles")
            .Where(p => Wmi.Bool(p, "Special") != true)
            .Select(p =>
            {
                var sid = Wmi.Str(p, "SID") ?? "";
                var status = Wmi.Int(p, "Status") ?? 0;
                return new ProfileInfo(
                    Wmi.Str(p, "LocalPath") ?? "",
                    Wmi.Bool(p, "Loaded") == true,
                    Wmi.Date(p, "LastUseTime"),
                    Owner(sid, bySid, Resolve))
                {
                    Problem = (status & 1) != 0 ? "temporary" : (status & 8) != 0 ? "corrupt" : null,
                };
            })
            .OrderByDescending(p => p.LastUsed)
            .ToList();

        var report = new AccountsReport
        {
            CurrentUser = Environment.UserName,
            CurrentUserIsAdministrator = Elevation.UserIsAdministrator(),
            RunningElevated = Elevation.IsElevated(),
            Accounts = accounts.Select(a => a.Account).ToList(),
            OtherAdministrators = Others(administrators, bySid, Resolve),
            SignIn = new SignInInfo
            {
                HelloOnlyForMicrosoftAccounts = Reg.Int(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device", "DevicePasswordLessBuildVersion") == 2,
                BiometricService = Wmi.Query(Wmi.Cimv2, "SELECT State FROM Win32_Service WHERE Name = 'WbioSrvc'", notes, "Biometric service").Select(s => Wmi.Str(s, "State") == "Running").Cast<bool?>().FirstOrDefault(),
            },
            Uac = Uac(),
            Profiles = profiles,
            Notes = notes,
        };
        return report with { Problems = Problems(report), Findings = Findings(report) };
    }

    internal sealed record RawAccount(string Sid, LocalAccount Account);

    private static readonly TimeSpan AccountsTimeout = TimeSpan.FromSeconds(60); // takes under a second, but a fresh or busy PC needed more than 15

    /// <summary>Local accounts with their source (local or Microsoft account) through Windows PowerShell's LocalAccounts module, which reads them from Windows' account database.</summary>
    internal static List<RawAccount> Accounts(List<string> notes, IReadOnlyCollection<string>? administrators, string? powerShellHome = null)
    {
        var home = powerShellHome ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
        if (!Directory.Exists(Path.Combine(home, "Modules", "Microsoft.PowerShell.LocalAccounts")))
        {
            notes.Add("Windows PowerShell's LocalAccounts module isn't on this PC (some Windows editions leave it out), so local accounts can't be listed.");
            return [];
        }

        // Import both modules explicitly by path so a fresh profile doesn't trigger full-PSModulePath command discovery;
        // use plain hashtables so Constrained Language Mode works, and emit errors on a single unwrapped stderr line.
        const string Script = "$ErrorActionPreference = 'Stop'; " + ProcessRunner.PowerShellUtf8 + "try { " +
            "Import-Module \"$PSHOME\\Modules\\Microsoft.PowerShell.Utility\", \"$PSHOME\\Modules\\Microsoft.PowerShell.LocalAccounts\" -ErrorAction Stop; " +
            "@(Get-LocalUser | ForEach-Object { @{ Name = $_.Name; Sid = \"$($_.SID)\"; Enabled = $_.Enabled; Source = \"$($_.PrincipalSource)\"; " +
            "PasswordRequired = $_.PasswordRequired; LastLogon = if ($_.LastLogon) { $_.LastLogon.ToString('o') } else { $null } } }) | ConvertTo-Json -Compress " +
            "} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        var result = ProcessRunner.Run(
            Path.Combine(home, "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-Command", Script],
            AccountsTimeout,
            notes);
        return ParseAccounts(result, notes, administrators);
    }

    internal static List<RawAccount> ParseAccounts(ProcessResult? result, List<string> notes, IReadOnlyCollection<string>? administrators = null)
    {
        if (result is null)
        {
            notes.Add("Couldn't list local accounts (powershell.exe didn't start).");
            return [];
        }

        if (result.TimedOut)
        {
            notes.Add(FailureNote($"timed out after {AccountsTimeout.TotalSeconds:0} s", result.Error));
            return [];
        }

        var json = result.Output.Trim();
        if (json.Length == 0)
        {
            notes.Add(FailureNote(result.ExitCode != 0 ? $"powershell.exe exited with code {result.ExitCode}" : "powershell.exe returned no output", result.Error));
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json.StartsWith('[') ? json : $"[{json}]");
            var accounts = doc.RootElement.EnumerateArray().Select(e =>
            {
                var name = e.GetProperty("Name").GetString() ?? "";
                DateTime? last = e.TryGetProperty("LastLogon", out var l) && l.ValueKind == JsonValueKind.String && DateTime.TryParse(l.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : null;
                var source = e.GetProperty("Source").GetString() switch { "MicrosoftAccount" => "Microsoft account", "AzureAD" => "work or school account", _ => "local" };
                var sid = e.GetProperty("Sid").GetString() ?? "";
                return new RawAccount(
                    sid,
                    new LocalAccount(name, e.GetProperty("Enabled").GetBoolean(), source, administrators?.Contains(sid, StringComparer.OrdinalIgnoreCase), e.GetProperty("PasswordRequired").GetBoolean(), last)
                    {
                        BuiltIn = BuiltInNames.Contains(name, StringComparer.OrdinalIgnoreCase) || sid.EndsWith("-500", StringComparison.Ordinal),
                    });
            }).ToList();

            if (accounts.Count == 0)
                notes.Add(FailureNote("powershell.exe returned no accounts", result.Error));
            return accounts;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            notes.Add(FailureNote(ex.Message, result.Error));
            return [];
        }
    }

    private static string FailureNote(string fallback, string? error)
    {
        var line = FirstLine(error);
        if (line is null)
            return $"Couldn't list local accounts ({fallback}).";
        return fallback.StartsWith("timed out", StringComparison.Ordinal)
            ? $"Couldn't list local accounts ({fallback}: {line})."
            : $"Couldn't list local accounts ({line}).";
    }

    internal static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var line = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return line is null ? null : line.Length <= 240 ? line : line[..237] + "...";
    }

    /// <summary>
    /// Whose profile it is. "(no account)" means that the account was deleted, which is only known for IDs that this
    /// PC gave out. A domain, work or school account that can't be looked up now is "(unknown account)".
    /// </summary>
    internal static string Owner(string sid, IReadOnlyDictionary<string, LocalAccount> accounts, Func<string, string?> lookUp)
    {
        if (accounts.TryGetValue(sid, out var account))
            return account.Name;
        if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !sid.StartsWith("S-1-12-1-", StringComparison.Ordinal))
            return "(service)";
        return lookUp(sid) ?? (accounts.Keys.Any(local => Issuer(local) == Issuer(sid)) ? "(no account)" : "(unknown account)");
    }

    /// <summary>The administrators that aren't local accounts. A deleted one stays in the group and can't sign in, so it's left out.</summary>
    internal static List<string>? Others(List<string>? administrators, IReadOnlyDictionary<string, LocalAccount> accounts, Func<string, string?> lookUp) =>
        administrators?.Where(sid => !accounts.ContainsKey(sid) && Owner(sid, accounts, lookUp) != "(no account)").Select(sid => lookUp(sid) ?? sid).ToList();

    /// <summary>An account ID without its last number: the PC or the domain that made the account.</summary>
    private static string Issuer(string sid) => sid[..Math.Max(0, sid.LastIndexOf('-'))];

    /// <summary>
    /// The account IDs in the Administrators group, or null when it can't be read. Asks for IDs only:
    /// Get-LocalGroupMember gives up on the whole group when one member is an account that no longer exists.
    /// </summary>
    internal static List<string>? Administrators()
    {
        string group;
        try
        {
            group = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount)).Value.Split('\\')[^1];
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return null;
        }

        var buffer = IntPtr.Zero;
        try
        {
            if (NetLocalGroupGetMembers(null, group, 0, out buffer, -1, out var read, out var total, IntPtr.Zero) != 0 || read != total)
                return null;
            return [.. Enumerable.Range(0, read).Select(i => new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)).Value)];
        }
        finally
        {
            _ = NetApiBufferFree(buffer);
        }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? server, string group, int level, out IntPtr buffer, int preferredLength, out int read, out int total, IntPtr resume);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    private static string? Resolve(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value.Split('\\')[^1];
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException)
        {
            return null;
        }
    }

    private static UacInfo Uac()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var lua = Reg.Int(RegistryHive.LocalMachine, key, "EnableLUA") ?? 1;
        var consent = Reg.Int(RegistryHive.LocalMachine, key, "ConsentPromptBehaviorAdmin") ?? 5;
        var secure = Reg.Int(RegistryHive.LocalMachine, key, "PromptOnSecureDesktop") ?? 1;
        var level = lua == 0 ? "off (apps run with full rights; many Store apps won't start)"
            : consent == 0 ? "never notify"
            : consent == 2 ? "always notify"
            : consent == 5 && secure == 1 ? "default (notify when apps make changes, dimmed desktop)"
            : consent == 5 ? "notify without dimming the desktop"
            : $"custom (ConsentPromptBehaviorAdmin {consent})";
        return new UacInfo(lua != 0, level);
    }

    /// <summary>The security report says this too, in the same words, so that the checkup shows it once.</summary>
    internal const string UacOff = "User Account Control is off: every program runs with full admin rights, and Store apps may not start. Turn it back on in Control Panel > User Accounts > Change User Account Control settings, or set EnableLUA to 1 under HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System with registry.machine-value.set (a hazard: the plan asks first), then restart.";

    internal static List<string> Problems(AccountsReport r)
    {
        var problems = new List<string>();
        foreach (var profile in r.Profiles.Where(p => p.Problem == "temporary"))
            problems.Add($"{profile.Account} is signed in with a temporary profile ({profile.Path}): files saved there disappear at sign-out. Usually a damaged profile in the registry (ProfileList) or a disk error; sign out and in once, then follow the temporary profile steps in the jumpbag skill's accounts playbook.");
        return problems;
    }

    internal static List<string> Findings(AccountsReport r)
    {
        var findings = new List<string>();

        if (r.SignIn.HelloOnlyForMicrosoftAccounts && r.Accounts.Any(a => a.Enabled && a.Source == "Microsoft account"))
            findings.Add("\"Only allow Windows Hello sign-in for Microsoft accounts\" is on, which is why the PIN's Remove button is greyed out and the password sign-in option is hidden. accounts.hello-only.disable turns it off (undo turns it back on); then the PIN can be removed in Settings > Accounts > Sign-in options.");

        var people = r.Accounts.Where(a => a.Enabled && !a.BuiltIn).ToList();
        var admins = people.Where(a => a.Administrator == true).ToList();
        if (people.Count > 0 && r.OtherAdministrators is { Count: 0 } && !r.Accounts.Any(a => a.Enabled && a.Administrator == true))
            findings.Add("No enabled account is an administrator, so nobody can approve changes that need admin rights. Use another admin account, or Settings > System > Recovery > Advanced startup > Command Prompt to recover one.");
        if (people.Count > 1 && admins.Count == people.Count)
            findings.Add($"Every account on this PC is an administrator ({string.Join(", ", admins.Select(a => a.Name))}). Others in the household are safer as standard users: accounts.admin.revoke name=\"<account>\".");
        foreach (var account in people.Where(a => a.Source == "local" && !a.PasswordRequired))
            findings.Add($"Windows lets {account.Name} have an empty password. JumpBag doesn't know whether it has one. If it has none, anyone at this PC can sign in to it: set one in Settings > Accounts.");

        if (r.Uac is { On: false })
            findings.Add(UacOff);

        var orphans = r.Profiles.Where(p => p.Account == "(no account)" && !p.Loaded).ToList();
        if (orphans.Count > 0)
            findings.Add($"{orphans.Count} profile folder(s) belong to accounts that no longer exist: {string.Join(", ", orphans.Select(o => o.Path))}. Copy anything wanted out of them, then remove them in System Properties > Advanced > User Profiles > Settings (deleting the folder by hand leaves the registry entry behind).");

        return findings;
    }
}
