<!-- Use for: Explain and diagnose this Windows PC with read-only tools - specs and hardware, where disk space went, what slows boot, memory and CPU hogs, startup programs, installed apps, services, security status, crashes and hardware health (disk, battery). Use whenever the user asks about their PC, Windows, storage, boot time, performance, crashes, battery or security posture. -->

# Windows insight (read-only)

The diagnostic tools from the `jumpbag` MCP server describe this PC and change nothing in Windows. Only `get_kernel_memory` with `remember=true` writes a small sample file in `%LOCALAPPDATA%\JumpBag`. The rules in [SKILL.md](../SKILL.md) apply; these add to them.

## Rules

1. **Diagnose before changing.** Explain what the tools show first. Changes go through the topic's pack actions (the other playbooks name them), never ad-hoc commands that write the registry, services, files, apps or drivers.
2. **When no action covers it, recommend.** Say what to change, why, and how big the effect is likely to be. If the user can do it safely in Windows settings or Task Manager, give the exact steps.
3. **Security is the user's call.** Don't suggest turning off Defender, the firewall, UAC, Secure Boot or updates as a first fix. When the user wants it (a benchmark, a game, a VM), say what it exposes and how to turn it back on, then help.
4. **Use the tools, not guesses.** Prefer tool data over shell commands. If a tool can't answer, say so.
5. **Everything comes back as it is.** Names, paths, addresses and Wi-Fi networks aren't masked. Mention personal files (from the largest-files list) by size and type unless the user needs the name.

## Which tool answers what

| Question | Tools |
| --- | --- |
| Broad: "something's wrong", "check my PC", "it's been slow since last week" | `get_checkup` first: the quick checks at once, causes (safety stop, pending restart, system disk, an organisation managing the PC, memory) before symptoms. Then the named tool for the finding that matters. Read `notChecked`: what's listed there wasn't seen, so don't call it healthy |
| "Explain my PC", specs, "is it upgradeable" | `get_system_overview`, then `get_hardware_health`, `get_crash_history` and `get_security_status` |
| "Where did my disk space go", "free up space" | `get_disk_usage` |
| "Why is boot slow", "what starts with Windows" | `get_boot_performance`, `get_startup_items`, `get_services` |
| "Why is my PC slow", "what's using memory or CPU" | `get_memory_usage`, `get_system_overview` |
| "Slower and slower until I restart", memory full with little open, error 1450 | `get_kernel_memory`: kernel pools, the pool tags and drivers using them, growth since a remembered sample (`remember=true` saves one), trace sessions near the limit, handle leaks |
| "Disk at 100%", "fans loud", "game stutters", "what is busy right now" | `get_activity`: CPU, disk I/O, GPU and video memory per process, an NVIDIA card's temperature and throttling, how busy each disk is, and Windows' own background work (updates, scans, indexing). Call it on its own: other JumpBag tools running at the same time load the PC too |
| Sleep, wake-ups, battery drain in sleep, slow on battery, throttling | `get_power_status`, then the **power** playbook |
| Crashes, freezes, battery, disk health | `get_hardware_health` |
| Games crash, the screen goes black for a moment, DirectX errors | `get_crash_history`, then the **graphics** playbook |
| Blue screens, unexpected shutdowns | `get_crash_history`, then the **bsod** playbook |
| "Is my PC secure", "is it up to date" | `get_security_status` |
| "Is X installed", "what version" | `get_installed_apps` with a filter |
| "The file is in use", a file or folder that can't be deleted, moved or renamed | `get_file_locks`. When no program has it open: `get_permissions` |
| Deleted or lost files | `get_recovery_options`, then follow the **file-recovery** playbook |
| "Has anything gone wrong lately", "why was boot so slow yesterday", a check-up | `get_watcher_findings` (see The watcher, below) |
| Anything no focused tool covers | `query_registry` (a key's values and subkeys), `query_cim` (one WQL SELECT, such as `SELECT Name, StartMode FROM Win32_Service WHERE StartMode = 'Disabled'`), `query_event_log`. Read-only; use them instead of shell commands |

Follow the matching playbook for the full method:

- [Explain my PC](insight/explain-my-pc.md)
- [Free up disk space](insight/disk-space.md)
- [Slow boot](insight/slow-boot.md)
- [Slow PC: memory and CPU](insight/slow-pc.md)
- [Crashes and hardware health](insight/health.md)
- [Security check](insight/security.md)

## The watcher

`get_watcher_findings` returns what the watcher noticed, already explained: boots much slower than usual (with what slowed them and what changed since the boot before), unclean shutdowns, blue screens, disk errors, file system damage, hardware errors, repeated service crashes and failing updates. Each finding has a severity, an explanation, evidence and what to look at next.

- With the JumpBag service installed (`serviceInstalled: true`) it reads the service's findings; otherwise pass `scan_history=true` to replay the last 30 days through the same rules (read-only, a few seconds).
- Start a check-up or a "what happened" question here, then follow each finding's `next` to the tool or skill that goes deeper. Lead with critical findings; say plainly when there are none.
- A slow boot right after updates or a Windows feature change is expected once. Repeated ones, or one with nothing changed, are worth chasing.
- The service is installed with `jumpbag setup --service` from an elevated terminal and removed with `jumpbag setup --remove --service`. It only reads event logs and writes findings; it never changes the PC.

## Reading results

- Every result has `notes`. Read them: they say what was missing and why. Most often it's "needs administrator rights".
- If important data needs admin rights, tell the user once. Start a session (`jumpbag session start` or the `start_session` tool) and run JumpBag's read-only commands through it, such as `jumpbag events` or `jumpbag snapshot` (SKILL.md, rule 5).
- Changes that need admin rights also use a session (`jumpbag session start` or the `start_session` tool), unless the client is already elevated (SKILL.md, rule 5).
- `partial: true` on disk results means the scan hit its time budget, so sizes are lower bounds. Call again with a larger `budget_seconds` (for example 90) if the answer depends on it.
- Sizes come as bytes plus a readable `size`. Report them with units, rounded (for example "14.8 GB").

## How to answer

- Lead with the answer in one or two sentences, with the key number.
- Then the top three causes or findings, ranked by impact, each with its number.
- Then what to do: quick, safe wins first, then things that need a decision, then things to leave alone.
- Plain words. Explain jargon once (for example "commit charge: memory Windows has promised to programs").
- Don't dump raw JSON or long lists. Summarize, and offer the full list if it's useful.
