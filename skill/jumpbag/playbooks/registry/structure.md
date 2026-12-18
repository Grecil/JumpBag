# How the registry works

## Hives

The registry is a tree. Its top levels are **hives**. Two of them matter for almost every setting.

| Hive | Short | Holds | Who can write |
| --- | --- | --- | --- |
| HKEY_CURRENT_USER | HKCU | The signed-in user's settings: Explorer, theme, mouse, per-user apps | That user, no admin needed |
| HKEY_LOCAL_MACHINE | HKLM | Machine-wide settings: drivers, services, installed apps, system policy | Administrators only |
| HKEY_CLASSES_ROOT | HKCR | File types and COM classes. A merged *view* of HKLM\Software\Classes and HKCU\Software\Classes | Write the underlying key instead (per user: HKCU\Software\Classes) |
| HKEY_USERS | HKU | Every loaded user profile; HKCU is one of these | Not used by the registry pack |
| HKEY_CURRENT_CONFIG | HKCC | Current hardware profile, a view into HKLM | Not used |

The same setting can exist in both HKCU and HKLM. The HKLM copy usually applies to everyone; the HKCU copy to one user. When both exist, policies decide which one wins (see below).

## Keys and values

- A **key** is a folder: `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced`.
- A **value** is a named setting inside a key: `HideFileExt`.
- Each key also has an unnamed **(Default)** value. In the registry pack, write it as `name=(default)`.

PowerShell needs a colon after the hive (`HKCU:\Software\...`). `reg.exe` uses no colon (`HKCU\Software\...`). The registry pack accepts both, plus the long names.

## Value types

| Registry type | Pack `type=` | Holds | Example `value=` |
| --- | --- | --- | --- |
| REG_SZ | `String` | Text | `value=Dark` |
| REG_EXPAND_SZ | `ExpandString` | Text with `%VARIABLES%`, expanded when read | `value=%USERPROFILE%\Tools` |
| REG_DWORD | `DWord` | 32-bit number, most on/off switches | `value=1` |
| REG_QWORD | `QWord` | 64-bit number | `value=4294967296` |
| REG_MULTI_SZ | `MultiString` | A list of strings | `value=a,b,c` |
| REG_BINARY | `Binary` | Raw bytes | `value=3,0,0,0` (decimal bytes) |

**Use the type Windows expects.** Writing `1` as a String where Windows reads a DWord silently does nothing. Some settings are strings of digits; for example, everything under `HKCU\Control Panel\Mouse` is a String. Read the current value first to see its type.

## 32-bit and 64-bit views

On 64-bit Windows, 32-bit programs reading `HKLM\SOFTWARE\...` are redirected to `HKLM\SOFTWARE\WOW6432Node\...`. When a setting is for a 32-bit app, the key may live under `WOW6432Node`. HKCU is mostly not redirected.

## Policies versus preferences

- **Preferences** are the normal settings an app or Windows reads, such as `...\Explorer\Advanced`.
- **Policies** live under `HKLM\SOFTWARE\Policies\...` or `HKCU\Software\Policies\...`, and under `...\CurrentVersion\Policies\...`. They are what Group Policy and MDM write, and they **override preferences** and usually grey out the matching option in Settings.
- On a work or school PC, Group Policy or Intune may rewrite policy keys at the next refresh (often every 90 minutes), undoing a manual edit. `gpresult /r` (read-only) shows whether policies are applied.
- Some policies only work on certain editions. For example, `AllowTelemetry=0` is ignored on Home and Pro.

## Permissions, hazard keys and TrustedInstaller

- HKLM needs administrator rights (the `machine` actions declare this).
- Some keys belong to **TrustedInstaller**, and even administrators can't write them until they take ownership. That works (`jumpbag` doesn't stop it), but save the key's permissions first (`Get-Acl | Export-Clixml`) so they can be put back: servicing and updates expect them.
- Windows 11 also blocks writes to a few keys with a protection driver (UCPD), for example default-app choices and some taskbar settings. A write fails with "access denied" even as admin. Use Settings for these.
- **Hazard keys** run only after the user's yes (`--yes`): security settings (UAC, Defender, firewall, LSA, Secure Boot, BCD, VBS) and places malware hides (Winlogon shell, Image File Execution Options, AppInit_DLLs, BootExecute, per-user handlers used for UAC bypasses). The plan names the risk and the way back. The list is in `src/JumpBag.Core/Safety/Hazards.cs`.

## When a change takes effect

| What reads it | When it applies |
| --- | --- |
| Most Explorer and taskbar settings | Immediately, after an Explorer refresh, or after restarting Explorer |
| `HKCU\Control Panel\*` (mouse, keyboard, desktop) | After signing out and back in |
| Environment variables | In newly started programs only |
| Services, drivers, `HKLM\SYSTEM\...` | Usually after a reboot |
| Policies | After `gpupdate`, a sign-out or a reboot, depending on the policy |
| An app's own settings | When that app restarts |

When a change "doesn't work," the setting usually just hasn't been reloaded yet.
