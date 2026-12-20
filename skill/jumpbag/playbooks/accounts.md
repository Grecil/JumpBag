<!-- Use for: Help with Windows accounts, sign-in and file permissions - "Access denied" on folders from another PC or an old drive (taking ownership with undo), removing or resetting a PIN (Remove greyed out), Windows Hello, signing in with a password again, Microsoft account versus local account, who is an administrator and making someone a standard user, UAC prompts, "You've been signed in with a temporary profile", and leftover profile folders such as defaultuser0. Use when the user mentions their PIN, password, sign-in options, Windows Hello, admin rights, UAC, a temporary profile, or accounts on the PC. -->

# Accounts and sign-in

## Rules

- **Look first:** `get_accounts`. It's read-only and shows local accounts (local or Microsoft, admin, password, last sign-in), sign-in settings, UAC and profiles. Passwords and PINs can't be read. A local account's password can be reset from an elevated shell (`net user <name> *`) when the user asks. Warn them first: a local password reset (unlike changing a password you still know) can lose files encrypted with EFS, saved passwords and stored certificates, unless the EFS certificate is backed up or a recovery agent is set up. A Microsoft account's password is reset at account.microsoft.com, with the PC online at the next sign-in.
- **Changes go through the accounts pack** (Confirm tier, undo):
  - `accounts.hello-only.disable`: turns off "only allow Windows Hello sign-in for Microsoft accounts", so the PIN can be removed and the password option comes back.
  - `accounts.admin.grant name="<account>"` and `accounts.admin.revoke name="<account>"`. Revoking is refused for the signed-in account and the last enabled admin. Built-in accounts aren't touched. Takes effect at that account's next sign-in.
- **Never** turn UAC off, enable the built-in Administrator account, or create accounts for the user without asking. Creating accounts and family settings stay in Settings, Accounts.

## PIN and Windows Hello

| Question | Answer |
| --- | --- |
| Remove under PIN is greyed out | "Only allow Windows Hello sign-in for Microsoft accounts" is on (`signIn.helloOnlyForMicrosoftAccounts`): `accounts.hello-only.disable`, sign out and in, then Settings, Accounts, Sign-in options, PIN, Remove |
| Forgot the PIN | "I forgot my PIN" on the sign-in screen (needs the Microsoft account password or the local account's security questions) |
| PIN "isn't available" / error 0x80090016 or similar | Windows Hello's key store is damaged. Settings, Accounts, Sign-in options, PIN, "I forgot my PIN" re-creates it. If that fails, the user (as admin) can clear `C:\Windows\ServiceProfiles\LocalService\AppData\Local\Microsoft\Ngc` from an elevated prompt, which resets every PIN on the PC. Explain that before they do it |
| Face or fingerprint stopped working | `signIn.biometricService` off: the Windows Biometric Service must run. Then remove and set up the face or finger again; check the camera or reader in `get_devices` |
| Sign in with a password instead of the PIN | After `accounts.hello-only.disable`: "Sign-in options" on the sign-in screen, then the key icon |

## Microsoft account or local account

- A **Microsoft account** syncs settings, OneDrive and the BitLocker recovery key. Its password is the online one, and network sharing and Remote Desktop use the email and that password, not the PIN.
- Switching to a **local account**: Settings, Accounts, Your info, "Sign in with a local account instead". Warn first: OneDrive and Store sign-in need a separate sign-in, and **BitLocker / Device Encryption recovery keys** stay saved in the Microsoft account (bitlocker playbook). Make sure the key is accessible before switching.
- Setting up a new PC without a Microsoft account happens before the agent can run. Explain the options but don't try to drive Setup.

## Administrators and UAC

- Daily use as a **standard user**, with a separate admin account, is safer for children or shared PCs: `accounts.admin.revoke` for the others.
- A UAC prompt with no "Yes" button, only a password box, means the account is a standard user. An admin's credentials are needed, or `accounts.admin.grant` run by an admin.
- **The UAC level** (how often it asks): `accounts.uac.set level=always|default|no-dim|never`, the four levels of Control Panel's slider. UAC itself stays on at every level. Lowering it is a hazard: say what it costs (with `never`, any program the user runs can take administrator rights without asking), and suggest a JumpBag session instead when the aim is fewer prompts for the agent's own work.
- The current UAC level is reported (`uac.level`). Changing it is the user's decision: `accounts.uac.set` only after they agree.

## Access denied on files and folders

- **Look first:** `get_permissions path="<folder>"` shows the owner, each rule (account, rights, allow or deny, inherited), whether your account can open it, and whether the owner is an account this PC doesn't know.
- **Data from another PC, an old drive or an earlier Windows install:** the owner and permissions name accounts that no longer exist. `permissions.ownership.take path="<folder>"` (Confirm, admin) makes your account the owner and gives you full control. It saves every item's previous owner and permissions first, and `jumpbag undo` puts them back exactly, including owners this PC can't name.
- It refuses drive roots, folders over 2,000 items (do subfolders one at a time), and folders even an administrator can't list. Windows, Program Files, ProgramData and other people's profiles on this PC are hazards: say what can go wrong, and run it with `--yes` only after the user agrees. For another person's files, suggest asking them to share instead.
- Explorer's own "You don't currently have permission… Continue" button does a similar thing without undo. Prefer the action.
- **Deny rules** win over Allow rules. If `get_permissions` shows one, removing it is the user's step in the folder's Properties, Security, Advanced.
- Never change permissions under Windows, Program Files or ProgramData to "fix" an app. That's a repair problem (repair playbook), not a permissions one.

## Profiles

- **Temporary profile** ("You've been signed in with a temporary profile"): files saved there vanish at sign-out. Usually the profile's registry entry (`HKLM\...\ProfileList\<SID>` with a `.bak` twin) or a disk error. Steps: restart once; check the disk (repair playbook, chkdsk); if it persists, the fix is renaming the `.bak` entry in ProfileList. Export the key first (`reg export`). Neither the registry pack nor `reg.exe` can rename a key, so rename it with `Rename-Item` in PowerShell (in a session or elevated shell) or in `regedit`, after the user agrees.
- **Leftover folders** (`defaultuser0`, `defaultuser100000` from Setup, or deleted accounts): `get_accounts` lists profiles with no account. Copy out anything wanted, then remove them in System Properties, Advanced, User Profiles, Settings, Delete, which also removes the registry entry. Deleting only the folder leaves its registry entry behind, which causes temporary profiles later.
