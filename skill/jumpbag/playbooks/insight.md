<!-- Use for: Explain and diagnose this Windows PC with read-only tools - specs and hardware, where disk space went, what slows boot, memory and CPU hogs, startup programs, installed apps, services, security status, crashes and hardware health (disk, battery). Use whenever the user asks about their PC, Windows, storage, boot time, performance, crashes, battery or security posture. -->

# Windows insight (read-only)

The read-only tools from the `jumpbag` MCP server describe this PC and change nothing. The rules in [SKILL.md](../SKILL.md) apply; these add to them.

## Rules

1. **Diagnose before changing.** Explain what the tools show first. Changes go through the topic's pack actions (the other playbooks name them), never ad-hoc commands that write the registry, services, files, apps or drivers.
2. **When no action covers it, recommend.** Say what to change, why, and how big the effect is likely to be. If the user can do it safely in Windows settings or Task Manager, give the exact steps.
3. **Never recommend weakening security** (turning off Defender, the firewall, UAC, Secure Boot or updates), even for performance.
4. **Use the tools, not guesses.** Prefer tool data over shell commands. If a tool can't answer, say so.
5. **Respect masking.** `<user>`, `<computer>` and `<email>` are masked on purpose. Don't try to unmask them. Mention personal files (from the largest-files list) by size and type; name a file only when the user needs to find it.

## Which tool answers what

| Question | Tools |
| --- | --- |
| Broad: "something's wrong", "check my PC", "it's been slow since last week" | `get_checkup` first: the quick checks at once, causes (safety stop, pending restart, system disk, an organisation managing the PC, memory) before symptoms. Then the named tool for the finding that matters. Read `notChecked`: what's listed there wasn't seen, so don't call it healthy |
| "Explain my PC", specs, "is it upgradeable" | `get_system_overview`, then `get_hardware_health` and `get_security_status` |
| "Where did my disk space go", "free up space" | `get_disk_usage` |
| "Why is boot slow", "what starts with Windows" | `get_boot_performance`, `get_startup_items`, `get_services` |
| "Why is my PC slow", "what's using memory or CPU" | `get_memory_usage`, `get_system_overview` |
| "Slower and slower until I restart", memory full with little open, error 1450 | `get_kernel_memory`: kernel pools, the pool tags and drivers using them, growth since a remembered sample (a leak), trace sessions near the limit, handle leaks |
| "Disk at 100%", "fans loud", "game stutters", "what is busy right now" | `get_activity`: CPU, disk I/O, GPU and video memory per process, how busy each disk is, and Windows' own background work (updates, scans, indexing) |
| Sleep, wake-ups, battery drain in sleep, slow on battery, throttling | `get_power_status`, then the **power** playbook |
| Crashes, freezes, blue screens, battery, disk health | `get_hardware_health` |
| "Is my PC secure", "is it up to date" | `get_security_status` |
| "Is X installed", "what version" | `get_installed_apps` with a filter |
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
- The service is installed with `skill/install.ps1 -Service` (elevated) and removed with `-RemoveService`. It only reads event logs and writes findings; it never changes the PC.

## Reading results

- Every result has `notes`. Read them: they say what was missing and why. Most often it's "needs administrator rights".
- If important data needs admin rights, tell the user once. They can get it by starting Claude Code from an elevated terminal (right-click Terminal, then "Run as administrator").
- Changes that need admin rights go through the JumpBag service, approved in a dialog at the desktop, or run from an elevated terminal with `C:\Program Files\JumpBag\cli\jumpbag.exe` (SKILL.md, rules 3 and 4).
- `partial: true` on disk results means the scan hit its time budget, so sizes are lower bounds. Call again with a larger `budget_seconds` (for example 90) if the answer depends on it.
- Sizes come as bytes plus a readable `size`. Report them with units, rounded (for example "14.8 GB").

## How to answer

- Lead with the answer in one or two sentences, with the key number.
- Then the top three causes or findings, ranked by impact, each with its number.
- Then what to do: quick, safe wins first, then things that need a decision, then things to leave alone.
- Plain words. Explain jargon once (for example "commit charge: memory Windows has promised to programs").
- Don't dump raw JSON or long lists. Summarize, and offer the full list if it's useful.
