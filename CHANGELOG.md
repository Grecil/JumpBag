# Changelog

## Unreleased

First public version.

- MCP server with 38 read-only tools: checkup, system overview, disk usage, startup, boot, memory and kernel memory, activity, crashes, repair status, devices and drivers, network diagnosis, Wi-Fi, benchmark and connections, displays, audio, camera, Bluetooth, printers, power, WSL, developer environment, sharing, accounts, permissions, policies, everyday settings, watcher findings, and `query_event_log`, `query_registry` and `query_cim` for any log, key or WMI class. Nothing is masked.
- `jumpbag` CLI with reversible actions from action packs (full PowerShell): capture, apply, verify, and rollback on failure, with a journal, `jumpbag undo` and `jumpbag undo --since`.
- Offline fixers: `jumpbag network fix`, `jumpbag repair fix`, `jumpbag drivers fix`.
- Hazards instead of refusals: boot, security protections, sign-in, core services and Windows' own files are named in the plan with the way back, and wait for `--yes`. Administrator changes run from an elevated terminal.
- Dead-man's switch for network and display changes, backed by a SYSTEM task.
- Background watcher service and tray icon.
- `jumpbag setup` for Claude Code, Claude Desktop, Cursor, VS Code and Codex, and a Claude Code plugin.
- `jumpbag snapshot --redact` masks names and addresses for posting output in public; the agent always gets it unmasked.
