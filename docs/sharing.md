# File sharing, Remote Desktop, accounts and permissions

File sharing between PCs and Remote Desktop have a read-only tool, `get_sharing_status` (`jumpbag sharing`); the **sharing** pack; and the **sharing** playbook. Accounts, sign-in and permissions are covered further down.

## get_sharing_status

| Section | What it shows |
| --- | --- |
| `networks` | Each connected network's name (for Wi-Fi, its SSID), firewall profile (Public, Private, Domain) and connectivity |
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

Every action saves each firewall rule's on/off state and profiles (sorted, so captures compare exactly) and the settings it changes. Undo puts them back. Because they touch the network, each has a 15-second safety net: if the router stops answering, the change is reverted. The NetConnection module (`Set-NetConnectionProfile`) joins the Windows modules the engine imports for scripts.

SMB1 is never turned on. Guest logons and SMB signing are explained, not changed: the skill steers to a user name and password on the NAS.

Some Windows builds ship their File and Printer Sharing rules as single "Private, Public" rules, so turning them on as they are would open file sharing on Public networks too. Enabling narrows each rule to Private (discovery too), the check after the change names any rule that is off or open on Public, and `get_sharing_status` flags groups open on Public.

Windows Server has no discovery or file sharing rules for Private networks. There, both actions say so and change nothing.

Unit tests cover the findings and run the real capture functions in the engine's script session against the machine's firewall (two reads must compare equal, which is what undo relies on).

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
| `accounts.uac.set level` | `always`, `default`, `no-dim` or `never`, the four levels of Control Panel's slider. UAC itself stays on; lowering the level is a `security` hazard |

Account names are checked before they reach a WMI filter or `net localgroup`. Typical findings: the setting that greys out removing the PIN, and a `defaultuser100000` folder left by Windows Setup with no account behind it.

## Ownership and permissions

`get_permissions path` (`jumpbag permissions <path>`) shows an item's owner (flagged when it's an account this PC doesn't know), each permission rule with its rights in plain words (including the "for new items" rules Windows stores as generic bits), and whether your account can open it.

`permissions.ownership.take path` (Confirm, admin) makes the signed-in account the owner of a folder tree or file and grants it full control, item by item, with the engine's `Grant-ItemOwnership`. That uses the take-ownership and restore privileges, so it also works on files whose permissions name only the old PC's account, or no one; icacls doesn't use them, and its `/grant /T` skips files that don't inherit from their folder. Afterwards every item is checked, not just the folder. Before the change, the engine's `Get-ItemSecurity` saves every item's owner and permissions as SDDL (reading them with the backup privilege where administrators aren't allowed to). Undo writes them back with `Set-ItemSecurity`, which enables the restore privilege for the call. That privilege is needed because owners from another PC can't be named, and icacls refuses to set them ("No mapping between account names and security IDs"). Parents are restored before children, so inherited permissions come out identical.

Hazards, named in the plan and run only with `--yes`: Windows, Program Files, ProgramData, System Volume Information and the Recycle Bin (`system-files`), and the folder that holds all profiles or another account's profile (`other-account`).

Refused: drive roots, trees over 2,000 items, where undo couldn't stay exact, and folders even an administrator can't list, because their permissions can't be saved first.

A test takes over a scratch tree owned by a made-up account from "another PC" and undoes it through the engine, and checks every item's owner and permissions come back byte for byte.
