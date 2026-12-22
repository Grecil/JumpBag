# Security check

Goal: a plain verdict on the PC's security posture. This is an audit: never suggest weakening any protection.

1. Call `get_security_status`.
2. Check each item. Report problems first, then a one-line "all good" for the rest.

| Item | Good | Flag when |
| --- | --- | --- |
| Antivirus | One product enabled and up to date | None enabled, or out of date |
| Defender real-time protection | On, or another antivirus is active | Off with no other antivirus |
| Tamper Protection | On | Off |
| Signature age | 0 to 2 days | More than 7 days |
| Firewall | On for domain, private and public, or another firewall app is on (`firewallProducts`) | Off for any profile with no other firewall on |
| Secure Boot | On | Off (on UEFI machines) |
| BitLocker (system drive) | On | Off on a laptop, which risks the data if it's lost or stolen |
| UAC | On | Off |
| Remote Desktop | Off, unless the user uses it | On without the user knowing why |
| Last Windows update | Within the last 30 days | Older than 30 days |

3. Notes:
   - BitLocker needs Windows Pro or higher. On Home editions, "Device encryption" in Settings may be available instead.
   - `userIsAdministrator: true` means the everyday account is an admin. That's common, but a standard account for daily use is safer. Mention it as a tip, not a problem.
   - TPM state needs administrator rights. Say so if it matters to the question.
4. For each problem, give the exact place to fix it in Windows Security or Settings. JumpBag's actions here mostly make deliberate exceptions, each a hazard with an undo: `accounts.uac.set` (the UAC level, raised as well as lowered), `compatibility.memory-integrity.enable` and `.disable`, the `defender` pack's exclusions and timed real-time pause, and `updates.automatic.disable`. See the [boot-and-defender](../boot-and-defender.md) playbook.
