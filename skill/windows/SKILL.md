---
name: windows
description: Diagnose, explain and fix this Windows PC with JumpBag's read-only tools and reversible actions - slowness, disk space, boot, crashes and blue screens, drivers and devices, network and Wi-Fi, sound, displays and printers, sleep, battery and power, Windows Update and repair, WSL and developer setup, file sharing and Remote Desktop, accounts, PIN and permissions, everyday settings, the registry, BitLocker, disks, file recovery and event logs. Use whenever the user asks about their PC or Windows, or wants something on it changed or fixed.
---

# Windows

The `jumpbag` MCP server's tools describe this PC (read-only). Changes go through typed actions in action packs, run with `jumpbag.exe`, each saved first so `jumpbag undo <entry>` puts it back, and `jumpbag undo --since <entry>` puts back that change and every later one, after one approval. Read the playbook for the topic before acting; each has the tools, actions and steps for it.

## Rules for every topic

1. **Look first.** Start with the read-only tool the playbook names; its findings usually name the cause. Don't guess from memory when a tool can tell.
2. **Change only through the packs.** Show `jumpbag plan <action> ...`, say what it changes and how it's undone, and get a yes in chat for Confirm-tier actions before running it. Never edit the registry, services or system files by hand to "fix" something an action covers, and never weaken security (Defender, the firewall, UAC, Secure Boot, Memory Integrity, updates) for performance. `compatibility.memory-integrity.disable` is only for a driver or anti-cheat that won't load with it on (drivers playbook).
3. **Approval happens at the desktop.** With the JumpBag service installed (`skill\install.ps1 -Machine -Service`), `jumpbag run` and `jumpbag undo` open a Windows dialog for every change that needs admin rights and every Confirm-tier change, and wait up to 2 minutes. Tell the user a dialog is waiting and what it will show; never try to answer, move or close it. A No or no answer changes nothing. Without the service, pass `--yes` only after the user agreed in chat.
4. **Which jumpbag.exe.** Run `& "$env:LOCALAPPDATA\JumpBag\cli\jumpbag.exe"` from a normal (not elevated) terminal; with the service, changes needing admin rights go through it, and `jumpbag journal` and `jumpbag undo` cover them too. Without the service, admin changes need an elevated terminal and the machine install, `& "C:\Program Files\JumpBag\cli\jumpbag.exe"` (the user-folder copy refuses to run elevated). A few admin actions work on the user's own account or apps (`permissions.ownership.take`, `debloat.app.remove`, `storage.disk-cleanup.run`, `wsl.update`) and always need the elevated terminal.
5. **Respect masking.** `<user>`, `<computer>` and `<email>` are masked on purpose; don't unmask them. Wi-Fi names and hardware addresses aren't collected.
6. **Say what's not known.** Every result has `notes`; when something needs admin rights or wasn't available, say so once.

## Playbooks

| Topic | Playbook |
| --- | --- |
| Explain the PC, slow PC, disk space, boot time, health, security, check-ups, what's busy now | [insight](playbooks/insight.md) |
| Blue screens, stop codes, crash dumps | [bsod](playbooks/bsod.md) |
| Problem devices, driver updates and rollback | [drivers](playbooks/drivers.md) |
| Monitors, refresh rate, HDR, sound, microphones, cameras, Bluetooth, printers | [peripherals](playbooks/peripherals.md) |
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
| Greyed-out or reverting settings, "managed by your organization", Group Policy, Intune | [group-policy](playbooks/group-policy.md) |
| BitLocker, recovery keys | [bitlocker](playbooks/bitlocker.md) |
| Partitions, diskpart, USB sticks, extending C: | [disks](playbooks/disks.md) |
| Deleted or lost files, "my desktop files disappeared", OneDrive folder backup | [file-recovery](playbooks/file-recovery.md) |
| Copying, backing up and mirroring folders | [robocopy](playbooks/robocopy.md) |
| Trying files or tweaks safely in a throwaway Windows | [sandbox](playbooks/sandbox.md) |
| Autoruns, Process Explorer and Monitor, Handle, TCPView, Sigcheck | [sysinternals](playbooks/sysinternals.md) |
