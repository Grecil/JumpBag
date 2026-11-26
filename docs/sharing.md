# File sharing and Remote Desktop (phase 7)

Phase 7's first half covers the most-viewed gap in the demand data ([demand.md](demand.md)): file sharing between PCs (378 views a day) and Remote Desktop (397). It has a read-only tool, `get_sharing_status` (`jumpbag sharing`); the **sharing** pack; and the **sharing** playbook. Accounts, sign-in and permissions are the second half.

## get_sharing_status

| Section | What it shows |
| --- | --- |
| `networks` | Each connected adapter's firewall profile (Public, Private, Domain) and connectivity. The network's name (often the Wi-Fi name) isn't collected |
| `firewall` | The File and Printer Sharing, Network Discovery and Remote Desktop inbound rule groups: how many rules, how many are on, and for which profiles. Groups are matched by resource name (`@FirewallAPI.dll,-28502` and so on), so it works in any display language |
| `services`, `shares`, `mappedDrives` | Server, Workstation, the discovery services and Remote Desktop's service; folders this PC shares (not the hidden admin shares); mapped drives |
| `smb` | Whether this PC requires SMB signing and allows guest logons (why a NAS stops working on Windows 11 24H2), and SMB1 |
| `remoteDesktop` | Whether this edition can host it, on or off, Network Level Authentication, port, firewall, and Credential Guard (which blocks saved passwords for RDP from this PC) |

## The sharing pack

| Action | Tier | Notes |
| --- | --- | --- |
| `sharing.network-profile.set adapter category` | Confirm | Private or Public |
| `sharing.discovery.enable` | Confirm | Network Discovery rules for Private networks only; the announcing service set to start automatically |
| `sharing.file-sharing.enable` | Confirm | File and Printer Sharing rules for Private networks only |
| `sharing.rdp.enable` | Confirm | NLA kept on; firewall rules limited to Private and Domain (Windows ships them for every profile) |
| `sharing.rdp.disable` | Auto + undo | Refused inside a Remote Desktop session |

Every action saves each firewall rule's on/off state and profiles (sorted, so captures compare exactly) and the settings it changes. Undo puts them back. Because they touch the network, each has a 15-second safety net: if the router stops answering, the change is reverted. The NetConnection module (`Set-NetConnectionProfile`) joins the trusted Windows modules the engine imports for constrained scripts.

SMB1 is never turned on. Guest logons and SMB signing are explained, not changed: the skill steers to a user name and password on the NAS.

## Tested

- 468 unit tests pass, including the findings and the real capture functions run in the constrained session against this PC's firewall (two reads compare equal, which is what undo relies on).
- Live on this PC (read-only): Wi-Fi on a Private network, Network Discovery on for Private, File and Printer Sharing off, no user shares, SMB1 off, and Remote Desktop off with NLA on and Pro able to host it. All correct, with no findings.
- Live on 2026-11-24, with the user's go-ahead:
  - **Remote Desktop:** `sharing.rdp.enable` turned it on with NLA kept and the two user-mode rules narrowed to Domain and Private. Port 3389 listened, and the router check passed. Undo restored the setting, NLA and all three rules exactly.
  - **File sharing:** the first run found that this Windows build ships its File and Printer Sharing rules as single "Private, Public" rules, so turning them on would have opened file sharing on Public networks too. The check after the change failed, and the engine rolled back by itself. Enabling now also narrows each rule to Private (discovery too), the check names any rule that is off or open on Public, and `get_sharing_status` flags groups open on Public. The rerun turned on 15 rules for Private only, and undo restored every rule exactly.

## Accounts and sign-in

`get_accounts` (`jumpbag accounts`) lists:
- local accounts: enabled, local, Microsoft or work account, administrator, password required, last sign-in;
- whether the current user is an administrator and running elevated;
- "only allow Windows Hello sign-in for Microsoft accounts" (why the PIN can't be removed) and the biometric service;
- the UAC level;
- user profiles, flagging temporary and corrupt ones and folders whose account was deleted.

Accounts come from Windows PowerShell's LocalAccounts module, the only reliable source for local versus Microsoft account. Account names are shown, because acting on an account needs its name. Passwords and PINs are never read or set.

The **accounts** pack (Confirm tier, undo):

| Action | Notes |
| --- | --- |
| `accounts.hello-only.disable` | Sets `DevicePasswordLessBuildVersion` to 0 so the PIN can be removed and password sign-in returns |
| `accounts.admin.grant name` | Adds an enabled, non-built-in local account to Administrators (found by SID, so any display language) |
| `accounts.admin.revoke name` | Refused for the signed-in account and the last enabled administrator |

Account names are checked before they reach a WMI filter or `net localgroup`. On the PC this was built on, the tool found the setting that greys out removing the PIN, and a `defaultuser100000` folder left by Windows Setup with no account behind it.

Live on 2026-11-25, with the user's go-ahead:

- `accounts.hello-only.disable`: the setting went from 2 to 0, `get_accounts` showed "only Windows Hello" off, and undo put 2 back.
- Admin rights, on a temporary standard account (the user typed its password; it was deleted afterwards): grant and undo; then grant, revoke, undo the revoke and undo the grant, each read back from the Administrators group. Revoking the signed-in account and a name that could break out of a WMI filter were both refused before anything changed.
- The first revoke was refused with "isn't an administrator" although it was one: the list of administrators reached `Where-Object` as one item, so no one counted, and the last-admin guard couldn't have counted either. Fixed (`Get-EnabledAdminNames`) with an engine test that runs it in the constrained session.

## Ownership and permissions

`get_permissions path` (`jumpbag permissions <path>`) shows an item's owner (flagged when it's an account this PC doesn't know), each permission rule with its rights in plain words (including the "for new items" rules Windows stores as generic bits), and whether your account can open it.

`permissions.ownership.take path` (Confirm, admin) makes the signed-in account the owner of a folder tree or file and grants it full control, using icacls. Before that, the engine's `Get-ItemSecurity` saves every item's owner and permissions as SDDL. Undo writes them back with `Set-ItemSecurity`, which enables the restore privilege for the call. That privilege is needed because owners from another PC can't be named, and icacls refuses to set them ("No mapping between account names and security IDs"). Parents are restored before children, so inherited permissions come out identical.

Refused:
- Windows, Program Files and ProgramData (also inside `Set-ItemSecurity` itself);
- drive roots, System Volume Information and the Recycle Bin;
- the folder that holds all profiles, and other accounts' profiles on this PC;
- trees over 2,000 items.

Tested: a scratch tree owned by a made-up account from "another PC" was taken over and undone through the engine, and every item's owner and permissions came back byte for byte. That test caught a structure-packing bug in the privilege code and an empty `Get-Acl` SDDL in ConstrainedLanguage, both fixed.
