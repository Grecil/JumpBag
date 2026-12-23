---
name: jumpbag
description: Diagnose, explain and fix this Windows PC with JumpBag's read-only tools and reversible actions - slowness, disk space, boot, crashes and blue screens, graphics and DirectX, drivers and devices, network and Wi-Fi, sound, displays and printers, sleep, battery and power, Windows Update and repair, WSL and developer setup, file sharing and Remote Desktop, accounts, PIN and permissions, everyday settings, scheduled tasks, the registry, BitLocker, disks, file recovery and event logs. Use whenever the user asks about their PC or Windows, or wants something on it changed or fixed.
---

# JumpBag

The `jumpbag` MCP server's tools describe this PC, nothing masked: names, addresses, Wi-Fi networks, environment variables, every log. JumpBag's actions change it as transactions: each is saved first and verified after, so `jumpbag undo <entry>` puts it back, and `jumpbag undo --since <entry>` puts back that change and every later one. The user is someone who runs their own PC and would rather be warned than refused. Read the playbook for the topic before acting; each has the tools, actions and steps for it.

## Rules for every topic

1. **Look first.** Start with the tool the playbook names (or `get_checkup` for "something's wrong", and when something stopped working and no playbook fits); its `problems` (what is broken now) and `findings` usually name the cause, faster than raw commands. Don't guess from memory when a tool can tell.
2. **Go as deep as it takes.** When the focused tools stop, use `query_registry`, `query_cim`, `query_event_log` and your own shell: Sysinternals, WPR traces, `bcdedit /enum`, `powercfg`, `netsh trace`, `dism`. A raw command is normal, not a failure.
3. **Prefer an action to change things.** When one exists, show `jumpbag plan <action> ...`, say what it changes and how it's undone, then `jumpbag run`. Run `jumpbag undo <entry>` without `--yes` first. If something changed the state after JumpBag did, undo stops, shows the difference and changes nothing. If a later JumpBag change did it, undo that change first. `jumpbag journal` lists the later JumpBag changes. The same holds for `jumpbag undo --since <entry>`. Run it without `--yes` first. If something else changed the state, it shows the differences and changes nothing. `--yes` puts the old state back anyway and saves what it replaced in the journal. Pass it only after the user agrees. Undo only covers JumpBag's actions. When none fits and you change things with your shell, run `jumpbag checkpoint <name>` first (or `jumpbag capture <key|service:name|task:path|file>` for a single item), then show `jumpbag diff` so the user sees exactly what changed; `jumpbag rollback` puts it back. Checkpoints cover the registry where tweaks live, services, power plans, scheduled tasks, hosts and startup files, the boot configuration, optional features, apps and Defender exclusions; for anything else, `reg export` or a copy of the file.
4. **Hazards need a yes, in plans and in your own commands.** A plan that shows `HAZARD:` (boot, security protections, sign-in, core services and boot drivers, Windows' own files, wiping disks, deleting files or backups) says what can go wrong and the way back. The same changes made with your shell are hazards too. Tell the user both and pass `--yes` (to `jumpbag run`, `undo` or `rollback`) only after they agree. Confirm-tier actions need the same. Nothing is refused for being risky: turning off Defender for a benchmark, test signing, hypervisor off for VMware are the user's call. Before a boot change, check where the BitLocker recovery key is. A safety stop or an interrupted change blocks every change until the user checks the PC and clears it (`jumpbag safety-stop clear`, `jumpbag journal resolve`). Never run those two yourself, and `--yes` doesn't lift it.
5. **Admin rights come from a session.** `jumpbag` is on PATH (its full path is `$env:LOCALAPPDATA\JumpBag\current\jumpbag.exe`). When something needs administrator rights and this client isn't elevated, run `jumpbag session start`: tell the user one UAC prompt is coming, and never try to answer it. Then `jumpbag exec -- <program> <arguments>` (or `jumpbag exec --ps "<script>"`) runs commands with those rights for up to 2 hours. Most of JumpBag's own commands use the session by themselves. `jumpbag network`, `drivers fix`, `watcher scan` and `setup` don't. Run `jumpbag network capture` through `jumpbag exec`. The fixers and setup need an elevated terminal for admin changes. exec refuses the hazards it recognizes without `--yes`, like a plan. It can't recognize them all, so name any other hazard to the user yourself before you run it. It runs nothing during a safety stop. JumpBag's own read-only commands that use the session still run then, so you can look. The session takes a checkpoint first: show `jumpbag diff` against it at the end. If this client is already elevated, no session is needed.
6. **Say what's not known.** Every result has `notes`; when something needs admin rights or wasn't available, say so once.

## Playbooks

| Topic | Playbook |
| --- | --- |
| Explain the PC, slow PC, disk space, boot time, health, security, check-ups, what's busy now | [insight](playbooks/insight.md) |
| Blue screens, stop codes, crash dumps | [bsod](playbooks/bsod.md) |
| Graphics driver resets, games that crash or go black, DirectX errors and missing files, GPU heat, which GPU an app uses | [graphics](playbooks/graphics.md) |
| Problem devices, driver updates and rollback, a dead touchpad, keyboard key or backlight | [drivers](playbooks/drivers.md) |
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
| Hypervisor off or on (VMware, VirtualBox, anti-cheat), test signing, boot menu timeout and default system, Defender exclusions | [boot-and-defender](playbooks/boot-and-defender.md) |
| Malware hiding places: Winlogon, Image File Execution Options hijacks, AppInit_DLLs, sign-in screen backdoors | [persistence](playbooks/persistence.md) |
| Partitions, diskpart, USB sticks, extending C: | [disks](playbooks/disks.md) |
| Deleted or lost files, "my desktop files disappeared", OneDrive folder backup | [file-recovery](playbooks/file-recovery.md) |
| Copying, backing up and mirroring folders | [robocopy](playbooks/robocopy.md) |
| Scheduled tasks, cron on Windows, running a script on a schedule or at startup, a task that doesn't run | [tasks](playbooks/tasks.md) |
| Trying files or tweaks safely in a throwaway Windows | [sandbox](playbooks/sandbox.md) |
| Running WinUtil, Win11Debloat, Sophia or another tweak or debloat script so it can be undone | [tweak-tools](playbooks/tweak-tools.md) |
| Saving this PC's setup as a recipe, setting up a new PC from one, checking for drift | [recipes](playbooks/recipes.md) |
| Autoruns, Process Explorer and Monitor, Handle, TCPView, Sigcheck | [sysinternals](playbooks/sysinternals.md) |
