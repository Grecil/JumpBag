# File sharing, Remote Desktop, accounts and permissions

This page covers four things: sharing files between PCs, Remote Desktop, accounts and sign-in, and who owns a file.

For sharing and Remote Desktop, the tool is `get_sharing_status` (`jumpbag sharing`). The actions are in the **sharing** pack, and the agent's instructions are in the **sharing** playbook.

## get_sharing_status

| Section | What it shows |
| --- | --- |
| `networks` | Each connected network: its name (the SSID for Wi-Fi), its firewall profile (Public, Private or Domain) and whether it reaches the internet |
| `firewall` | The inbound rule groups for File and Printer Sharing, Network Discovery and Remote Desktop: how many rules, how many are on, and for which profiles. It matches groups by resource name (`@FirewallAPI.dll,-28502`), so it works in any display language |
| `services`, `shares`, `mappedDrives` | The Server and Workstation services, the discovery services and Remote Desktop's service. The folders this PC shares, without the hidden admin shares. Mapped drives |
| `smb` | Whether this PC requires SMB signing and allows guest logons, which is why a NAS can stop working on Windows 11 24H2. Whether SMB1 is on |
| `remoteDesktop` | Whether this edition can host Remote Desktop, and whether it's on. Network Level Authentication, the port and the firewall. Credential Guard, which blocks saved passwords for connections from this PC |

## The sharing pack

| Action | Tier | Notes |
| --- | --- | --- |
| `sharing.network-profile.set adapter category` | Confirm + undo | Private or Public |
| `sharing.discovery.enable` | Confirm + undo | Turns on Network Discovery for Private networks only. The service that announces this PC starts automatically |
| `sharing.file-sharing.enable` | Confirm + undo | Turns on File and Printer Sharing for Private networks only |
| `sharing.rdp.enable` | Confirm + undo | Keeps Network Level Authentication on. Limits the firewall rules to Private and Domain networks, because Windows ships them for every network |
| `sharing.rdp.disable` | Auto + undo | Refuses inside a Remote Desktop session |

Before a change, each action saves the settings it touches, and the state and profiles of each firewall rule. Undo puts them back. These actions touch the network, so each has a 15-second dead-man's switch. If the router stops answering, JumpBag reverts the change.

JumpBag never turns SMB1 on. It explains guest logons and SMB signing but doesn't change them. The skill suggests a user name and password on the NAS instead.

**Public networks stay closed.** Some builds of Windows ship file sharing rules that cover Private and Public together. If JumpBag turned those on as they are, it would share files on public networks too. So it limits each rule to Private first, for discovery as well. The check afterwards names any rule that is off, or open on Public. `get_sharing_status` also points out groups that are open on Public.

**Windows Server** has no discovery or file sharing rules for Private networks. There, both actions say so and change nothing.

Unit tests cover the findings. They also run the real capture functions against the PC's firewall and compare two reads. The reads must match, because undo depends on it.

## Accounts and sign-in

`get_accounts` (`jumpbag accounts`) lists:

- Local accounts: whether each is enabled, its type (local, Microsoft or work), whether it's an administrator, whether it needs a password, and the last sign-in.
- Whether you're an administrator, and whether this process is elevated.
- "Only allow Windows Hello sign-in for Microsoft accounts", which is why you may not be able to remove a PIN. Also the biometric service.
- The UAC level.
- User profiles. It points out temporary and damaged ones, and folders whose account was deleted.

The accounts come from Windows PowerShell's LocalAccounts module, the only reliable way to tell a local account from a Microsoft one. The tool shows account names, because you need the name to act on an account. JumpBag never reads or sets a password or a PIN.

The **accounts** pack is Confirm tier, with undo:

| Action | Notes |
| --- | --- |
| `accounts.hello-only.disable` | Sets `DevicePasswordLessBuildVersion` to 0. Then you can remove the PIN and sign in with a password |
| `accounts.admin.grant name` | Adds a local account to Administrators. The account must be enabled and not built in. It finds the group by SID, so any display language works |
| `accounts.admin.revoke name` | Refuses for the account you're signed in with, and for the last enabled administrator |
| `accounts.uac.set level` | `always`, `default`, `no-dim` or `never`, the four levels in Control Panel. UAC itself stays on. Lowering the level is a `security` hazard |

JumpBag checks an account name before it goes into a WMI filter or `net localgroup`. It often finds the setting that stops you removing a PIN, and a `defaultuser100000` folder that Windows Setup left with no account behind it.

## Ownership and permissions

`get_permissions path` (`jumpbag permissions <path>`) shows who owns an item and who may use it, in plain words. It includes the rules for new items, which Windows stores as generic bits. It points out an owner that this PC doesn't know, and says whether your account can open the item.

`permissions.ownership.take path` (Confirm, admin) makes you the owner of a file or a folder and gives you full control of everything in it.

**How it works:**

- The engine's `Grant-ItemOwnership` goes through the tree item by item. It uses the take-ownership and restore privileges. So it works even when a file's permissions name nobody, or only an account from your old PC. `icacls` doesn't use those privileges, and its `/grant /T` skips files that don't inherit from their folder.
- Afterwards it checks every item, not only the folder.
- Before the change, `Get-ItemSecurity` saves every item's owner and permissions as SDDL. Where administrators can't read them, it uses the backup privilege.
- On undo, `Set-ItemSecurity` writes them back. It needs the restore privilege, because Windows can't name an owner from another PC. `icacls` refuses to set one ("No mapping between account names and security IDs").
- It restores parents before children, so inherited permissions come back the same.

**Hazards:** Windows, Program Files, ProgramData, System Volume Information and the Recycle Bin are a `system-files` hazard. The folder that holds all profiles, and another account's profile, are an `other-account` hazard. Both need `--yes`.

**It refuses:**

- the root of a drive
- a tree with more than 2,000 items, because undo couldn't stay exact
- a folder that even an administrator can't list, because JumpBag can't save its permissions first

A test takes over a folder that belongs to a made-up account from another PC, and then undoes it. It checks that every item's owner and permissions come back byte for byte.
