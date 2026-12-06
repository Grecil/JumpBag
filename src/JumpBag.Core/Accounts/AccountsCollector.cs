using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Accounts;

public sealed record LocalAccount(string Name, bool Enabled, string Source, bool Administrator, bool PasswordRequired, DateTime? LastSignIn)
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
    public SignInInfo SignIn { get; init; } = new();
    public UacInfo? Uac { get; init; }
    public List<ProfileInfo> Profiles { get; init; } = [];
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
        var accounts = Accounts(notes);
        var current = WindowsIdentity.GetCurrent();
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
                    bySid.TryGetValue(sid, out var a) ? a.Name : sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) ? Resolve(sid) ?? "(no account)" : "(service)")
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
            SignIn = new SignInInfo
            {
                HelloOnlyForMicrosoftAccounts = Reg.Int(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device", "DevicePasswordLessBuildVersion") == 2,
                BiometricService = Wmi.Query(Wmi.Cimv2, "SELECT State FROM Win32_Service WHERE Name = 'WbioSrvc'", notes, "Biometric service").Select(s => Wmi.Str(s, "State") == "Running").Cast<bool?>().FirstOrDefault(),
            },
            Uac = Uac(),
            Profiles = profiles,
            Notes = notes,
        };
        current.Dispose();
        return report with { Findings = Findings(report) };
    }

    internal sealed record RawAccount(string Sid, LocalAccount Account);

    private static readonly TimeSpan AccountsTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Local accounts with their source (local or Microsoft account) through Windows PowerShell's LocalAccounts module, which reads them from Windows' account database.</summary>
    internal static List<RawAccount> Accounts(List<string> notes, string? powerShellHome = null)
    {
        var home = powerShellHome ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
        if (!Directory.Exists(Path.Combine(home, "Modules", "Microsoft.PowerShell.LocalAccounts")))
        {
            notes.Add("Windows PowerShell's LocalAccounts module isn't on this PC (some Windows editions leave it out), so local accounts can't be listed.");
            return [];
        }

        // Import both modules explicitly by path so a fresh profile doesn't trigger full-PSModulePath command discovery;
        // use plain hashtables so Constrained Language Mode works, and emit errors on a single unwrapped stderr line.
        const string Script = "$ErrorActionPreference = 'Stop'; try { " +
            "Import-Module \"$PSHOME\\Modules\\Microsoft.PowerShell.Utility\", \"$PSHOME\\Modules\\Microsoft.PowerShell.LocalAccounts\" -ErrorAction Stop; " +
            "$admins = @(Get-LocalGroupMember -SID S-1-5-32-544 -ErrorAction SilentlyContinue | ForEach-Object { \"$($_.SID)\" }); " +
            "@(Get-LocalUser | ForEach-Object { @{ Name = $_.Name; Sid = \"$($_.SID)\"; Enabled = $_.Enabled; Source = \"$($_.PrincipalSource)\"; " +
            "PasswordRequired = $_.PasswordRequired; LastLogon = if ($_.LastLogon) { $_.LastLogon.ToString('o') } else { $null }; Admin = $admins -contains \"$($_.SID)\" } }) | ConvertTo-Json -Compress " +
            "} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        var result = ProcessRunner.Run(
            Path.Combine(home, "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-Command", Script],
            AccountsTimeout,
            notes);
        return ParseAccounts(result, notes);
    }

    internal static List<RawAccount> ParseAccounts(ProcessResult? result, List<string> notes)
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
                return new RawAccount(
                    e.GetProperty("Sid").GetString() ?? "",
                    new LocalAccount(name, e.GetProperty("Enabled").GetBoolean(), source, e.GetProperty("Admin").GetBoolean(), e.GetProperty("PasswordRequired").GetBoolean(), last)
                    {
                        BuiltIn = BuiltInNames.Contains(name, StringComparer.OrdinalIgnoreCase) || (e.GetProperty("Sid").GetString() ?? "").EndsWith("-500", StringComparison.Ordinal),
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

    internal static List<string> Findings(AccountsReport r)
    {
        var findings = new List<string>();

        if (r.SignIn.HelloOnlyForMicrosoftAccounts && r.Accounts.Any(a => a.Enabled && a.Source == "Microsoft account"))
            findings.Add("\"Only allow Windows Hello sign-in for Microsoft accounts\" is on, which is why the PIN's Remove button is greyed out and the password sign-in option is hidden. accounts.hello-only.disable turns it off (undo turns it back on); then the PIN can be removed in Settings > Accounts > Sign-in options.");

        var people = r.Accounts.Where(a => a.Enabled && !a.BuiltIn).ToList();
        var admins = people.Where(a => a.Administrator).ToList();
        if (admins.Count == 0 && people.Count > 0)
            findings.Add("No enabled account is an administrator, so nobody can approve changes that need admin rights. Use another admin account, or Settings > System > Recovery > Advanced startup > Command Prompt to recover one.");
        if (people.Count > 1 && admins.Count == people.Count)
            findings.Add($"Every account on this PC is an administrator ({string.Join(", ", admins.Select(a => a.Name))}). Others in the household are safer as standard users: accounts.admin.revoke name=\"<account>\".");
        foreach (var account in people.Where(a => a.Source == "local" && !a.PasswordRequired))
            findings.Add($"{account.Name} can be signed in without a password. Fine on a PC nobody else touches; otherwise set one in Settings > Accounts.");

        if (r.Uac is { On: false })
            findings.Add("User Account Control is off: every program runs with full admin rights, and Store apps may not start. Turn it back on in Control Panel > User Accounts > Change User Account Control settings, or set EnableLUA to 1 under HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System with registry.machine-value.set (a hazard: the plan asks first), then restart.");

        foreach (var profile in r.Profiles.Where(p => p.Problem == "temporary"))
            findings.Add($"{profile.Account} is signed in with a temporary profile ({profile.Path}): files saved there disappear at sign-out. Usually a damaged profile in the registry (ProfileList) or a disk error; sign out and in once, then follow the temporary profile steps in the jumpbag skill's accounts playbook.");

        var orphans = r.Profiles.Where(p => p.Account == "(no account)" && !p.Loaded).ToList();
        if (orphans.Count > 0)
            findings.Add($"{orphans.Count} profile folder(s) belong to accounts that no longer exist: {string.Join(", ", orphans.Select(o => o.Path))}. Copy anything wanted out of them, then remove them in System Properties > Advanced > User Profiles > Settings (deleting the folder by hand leaves the registry entry behind).");

        return findings;
    }
}
