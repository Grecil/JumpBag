<!-- Use for: Fix file sharing between PCs and Remote Desktop on Windows - another PC or NAS doesn't show up in Network, "Windows cannot access \\PC", error 0x80070035 (network path not found), "unauthenticated guest access" blocked on Windows 11 24H2, shared folders that others can't open, network set to Public, SMB1 for old NAS boxes, and Remote Desktop that won't connect, isn't available on Home, or refuses saved credentials because of Credential Guard. Use when the user mentions sharing files on the local network, a NAS, mapped drives, \\computer paths, SMB, Remote Desktop or RDP. -->

# File sharing and Remote Desktop

## Rules

- **Look first:** `get_sharing_status`. It's read-only and shows network profiles, which firewall rule groups are on and for which profile, the sharing services, shares, mapped drives, SMB signing and guest settings, SMB1 and Remote Desktop. Network names come back too.
- **Changes go through the sharing pack.** Each one saves the previous firewall rules and settings, so `jumpbag undo` restores them:
  - `sharing.network-profile.set adapter="<name>" category=Private|Public` (Confirm). Only make a network Private when the user owns or trusts it.
  - `sharing.discovery.enable`, `sharing.file-sharing.enable` (Confirm): firewall rules for **Private networks only**, never Public.
  - `sharing.rdp.enable` (Confirm): Network Level Authentication on, and firewall open for Private and Domain only. `sharing.rdp.disable` (Auto + undo) refuses inside an RDP session.
- **Never turn on SMB1.** For an old NAS that needs it, the answer is a firmware update or replacement. Weakening SMB signing or allowing guest logons is the user's explicit choice after the risk is explained (anyone on the network can impersonate the NAS). Prefer a user name and password on the NAS.
- Sharing a specific folder, and its permissions, is the user's step: folder, Properties, Sharing, Advanced Sharing (or Give access to).

## A PC or NAS isn't reachable

Work down until one fails:

1. **Same network?** Both on the same router or subnet (`diagnose_network`). Guest Wi-Fi and many mesh "IoT" networks isolate devices.
2. **Profile:** both PCs on a **Private** network (`sharing.network-profile.set`).
3. **By address:** try `\\192.168.x.y` in Explorer. If the address works but the name doesn't, it's name discovery, not sharing: `sharing.discovery.enable` (starts the service that announces the PC). Name lookup between PCs can take a minute after a restart.
4. **The other PC's firewall:** on the PC that shares, `sharing.file-sharing.enable`.
5. **Credentials:** a Windows PC wants a **user account on that PC** (a Microsoft account email and its password, or a local account). PIN-only accounts can't be used over the network. Saved credentials live in Credential Manager, Windows Credentials. A stale one there causes "access denied" until removed.
6. **NAS on Windows 11 24H2:** it requires SMB signing and blocks guest logons. "You can't access this shared folder because your organization's security policies block unauthenticated guest access", or `0x80070035`, means the NAS shares without a password. Create a user on the NAS and connect with it.

`0x80070035` (network path not found) covers steps 1 to 4. "Access denied" or a password prompt that never works covers step 5. "Specified network name is no longer available" usually means SMB1-only equipment.

## Remote Desktop

| Problem | Fix |
| --- | --- |
| Windows Home | Can't host RDP; it can still connect to other PCs. Quick Assist for help sessions, or an upgrade to Pro |
| Connection times out | `sharing.rdp.enable` (turns on the service setting and firewall rules). Check the user is on a Private network, and use the PC's name or IP |
| "Your credentials did not work" | Use the account's password, not the PIN. For Microsoft accounts, the email and password. The account must have signed in with its password once |
| Credential Guard refuses saved credentials | Type the password at the prompt. Turning Credential Guard off weakens protection against credential theft; explain that before the user decides |
| Reaching it from outside the home | A VPN (or Tailscale-style mesh) to the home network. Never forward port 3389 on the router |

## What the agent doesn't do

There are no actions for creating shares or changing share and NTFS permissions on a user's folders (`permissions.ownership.take` covers taking ownership of data from another PC or an old drive, with undo). With the user's yes, use your shell: take a checkpoint first for shares (their definitions are in the Server service's registry key, which a checkpoint saves; `jumpbag diff` lists a new one, and `Remove-SmbShare` takes it away at once, while a rollback takes effect when the Server service next starts), and save permissions with `icacls ... /save` before changing them so `/restore` can put them back. Router settings are the user's to change.
