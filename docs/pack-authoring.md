# Writing an action pack

An action pack is a folder of actions for one area of Windows. You describe each action in a YAML file, the manifest, and write its functions in PowerShell. JumpBag's engine does the rest. It saves the old state, runs your functions, checks the result, and rolls back if the check fails.

Copy [`docs/examples/example`](examples/example) into `packs/` under your pack's name, and start from there.

**What belongs in a pack:** something that works on every PC without setup, and leads to a fix. [CONTRIBUTING.md](../CONTRIBUTING.md#what-belongs-in-jumpbag) says what doesn't.

## Layout

```
packs/<name>/
  pack.yaml                 pack metadata
  actions/
    <area>.<verb>.yaml      one manifest per action
    <script>.ps1            the action's functions
  rules/                    watcher rules (see watcher.md)
  tests/
    roundtrip.yaml          parameters for running actions for real on a disposable machine
    <script>.Tests.ps1      Pester tests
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

The file name is the action's id without the pack name. `example.demo-flag.set` is in `actions/demo-flag.set.yaml`. An unknown key is an error, so the validator catches typos.

| Key | Required | Meaning |
| --- | --- | --- |
| `id` | yes | `<pack>.<area>.<verb>`, lowercase |
| `version` | yes | The action's semantic version |
| `title`, `description` | title | The user sees these in plans and the journal |
| `tier` | yes | `auto`, `auto-undo` or `confirm` (see [SAFETY.md](SAFETY.md#tiers)) |
| `irreversible` | no | `true` only for a change that nobody can undo |
| `irreversible_reason` | if irreversible | Why nobody can undo it |
| `elevation` | yes | `none` or `required` |
| `reboot` | yes | `none`, `suggested` or `required` |
| `touches` | yes | The areas it changes: `apps`, `audio`, `boot`, `boot-menu`, `caches`, `display`, `drivers`, `files`, `input`, `network`, `power`, `registry`, `scheduled-tasks`, `services`, `shell`, `updates`, `wsl` |
| `commands` | no | The commands that the scripts run. The plan shows them. The list documents and doesn't limit, but the engine imports the Windows modules that these cmdlets need |
| `params` | no | A map of names to `type` (`bool`, `int`, `int[]`, `ip`, `ip[]`, `path`, `string`, `string[]`), `required`, `max`, `max_length` and `values` |
| `preconditions` | no | Checks that must pass before anything runs |
| `warnings` | no | Built-in warnings that the plan shows when they apply to this PC. They never stop the action |
| `capture` | if reversible | The state to save before `apply`. The engine puts back each `registry_value` itself. `rollback` gets all of it |
| `apply` | yes | `script.ps1#Function` |
| `verify` | yes | Checks after `apply`. If one fails, the engine rolls back |
| `rollback` | if reversible | `script.ps1#Function`. Leave it out when every capture is a `registry_value`, because the engine puts those back |
| `deadman` | for network, display, input | `window_s` (15 to 600) and a `check`. If the check still fails after that time, the engine rolls back by itself |
| `recipe`, `setting_key`, `state` | no | How [recipes](recipes.md#for-pack-authors) treat the action |

A dead-man's switch can use `internet_reachable`, `gateway_reachable`, `dns_answers`, `display_active` or `display_confirmed`. They take no arguments.

### Parameters

- Refer to a parameter with `$name`, such as `value: $value`. Inside a longer string, use `${name}`, such as `path: 'HKCU:\...\StartupApproved\${list}'`.
- To allow only some values, use `values: [Run, StartupFolder]`. Case doesn't matter. The script gets the value as the manifest spells it.
- A script function gets the parameters that it declares in its `param()` block. That works for `script` preconditions and checks too. A rollback function also gets `-Captured`.
- Put quotes around YAML values with backslashes or brackets, such as `'HKCU:\...'`, or `'ip[]'` inside `{ }`.

### Built-in steps

`preconditions`, `warnings`, `capture`, `verify` and `state` are lists. Each entry has exactly one key: a built-in name, or `script` with a `script.ps1#Function` reference. Use a built-in when there is one, because every pack shares it. `jumpbag pack validate` reports a name that the engine doesn't have.

**Preconditions**

| Name | What it does |
| --- | --- |
| `os_build_at_least`, `registry_key_exists`, `service_exists`, `adapter_exists`, `wsl_distro_exists` | Passes when the PC has it |
| `hibernation_supported` | Passes when the PC can hibernate |
| `registry_write_allowed` | Names a registry hazard in the plan. `hive: HKCU` also limits writes to that hive. With `value`, turning a core service's `Start` back on isn't a hazard |
| `service_change_allowed` | Names a core service that the action turns down |
| `path_change_allowed` | Names system folders and other accounts' profiles |
| `delete_allowed` | Names the deletion of your files, an app's data, Windows' own files or another account's. Caches and rebuildable folders aren't hazards |

Your action may get a registry path, a service, a file to own or a path to delete from a parameter. If so, start with the matching `..._allowed` step. Then the plan can name the hazard before it runs.

**Captures:** `registry_value`, `service_state`, `dns_servers`, `display_mode`, `audio_defaults`, `windows_feature`, `wsl_config`, `wsl_distro`.

**Checks** (for `verify` and `state`):

- Registry, files and services: `registry_value_equals`, `registry_value_absent`, `file_exists`, `file_absent`, `service_state_is`, `recycle_bin_empty`
- Network: `internet_reachable`, `gateway_reachable`, `dns_answers`, `dns_servers_equal`, `resolve`
- Displays and sound: `display_active`, `display_confirmed`, `display_mode_is`, `audio_default_is`
- Windows and WSL: `component_store_healthy`, `windows_feature_is`, `wsl_config_is`

**Warnings:** `windows_update_managed` means that an organisation's policy decides where updates come from. `component_repair_blocked` means that DISM RestoreHealth probably can't download repair files under that policy.

Some details:

- For a registry key's default value, use `name: (default)`.
- `dns_servers` takes `adapter: $adapter`. An empty list means automatic. `dns_servers_equal` takes `servers: []` for automatic. `dns_answers` asks a DNS server directly, so Windows' cache can't hide a broken one.
- `wsl_distro_exists`, `wsl_distro` and `windows_feature` take `name`. `windows_feature_is` takes `name` and `state: on|off`. It counts a change that waits for a restart as done.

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

## Registry tweaks without a script

Most tweaks only set a few registry values. For those, you need no script:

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

The engine saves every value, writes the new ones and reads each one back. If that fails, or you run `jumpbag undo`, it puts the old values back and removes the keys it created. The plan names values on the hazard list, and those need a yes first.

Leave out `commands`, `apply`, `capture`, `verify` and `rollback`. The values have the same form as in the registry pack: decimal numbers, `a,b` lists, `3,0,0` bytes, and `(default)` for a key's default value. Put quotes around numbers, so that YAML keeps them as text.

A `set_registry` value can also come from a parameter: `path: $path`, or `${name}` inside a longer string. Then add a `registry_write_allowed` precondition with `hive`, so that the action stays in the hive it's meant for. Because of this, a literal value can't start with `$` or hold `${name}`. JumpBag reads both as the name of a parameter.

`.wslconfig`, display and audio changes work the same way, with `set_wsl_config` ([WSL](wsl.md#for-pack-authors)), `set_display` and `set_audio_default` ([displays and audio](peripherals.md#changes)).

## Scripts

A script is ordinary PowerShell in full language mode. It can use any command, .NET and modules.

- `Apply` gets the action's parameters as named parameters.
- `Rollback` gets `-Captured`, the saved state. With one `capture` entry, it's a hashtable. With several, it's a list in the order of the manifest. The engine puts back the registry values first, then runs it.
- Don't catch and hide errors. Let them throw, and the engine rolls back. It runs with `$ErrorActionPreference = 'Stop'`.
- `Add-Type` doesn't work in a JumpBag release, so `jumpbag pack validate` reports it. Use a .NET class that's already there, or run that part with `powershell.exe`.
- The engine runs the script as text, so `$PSScriptRoot` is empty. `$PackFolder` is the pack's own folder, for data files that you ship.
- A hazard is fine. The engine finds it in the apply script, and the plan names it (see [SAFETY.md](SAFETY.md#hazards)). Make sure that the way back works, and capture what the hazard changes.
- The engine looks for hazards only in code that the action can reach: top-level statements, the apply function and the functions it calls. So several actions can share one script file.
- The engine's PowerShell doesn't find Windows PowerShell modules by itself. For cmdlets such as `Set-DnsClientServerAddress` or `Get-NetFirewallRule`, list them in `commands`. The engine then imports the Windows module they need from System32. A script can also use `Import-Module`.

### Engine cmdlets

**`Edit-PathVariable`** edits PATH. Registry cmdlets would expand `%variables%` into the stored value, and this one keeps them. It never removes Windows' own folders.

```
Edit-PathVariable -Scope user|machine -Operation Dedupe|Remove|Add|Restore [-Entry <folder>] [-Position start|end] [-Test]
```

`-Test` says whether there's anything left to do, which is useful in a verify step. Capture the value with `registry_value`. Restore it with `-Operation Restore -Value $Captured.value -Existed:$Captured.valueExists`.

**`Invoke-WslManagement`** runs the common `wsl.exe` operations. It checks distro names and folders, and passes arguments without a shell. Scripts can also call `wsl.exe` directly.

```
Invoke-WslManagement -Operation Shutdown|Terminate|SetDefault|Move|Unregister|Update|Running [-Distro <name>] [-Location <folder>]
```

**`Get-SessionProtocolType`** says how the person is connected: `0` at the PC itself, `2` over Remote Desktop, `-1` when Windows doesn't say.

**Security and devices.** `Get-ItemSecurity` and `Set-ItemSecurity` read and write a file's or folder's owner and permissions as SDDL, for capture and undo. `Grant-ItemOwnership` makes an account the owner with full control, and `Test-ItemOwnership` checks it. `Get-RegistryKeySecurity` and `Set-RegistryKeySecurity` do the same for a registry key. `Get-DriverInventory` returns pnputil's device and driver XML on every Windows version. `Edit-KeyboardLayout` adds or removes a keyboard without reordering languages.

### Boot changes

An action that touches `boot` must try its change once. The validator checks this. In the apply function, call:

```powershell
Start-BootTrial -Settings @{ name = 'value' } -Description '...'
```

The change goes on a copy of the current boot entry. Windows starts from the copy once, with BitLocker suspended for that restart, and the old entry stays the default. Two minutes after Windows starts, a SYSTEM task looks at which entry it started from. If it was the copy, the task puts the change on the original entry. Otherwise it drops the change.

Capture with `Get-BootSetting -Names ...`, which returns `entry` and `values`. Undo with `Undo-BootChange -Original $Captured.original -Previous $Captured.previous`, which also cancels a trial that hasn't restarted yet. `jumpbag boot status` shows a trial that waits for its restart.

A change that can't stop Windows from starting, such as the boot menu's timeout, touches `boot-menu` instead. It needs no trial.

## How the engine runs an action

`jumpbag run <action> name=value` runs these steps in order. `jumpbag plan` shows them and changes nothing.

1. **Refuse early.** The engine stops if the pack fails validation, a parameter is missing or wrong, or a script doesn't parse. It also stops if the action needs administrator rights that the process doesn't have. A Confirm-tier action or a hazard needs `--yes`, the person's approval in chat.
2. **Preconditions.** If one fails, it stops. Nothing has changed.
3. **Capture.** It saves the current state. If that fails, it stops. Nothing has changed.
4. **Restore point**, for the Confirm tier and hazards. It asks Windows for one and records the result. This never blocks the action. Windows skips it when the process isn't elevated, System Protection is off, or it already made one in the last 24 hours.
5. **Journal.** It records the entry as `applying` before it touches anything. So an interrupted change can still be found and undone.
6. **Apply.** If it throws, the engine rolls back.
7. **Verify.** If a check fails, the engine rolls back.
8. **Dead-man's switch**, if the action has one. The engine waits `window_s` and then runs the check up to 3 times. If it still fails, the engine rolls back. This uses only built-in code, so it works offline.
9. **Commit.**

**If `jumpbag.exe` dies during the wait**, a one-time SYSTEM task takes over. The engine creates it (`\JumpBag\deadman-<entry>`) before the wait, and removes it once it decides. It does this for elevated runs of actions with `elevation: required`. The task runs `jumpbag journal settle <entry>` a minute after the window, and two minutes after boot. That runs the same check, and keeps or reverts the change. It waits up to 30 seconds for the journal lock. The engine saves a failed check before it reverts, so a task that finds one doesn't run the check again. It finishes the revert. The task ends a day after it was due, and Windows then deletes it. A display check that asks a person has no such task, because it needs that person's session.

### Rollback and undo

A rollback puts back the saved registry values and runs the pack's `Rollback`, if it has one. Then it captures the state again, and compares it with the saved copy. The saved state decides, also when `Rollback` throws. If they differ, the outcome is `rollback-failed`. A safety stop then blocks every other change, approved or not. Someone has to check the PC and run `jumpbag safety-stop clear`.

`jumpbag undo <entry>` does the same thing later, from the journal. You can undo each change once. Undo puts back only the registry values that the action itself saves.

**Undo stops when something else changed the state later.** When a change is kept, the engine runs the captures again and saves that state in the entry too. Before undo, it runs them once more. Undo stops when a capture now matches neither the saved state before the change nor the one after it. It shows the difference and changes nothing, at every tier. A later JumpBag change, an installer or a command can cause this. If the capture can't run now, undo stops too. `jumpbag undo <entry> --yes` puts the old state back anyway, and the undo's entry records what it replaced.

- A capture that fails right after the change isn't compared. After `storage.files.recycle`, for example, the item is gone.
- Entries from 0.1.0-beta.3 and earlier have no saved state after the change. Undo puts them back without this check.
- A boot change kept after its trial restart isn't compared. Undo puts the old setting back even if something changed it since.

**Captures of many files.** A script capture can return `compare = 'by-path'` with an `items` list of objects that each have a `path`. Undo is then complete when every saved item that still exists is back as it was. Files that were deleted or created later don't make it fail. The restore function should skip saved paths that no longer exist. The permissions pack does this.

### Interrupted changes

Only one change runs at a time. If you start a second one, it waits up to 90 seconds for the first. After that, it's refused.

If the process dies during a change, the entry stays at `applying`. The next `jumpbag run`, `jumpbag undo` or `jumpbag journal` marks it as **interrupted**. The engine then refuses new changes until a person undoes it (`jumpbag undo <entry>`), or checks it and keeps the state it left (`jumpbag journal resolve <entry>`).

The journal is one JSON file for each change, in `%LOCALAPPDATA%\JumpBag\journal`. To use another folder, pass `--journal` or set `JUMPBAG_JOURNAL`. `jumpbag journal` lists the changes, and `jumpbag journal <entry>` shows every step.

## Tests

### Round trips (required)

`jumpbag pack roundtrip packs` runs every reversible action for real on a disposable PC, and then undoes it. The action's own checks must pass, and undo must put back exactly the state that was there before.

An action without required parameters runs as it is. For the others, `tests/roundtrip.yaml` gives the parameters, or says why the action can't run on a disposable PC:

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

`jumpbag pack validate` fails a pack if a reversible action needs parameters and has no case and no skip. Each round trip ends as passed, failed or not applicable. Not applicable means that the plan or a precondition says it can't run there, such as GPU scheduling with no GPU. Only a failure fails the run. Irreversible actions have no round trip.

**Where they run.** Round trips refuse to run on a real PC. They need a virtual machine, as the hardware model shows, and something that only an administrator can set. Many everyday PCs are virtual machines too (Windows 365, Dev Box, Parallels), so one sign isn't enough. They accept:

- Windows Sandbox, which they know by its user and its container service.
- A virtual machine that an administrator marked as disposable, with `DisposableMachine` = 1 (DWORD) in `HKLM\SOFTWARE\JumpBag\Testing`. CI sets this on its GitHub runner. Writing it with the registry pack is a `test-marker` hazard.

A release build accepts only Windows Sandbox. So `Invoke-RoundTrips.ps1 -Release <zip>` can test the release programs before you tag.

**On your own PC,** run `tests/sandbox/Invoke-RoundTrips.ps1 [-Pack <name>] [-Action <id>]`. It opens a Windows Sandbox that closes by itself. Smart App Control may block the unsigned programs there ("An Application Control policy has blocked this file"). If so, add `-DisableAppControlInSandbox`. It turns Smart App Control off only inside that Sandbox.

### Pester

A pack with scripts also has Pester tests in `tests/`. They cover helper functions, such as parsing and validation, that are hard to reach through a whole action.

## Check your pack

```powershell
dotnet run --project src/JumpBag.Cli -- pack validate packs/<name>
Invoke-Pester -Path packs/<name>
./tests/sandbox/Invoke-RoundTrips.ps1 -Pack <name> -DisableAppControlInSandbox   # runs its actions for real in Windows Sandbox
```
