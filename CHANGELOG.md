# Changelog

## Unreleased

First public version.

- MCP server with 38 read-only tools: checkup, system overview, disk usage, startup, boot, memory and kernel memory, activity, crashes, repair status, devices and drivers, network diagnosis, Wi-Fi, benchmark and connections, displays, audio, camera, Bluetooth, printers, power, WSL, developer environment, sharing, accounts, permissions, policies, everyday settings, watcher findings, and scoped `query_event_log`, `query_registry` and `query_cim`.
- `jumpbag` CLI with typed, reversible actions from action packs: capture, apply, verify, and rollback on failure, with a journal and `jumpbag undo`.
- Offline fixers: `jumpbag network fix`, `jumpbag repair fix`, `jumpbag drivers fix`.
- JumpBag service: administrator and Confirm-tier changes approved in a Windows dialog at the desktop.
- Dead-man's switch for network and display changes, backed by a SYSTEM task.
- Background watcher and tray icon.
- `jumpbag setup` for Claude Code, Claude Desktop, Cursor, VS Code and Codex, and a Claude Code plugin.
- Privacy: user and computer names and email addresses masked; Wi-Fi names, hardware addresses, serial numbers and secrets never collected.
