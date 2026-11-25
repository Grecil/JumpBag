---
name: windows
description: Diagnose, explain and fix this Windows PC with the agent's read-only tools and reversible actions - slowness, disk space, boot, crashes and blue screens, drivers and devices, network and Wi-Fi, sound, displays and printers, sleep, battery and power, Windows Update and repair, WSL and developer setup, file sharing and Remote Desktop, accounts, PIN and permissions, everyday settings, the registry, BitLocker, disks, file recovery and event logs. Use whenever the user asks about their PC or Windows, or wants something on it changed or fixed.
---

# Windows

The `agent` MCP server's tools describe this PC (read-only). Changes go through typed actions in action packs, run with `agent.exe`, each saved first so `agent undo <entry>` puts it back. Read the playbook for the topic before acting; each has the tools, actions and steps for it.

## Rules for every topic

1. **Look first.** Start with the read-only tool the playbook names; its findings usually name the cause. Don't guess from memory when a tool can tell.
2. **Change only through the packs.** Show `agent plan <action> ...`, say what it changes and how it's undone, get a yes for Confirm-tier actions, then run it with `--yes`. Never edit the registry, services or system files by hand to "fix" something an action covers, and never weaken security (Defender, the firewall, UAC, Secure Boot, updates) for performance.
3. **Which agent.exe.** Elevated (admin) changes: `& "C:\Program Files\Agent\cli\agent.exe"`, the machine install (`skill\install.ps1 -Machine`); the copy in the user's folder refuses to run elevated. Without admin rights: `& "$env:LOCALAPPDATA\Agent\cli\agent.exe"`. Undo with the copy that made the change (registry playbook, "Which agent.exe to run").
4. **Respect masking.** `<user>`, `<computer>` and `<email>` are masked on purpose; don't unmask them. Wi-Fi names and hardware addresses aren't collected.
5. **Say what's not known.** Every result has `notes`; when something needs admin rights or wasn't available, say so once.

## Playbooks

| Topic | Playbook |
| --- | --- |
| Explain the PC, slow PC, disk space, boot time, health, security, check-ups, what's busy now | [insight](playbooks/insight.md) |
| Blue screens, stop codes, crash dumps | [bsod](playbooks/bsod.md) |
| Problem devices, driver updates and rollback | [drivers](playbooks/drivers.md) |
| Monitors, refresh rate, HDR, sound, microphones, Bluetooth audio, printers | [peripherals](playbooks/peripherals.md) |
| Sleep, wake-ups, battery drain, power plans, throttling | [power](playbooks/power.md) |
| No internet, Wi-Fi, DNS, proxy, VPN, firewall | [network](playbooks/network.md) |
| Damaged Windows, failing updates, SFC, DISM, chkdsk | [repair](playbooks/repair.md) |
| What happened: event logs and event IDs | [event-logs](playbooks/event-logs.md) |
| WSL, Hyper-V, VirtualBox and VMware | [wsl](playbooks/wsl.md) |
| PATH, which tool copy runs, CUDA, long paths, Dev Drive | [dev](playbooks/dev.md) |
| Installing, updating and moving apps (winget) | [apps](playbooks/apps.md) |
| File sharing, NAS access, Remote Desktop | [sharing](playbooks/sharing.md) |
| Accounts, PIN and Windows Hello, admins, UAC, "Access denied", profiles | [accounts](playbooks/accounts.md) |
| Update restarts and pausing, time zone and clock, keyboard layouts, Print Screen | [settings](playbooks/settings.md) |
| Registry keys and values, reversible edits | [registry](playbooks/registry.md) |
| Greyed-out or reverting settings, Group Policy, Intune | [group-policy](playbooks/group-policy.md) |
| BitLocker, recovery keys | [bitlocker](playbooks/bitlocker.md) |
| Partitions, diskpart, USB sticks, extending C: | [disks](playbooks/disks.md) |
| Deleted or lost files | [file-recovery](playbooks/file-recovery.md) |
| Copying, backing up and mirroring folders | [robocopy](playbooks/robocopy.md) |
| Trying files or tweaks safely in a throwaway Windows | [sandbox](playbooks/sandbox.md) |
| Autoruns, Process Explorer and Monitor, Handle, TCPView, Sigcheck | [sysinternals](playbooks/sysinternals.md) |
