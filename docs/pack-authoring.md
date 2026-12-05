# Writing an action pack

An action pack is a folder of typed, reversible actions for one area of Windows. The engine (C#) loads packs and runs their PowerShell scripts in a restricted session. You only need PowerShell to write a pack.

Start by copying [`docs/examples/example`](examples/example) into `packs/` under your pack's name.

**What belongs in a pack:** build what works on every PC with no setup and leads to a fix. Hand off anything that needs installs, symbols, recorded traces or expert reading to the tools made for it (Microsoft's WinDbg MCP and ETW MCP); don't add symbol resolution or trace parsing to JumpBag. See [CONTRIBUTING.md](../CONTRIBUTING.md#what-belongs-in-jumpbag).

## Layout

```
packs/<name>/
  pack.yaml                 pack metadata
  actions/
    <area>.<verb>.yaml      one manifest per action
    <script>.ps1            the action's functions
  rules/                    watcher rules (see watcher.md)
  playbooks/                markdown guidance the model reads
  tests/
    roundtrip.yaml          parameters for running actions for real on a disposable machine
    <script>.Tests.ps1      Pester 5 tests
```

## pack.yaml

```yaml
name: example                 # lowercase, digits, dashes; must match the folder name
version: 0.1.0                # semantic version
title: Example pack
description: What the pack is for.
maintainers:
  - project-maintainers
min_windows_build: 19045      # lowest supported Windows build (10240 or later)
```

## Action manifest

The file name is the action id without the pack name: `example.demo-flag.set` lives in `actions/demo-flag.set.yaml`. Unknown keys are errors, so typos are caught.

| Key | Required | Meaning |
| --- | --- | --- |
| `id` | yes | `<pack>.<area>.<verb>`, lowercase |
| `version` | yes | Semantic version of the action |
| `title`, `description` | title | Shown to the user in plans and the journal |
| `tier` | yes | `auto`, `auto-undo` or `confirm` (see [SAFETY.md](SAFETY.md)) |
| `irreversible` | no | `true` only for changes that cannot be undone |
| `irreversible_reason` | if irreversible | Why it cannot be undone |
| `elevation` | yes | `none` or `required` |
| `reboot` | yes | `none`, `suggested` or `required` |
| `touches` | yes | Areas changed: `apps`, `boot`, `caches`, `display`, `drivers`, `files`, `input`, `network`, `power`, `registry`, `scheduled-tasks`, `services`, `shell`, `updates`, `wsl` |
| `commands` | no | The commands the scripts run, shown in the plan. It documents; it doesn't limit. Windows modules for the cmdlets listed here are imported for the script |
| `params` | no | Map of name to `type` (`bool`, `int`, `int[]`, `ip`, `ip[]`, `path`, `string`, `string[]`), `required`, `max`, `max_length` |
| `preconditions` | no | Checks that must pass before anything runs |
| `warnings` | no | Built-in warnings shown with the plan when they apply on this PC; they never stop the action |
| `capture` | if reversible | State saved before `apply`, passed to `rollback` |
| `apply` | yes | `script.ps1#Function` |
| `verify` | yes | Checks after `apply`. Any failure triggers rollback |
| `rollback` | if reversible | `script.ps1#Function` |
| `deadman` | for network, display, input | `window_s` (15 to 600) and a `check`: `internet_reachable`, `gateway_reachable` or `dns_answers`. If the check still fails after the window, the engine rolls back on its own |
| `recipe` | no | How [recipes](recipes.md) treat it: `setting` (exported, and checked by drift), `one-off` (cleanup, repair, rollback) or `temporary` (a pause with a timer, a step undone once another change is made). One-off and temporary actions aren't exported, and apply runs them every time. Default: `one-off` if irreversible, else `setting` |
| `setting_key` | no | The parameters that name which setting a run changes (`[path, name]`, or `[]` for an action with one setting): runs that agree on them change the same setting, so a recipe keeps only the latest. Default: every parameter. Settings only; the validator warns about a `.set` action with parameters that doesn't declare it |
| `state` | no | Checks, as in `verify`, that say a setting is in place, when `verify` doesn't (a boot change is verified as armed for its trial, but is in place when the entry has the value). Drift reads `verify` without it. Settings only |

**Boot changes are tried once.** An action that touches `boot` must call `Start-BootTrial -Settings @{ name = 'value' } -Description '...'` in its apply function (the validator checks): the change goes on a copy of the current boot entry, booted once while the old entry stays the default, with BitLocker suspended for that restart. Two minutes after Windows starts, a SYSTEM task keeps the change on the original entry if Windows started from the copy, and drops it otherwise. Capture with `Get-BootSetting -Names ...` (it returns `entry` and `values`), and undo with `Undo-BootChange -Original $Captured.original -Previous $Captured.previous`, which cancels a trial not yet restarted. Changes that can't stop Windows starting, such as the boot menu's timeout, touch `boot-menu` instead and need no trial. `jumpbag boot status` shows a trial waiting for its restart.

`preconditions`, `warnings`, `capture`, `verify` and `state` are lists (`state` takes `verify`'s names). `warnings` takes built-in names only: `windows_update_managed` (an organisation's policy decides where updates come from) and `component_repair_blocked` (DISM RestoreHealth probably can't download repair files under that policy). Each entry has exactly one key: a built-in name, or `script` with a `script.ps1#Function` reference.

| List | Built-in names |
| --- | --- |
| `preconditions` | `adapter_exists`, `os_build_at_least`, `registry_key_exists`, `service_exists`, `wsl_distro_exists` |
| `capture` | `audio_defaults`, `display_mode`, `dns_servers`, `registry_value`, `service_state`, `windows_feature`, `wsl_config`, `wsl_distro`, `script` |
| `verify` | `audio_default_is`, `component_store_healthy`, `display_active`, `display_confirmed`, `display_mode_is`, `dns_answers`, `dns_servers_equal`, `file_absent`, `file_exists`, `gateway_reachable`, `internet_reachable`, `recycle_bin_empty`, `registry_value_absent`, `registry_value_equals`, `resolve`, `service_state_is`, `windows_feature_is`, `wsl_config_is`, `script` |

`jumpbag pack validate` reports any name a pack uses that the engine doesn't implement. Prefer a built-in over `script`: built-ins are reviewed once and shared by every pack.

For network changes: `dns_servers` captures the DNS servers fixed on an adapter (`adapter: $adapter`; an empty list means automatic), `dns_servers_equal` checks them (`servers: []` for automatic), and `dns_answers` passes when a DNS server in use answers a query sent to it directly, so Windows' cache can't hide a broken server.

For WSL: `wsl_distro_exists` and `wsl_distro` take `name`; `windows_feature` (`name`) captures an optional feature's state through the DISM API and `windows_feature_is` (`name`, `state: on|off`) counts a change waiting for a restart as done. `.wslconfig` changes use the declarative `set_wsl_config` block (`key`, and `value` or nothing to remove the setting) with `applies: wsl-restart`; the core saves the file and restores it exactly.

Scripts can call `wsl.exe` directly. For the common operations, the engine's `Invoke-WslManagement -Operation Shutdown|Terminate|SetDefault|Move|Unregister|Update [-Distro <name>] [-Location <folder>]` checks distro names and folders and passes arguments without a shell.

PATH is edited with the engine's `Edit-PathVariable -Scope user|machine -Operation Dedupe|Remove|Add|Restore [-Entry <folder>] [-Position start|end] [-Test]`. Registry cmdlets would expand `%variables%` into the stored value; the cmdlet keeps them, never removes Windows' own folders, and `-Test` answers whether there's anything left to do (for verify steps). Capture the value with `registry_value` and restore it with `-Operation Restore -Value $Captured.value -Existed:$Captured.valueExists`.

Scripts can call the cmdlets of Windows' DnsClient, NetTCPIP, NetAdapter and NetSecurity modules (for example `Set-DnsClientServerAddress` or `Get-NetFirewallRule`). The engine's PowerShell doesn't find Windows PowerShell modules by itself, so it imports the ones the action's `commands` need from System32 before running the script; a script can also `Import-Module` anything else.

Use `$name` to refer to a parameter, for example `value: $value`. Inside a longer string, use `${name}`, for example `path: 'HKCU:\...\StartupApproved\${list}'`.

A string parameter can be limited to fixed choices with `values: [Run, StartupFolder]`. They are matched without regard to case, and passed to scripts in the spelling the manifest uses.

Script functions receive the action's parameters that they declare in their `param()` block, so a `script` precondition or check can use them too. Rollback functions also receive `-Captured`.

## Example

```yaml
id: example.demo-flag.set
version: 1.0.0
title: Set a harmless demo flag in the current user's registry
tier: auto-undo
elevation: none
reboot: none
touches: [registry]
commands: [Test-Path, New-Item, Set-ItemProperty, Remove-ItemProperty, Remove-Item, Out-Null]
params:
  value:
    type: string
    required: true
    max_length: 64
capture:
  - registry_value:
      path: 'HKCU:\Software\JumpBagPlaceholder\Demo'
      name: Flag
apply: demo-flag.ps1#Apply
verify:
  - registry_value_equals:
      path: 'HKCU:\Software\JumpBagPlaceholder\Demo'
      name: Flag
      value: $value
rollback: demo-flag.ps1#Rollback
```

Quote YAML values that contain backslashes or brackets, such as `'HKCU:\...'` or `'ip[]'` inside `{ }`.

## Declarative registry tweaks

Most tuning is "set these registry values". For that, skip scripts entirely and list the values:

```yaml
id: privacy.advertising-id.disable
version: 1.0.0
title: Turn off the advertising ID
tier: auto-undo
elevation: none            # required when any value is under HKLM
reboot: none
applies: immediately       # immediately, explorer-restart, sign-out or reboot
touches: [registry]
set_registry:
  - path: 'HKCU:\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo'
    name: Enabled
    type: DWord            # String, ExpandString, DWord, QWord, MultiString, Binary
    value: '0'
```

The core saves every value first, writes them, checks each one reads back, and on failure or `jumpbag undo` puts them back (removing keys the tweak created). Values on the hazard list are named in the plan and need a yes before the write. No `commands`, `apply`, `capture`, `verify` or `rollback` keys: the core does all of it. Values use the same formats as the registry pack (decimal numbers, `a,b` lists, `3,0,0` bytes, `(default)` for a key's default value). Quote numbers so YAML keeps them as text.

## Script contract

- `Apply` receives the action's parameters as named parameters.
- `Rollback` receives `-Captured`: the saved state as a hashtable when the action has one `capture` entry, or a list of them in manifest order when it has several.
- Scripts must not catch and hide errors. Let them throw; the engine rolls back. The engine runs with `$ErrorActionPreference = 'Stop'`.
- Scripts are ordinary PowerShell in full language mode: any command, .NET calls, `Add-Type`, modules. The `commands` list documents what they run.
- Scripts are run as text, so `$PSScriptRoot` is empty. `$PackFolder` holds the pack's own folder, for data files the pack ships.
- Hazards (see [SAFETY.md](SAFETY.md#hazards)) are fine: the engine finds them in the apply script and the plan names them. Make sure the way back works: capture what the hazard changes.

## How the engine runs an action

`jumpbag run <action> name=value` runs these steps in order. `jumpbag plan` shows them without changing anything.

1. **Refuse early** if the pack fails validation, a parameter is missing or invalid, a script doesn't parse, or the action needs administrator rights the process doesn't have (run it from an elevated terminal). A Confirm-tier action, or one whose plan names a hazard, needs `--yes`: the person's approval, given in chat.
2. **Preconditions.** If any fails, stop. Nothing has changed.
3. **Capture** the current state. If that fails, stop. Nothing has changed.
4. **Restore point** (Confirm tier and hazards): the engine asks Windows for a System Restore point and records the result. It is skipped, never blocking, when the process isn't elevated, System Protection is off, or Windows' one-per-24-hours limit applies.
5. **Journal** the entry (outcome `applying`) before touching anything, so an interrupted change can still be found and undone.
6. **Apply.** If it throws, roll back.
7. **Verify.** If any check fails, roll back.
8. **Dead-man's switch** (if declared): wait `window_s`, then run the check up to 3 times. If it still fails, roll back. This uses only built-in code, so it works offline. For automatic checks on actions with `elevation: required` run elevated, a one-off SYSTEM scheduled task (`\JumpBag\deadman-<entry>`) is registered before the wait and removed once the engine decides. If `jumpbag.exe` dies during the window (a closed terminal, a crash, a restart), the task runs `jumpbag journal settle <entry>` a minute after the window, and two minutes after boot: the same check, keeping the change if it passes and reverting it if not. Display checks that ask a person aren't backed this way, since they need that person's session.
9. **Commit.**

A rollback runs the pack's `Rollback`, then captures the state again and compares it with the saved copy. If they differ, or `Rollback` throws, the outcome is `rollback-failed`, and a safety stop blocks every further change, approved or not, until someone checks the system and runs `jumpbag safety-stop clear`.

`jumpbag undo <entry>` runs the same rollback-and-compare later, from the journal. Each change can be undone once.

Undo refuses while a later change, still in effect, saved state covering the same thing, because writing the older saved state back would throw that later change away. Two changes cover the same thing when they captured the same registry value (by path and name, whichever actions they come from), the same other capture with the same arguments, or the same script capture function with the same values for the parameters that function takes. So give a script capture function the parameters that name its target (a folder path, an account), and share one capture function between actions that change the same thing. The refusal names the later change; undo it first.

A script capture of many files can return `compare = 'by-path'` with an `items` list of objects that each have a `path`. Undo then counts as complete when every saved item that still exists is back as saved, so files deleted or created after the change don't fail it (the restore function should skip saved paths that no longer exist). The permissions pack does this.

Undo also checks the journal against the action: a declarative tweak restores only the values its manifest writes.

Only one change runs at a time; a second `jumpbag run` waits for nothing and is refused while another is in progress. If the process dies mid-change (a crash, a power cut, a killed window), its entry is left at `applying`. The next `jumpbag run`, `jumpbag undo` or `jumpbag journal` marks it **interrupted**, and new changes are refused until a person either undoes it (`jumpbag undo <entry>`) or reviews it and keeps the state it left (`jumpbag journal resolve <entry>`).

The journal is one JSON file per change in `%LOCALAPPDATA%\JumpBag\journal` (override with `--journal` or `JUMPBAG_JOURNAL`). `jumpbag journal` lists changes; `jumpbag journal <entry>` shows every step.

Built-in names available today: preconditions `os_build_at_least`, `registry_key_exists`, `registry_write_allowed` (names registry hazards; `hive: HKCU` also limits writes to one hive; with `value`, a core service's `Start` turned back on isn't one), `service_change_allowed` (names core services turned down), `path_change_allowed` (names system folders and other accounts' profiles), `delete_allowed` (names deleting your files, an app's data, Windows' own or another account's; caches and rebuildable folders are none), `service_exists`, `adapter_exists`; capture `registry_value` (use `name: (default)` for a key's default value), `service_state`; checks `registry_value_equals`, `registry_value_absent`, `file_exists`, `file_absent`, `service_state_is`, `internet_reachable`, `resolve`, `gateway_reachable`, `recycle_bin_empty`; and `script` everywhere. Other reserved names make `jumpbag plan` report "not implemented yet".

Hazard detection follows only the code an action can reach: top-level statements, its apply function, and the functions that one calls. Several actions can share one script file.

An action that writes a registry path, a service or a file owner taken from a parameter should start with `registry_write_allowed`, `service_change_allowed` or `path_change_allowed` (one that deletes a path, with `delete_allowed`), so the plan can name a hazard before it runs.

## Tests

**Round trips (required).** Every reversible action is run for real, then undone, on a disposable machine: `jumpbag pack roundtrip packs` must see it commit (its own `verify` checks pass) and its undo must put back exactly the state captured before. Actions without required parameters run as they are. For the others, `tests/roundtrip.yaml` gives parameters, or says why the action can't run on a disposable machine:

```yaml
cases:
  - action: registry.user-value.delete
    with:                       # run first, undone afterwards: something to delete
      - action: registry.user-value.set
        params: { path: 'HKCU:\Software\JumpBagRoundTrip', name: Probe, type: String, value: kept }
    params: { path: 'HKCU:\Software\JumpBagRoundTrip', name: Probe }
  - action: network.dns.servers.set
    params: { adapter: '{adapter}', servers: '1.1.1.1,8.8.8.8' }   # {adapter}, {scratch}, {profile}
skip:
  - action: drivers.rollback
    reason: needs a device with an earlier driver in the driver store
```

`jumpbag pack validate` fails a pack whose reversible action needs parameters and has neither a case nor a skip. Each round trip ends passed, failed, or not applicable (the plan or a precondition says it can't run there, such as no GPU for GPU scheduling); only failures fail the run. Irreversible actions aren't round-tripped.

`jumpbag pack roundtrip` refuses to run on a real PC: every path needs a virtual machine (the hardware model says so, which environment variables can't fake) and something only an administrator can set, since plenty of everyday PCs are virtual machines (Windows 365, Dev Box, Parallels). Within that, it runs in Windows Sandbox (its user and its container service), or in a virtual machine an administrator marked disposable: `HKLM\SOFTWARE\JumpBag\Testing`, `DisposableMachine` = 1 (DWORD). CI's workflow sets that marker on its GitHub-hosted runner; writing it with the registry pack is a hazard (`test-marker`) that needs a yes. A release build accepts only Windows Sandbox, so `Invoke-RoundTrips.ps1 -Release <zip>` can check the release programs before a tag; the HKLM marker isn't enough for it. On your own PC, `tests/sandbox/Invoke-RoundTrips.ps1 [-Pack <name>] [-Action <id>]` runs it in a Windows Sandbox that closes by itself. Where the Sandbox enforces Smart App Control, which blocks the agent's unsigned code ("An Application Control policy has blocked this file"), add `-DisableAppControlInSandbox`: it turns Smart App Control off inside that Sandbox only, which is discarded when it closes.

**Pester (for script packs).** Packs with scripts also keep Pester 5 tests in `tests/` for their helper functions: parsing, validation, the pieces that are hard to reach through a whole action.

## Check your pack

```powershell
dotnet run --project src/JumpBag.Cli -- pack validate packs/<name>
Invoke-Pester -Path packs/<name>
./tests/sandbox/Invoke-RoundTrips.ps1 -Pack <name> -DisableAppControlInSandbox   # runs its actions for real in Windows Sandbox
```
