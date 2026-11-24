# File sharing and Remote Desktop (phase 7)

Phase 7's first half covers the most-viewed gap in the demand data ([demand.md](demand.md)): file sharing between PCs (378 views a day) and Remote Desktop (397). It has a read-only tool, `get_sharing_status` (`agent sharing`); the **sharing** pack; and the **windows-sharing** skill. Accounts, sign-in and permissions are the second half.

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
- Not yet live: an enable and undo round trip, because it briefly opens the PC to the network.
