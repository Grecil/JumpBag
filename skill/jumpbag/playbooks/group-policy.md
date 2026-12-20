<!-- Use for: Explain and work with Group Policy and device management on Windows - why a setting is greyed out or keeps reverting, finding which policy is set and who set it, local policy versus domain policy versus Intune/MDM, where policies live in the registry, and refreshing policy. Use when the user sees "Some settings are managed by your organization", a setting won't stay changed, or asks about gpedit, gpresult or policies. -->

# Group Policy and device management

## Rules

- **Look first: `get_policies`** (read-only). It says whether a domain, Entra ID or MDM manages the PC, lists every policy set (Windows' own defaults left out, MDM included), explains the well-known ones in `explained`, and says who likely set them. `find` narrows the list (`find: "update"`, `find: "camera"`). `gpresult` and `dsregcmd /status` are for detail it doesn't cover.
- **On a work or school PC, don't fight the organization's policy.** It is set on purpose, and changes will be reverted at the next refresh (and may break compliance). Tell the user to ask their IT department.
- On a personal PC, local policy edits go through the registry pack (policy keys under `HKLM\SOFTWARE\Policies` or `HKCU\Software\Policies`; see the registry playbook), or through `gpedit.msc` by the user (not on Home editions).
- Security policies (Defender, firewall, AppLocker, UAC) are hazard keys: the registry pack names them in the plan and needs a yes. Removing one that turns protection *off* (for example `DisableAntiSpyware`) turns it back on; Tamper Protection may block policy-based Defender changes until it's turned off in Windows Security.

## Who manages this PC?

| Check | Command | Meaning |
| --- | --- | --- |
| Joined to a work domain? | `systeminfo | findstr /i "Domain"` or `(Get-CimInstance Win32_ComputerSystem).PartOfDomain` | True: domain Group Policy applies |
| Joined to Entra ID (Azure AD) or enrolled in Intune? | `dsregcmd /status` (look at AzureAdJoined, WorkplaceJoined, and the MDM URLs) | MDM policies apply |
| Any policy at all? | Settings shows "Some of these settings are managed by your organization" | A policy key exists, even on a personal PC, often left by "privacy" tools or old tweaks |

## What is applied

```
gpresult /r                                  # summary for the current user and computer
gpresult /scope computer /r                  # computer part (admin)
gpresult /h "$env:USERPROFILE\Desktop\gp.html"  # full HTML report (admin for the computer part)
```

Look for "Applied Group Policy Objects" (domain) or "Local Group Policy". For MDM, Settings, Accounts, Access work or school, Info, shows the policies an organization pushes, and can create a report.

## Where policies live

| Scope | Registry | Editor |
| --- | --- | --- |
| Computer | `HKLM\SOFTWARE\Policies\...` and `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\...` | gpedit.msc, Computer Configuration |
| User | `HKCU\Software\Policies\...` and `HKCU\Software\Microsoft\Windows\CurrentVersion\Policies\...` | gpedit.msc, User Configuration |
| MDM | `HKLM\SOFTWARE\Microsoft\PolicyManager\current\device\...` | Managed by the MDM service; don't edit |

A policy value overrides the normal setting and usually greys it out in Settings. Removing a leftover policy value (on a personal PC) restores the normal setting: use `registry.user-value.delete` or `registry.machine-value.delete`, after reading what it is.

## Why does my setting keep reverting?

1. A policy sets it: find it in `gpresult /h` or under the Policies keys above.
2. An app rewrites it when it starts or exits (vendor utilities, "optimizer" tools).
3. Windows Update or a feature update reset it.
4. An MDM profile reapplies it every few hours.

## Refreshing

`gpupdate /force` reapplies policy now. Some policies need a sign-out or a reboot (it says so).

## Edition notes

- `gpedit.msc` is on Pro, Enterprise and Education only. On Home, policies can still be set through the registry, but some are ignored on Home (for example, telemetry level 0).
- Many policies only apply to certain editions or builds; read the policy's "Supported on" text in gpedit, or Microsoft's policy CSP documentation.

## Reading `get_policies`

| What it shows | What to do |
| --- | --- |
| `byOrganisation: true` | Work or school PC: explain what the policy does, then send the user to their IT |
| Policies on a PC no organisation manages | Left by gpedit, a privacy or "debloat" tool, an installer, or adware. Read `explained`, confirm with the user which to drop, then `registry.machine-value.delete` / `registry.user-value.delete` one at a time (each undoable) |
| `UseWUServer` / `WUServer` on a home PC | A leftover WSUS server: updates stop (0x8024401C, 0x80244022). Removing both values (and restarting the Windows Update service) brings updates back |
| A browser "managed by your organization", extensions force-installed | Check each extension ID with the user; adware locks itself in this way. Then remove the policy values |
| Task Manager or Registry Editor blocked on a home PC | A classic malware sign: full Defender scan (or offline scan) first, then remove the block |
