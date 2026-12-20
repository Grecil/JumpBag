<!-- Use for: End-to-end guide to the Windows registry - how it is organized, where common settings live, what each change does, how to change it reversibly with the registry pack (saved old value, undo, hazards named before they run), when changes take effect, and how to troubleshoot edits that don't apply. Use whenever the user asks about regedit, registry keys or values, "registry tweaks", or a Windows setting that lives in the registry. -->

# Windows registry

The registry is Windows' settings database. Almost every setting lives there. This playbook makes registry work **precise and reversible**, with the risky keys named before anything changes.

## Rules

1. **Prefer the registry pack for writes.** It saves the old value and type, checks the result, and `jumpbag undo` puts it back. When it doesn't fit (a whole key, a `.reg` file the user wants, a TrustedInstaller key), use `reg` or PowerShell from your shell: `jumpbag capture <key>` first, then show `jumpbag diff`; `jumpbag rollback` puts it back.
2. **Reading is fine, everywhere.** `query_registry` reads any key with nothing hidden; `reg query` and `Get-ItemProperty` work too.
3. **Prefer the right tool over a raw edit.** Use Settings when the setting is there, and a dedicated pack when one exists: the startup pack for startup programs, and the curated tweaks in the **privacy**, **gaming** and **explorer** packs (`jumpbag actions` lists them). A curated tweak is reviewed, labelled with when it takes effect, and undoable as one unit. Use a raw registry edit when none of these covers it.
4. **Every pack edit is Confirm tier.** Show the user the plan: what changes, the current value, the new value, when it takes effect, and how to undo it. Run it with `--yes` after the user says yes.
5. **Hazard keys need a yes, not a workaround.** Security settings, sign-in, boot and malware hiding places (Winlogon, IFEO, AppInit) show `HAZARD:` in the plan with what can go wrong and the way back. Tell the user both; run it with `--yes` once they agree.
6. **No "registry cleaners."** Read a `.reg` file before importing it, and say what each value does.

## Workflow

1. **Find the setting.** Check [the settings map](registry/settings-map.md). If it isn't there, explain the structure from [how the registry works](registry/structure.md) and say what you are unsure of. Don't guess value names.
2. **Read the current value** with `query_registry`, for example path `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced` and value `HideFileExt`. It reads every hive this process can open; the SAM and SECURITY hives need SYSTEM.
3. **Plan the change.** `jumpbag plan` validates it and shows each step without changing anything.
4. **Ask the user.** Give the current value, the new value, the effect, when it applies, and the undo command.
5. **Run it** once the user has agreed, with `--yes`. For HKLM changes, start a session (`jumpbag session start` or the `start_session` tool) unless the client is already elevated.
6. **Make it take effect.** Tell the user whether it needs nothing, an Explorer restart, a sign-out or a reboot. Don't restart Explorer or reboot yourself; ask.
7. **Confirm it worked.** If it didn't, check [troubleshooting](registry/editing.md#troubleshooting), and offer `jumpbag undo`.

Full command reference and examples: [editing safely](registry/editing.md).

## The commands

The registry pack has five actions, all Confirm tier:

| Action | Writes | Needs admin |
| --- | --- | --- |
| `registry.user-value.set` | HKCU (your account) | No |
| `registry.user-value.delete` | HKCU | No |
| `registry.machine-value.set` | HKLM (all users) | Yes |
| `registry.machine-value.delete` | HKLM | Yes |
| `registry.key-ownership.take` | Makes Administrators the owner of one HKLM key with full control, for keys TrustedInstaller owns | Yes |

A write to a TrustedInstaller-owned key fails with access denied even as administrator. `registry.key-ownership.take path=<key>` first (a `protected-key` hazard), then the value action, then undo the ownership entry once the change is made: undo puts the saved owner and permissions back exactly. Undo the value change first if both are undone, since it needs the ownership. Only that one key changes, not its subkeys.

```powershell
jumpbag plan registry.user-value.set "path=HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" name=HideFileExt type=DWord value=0
jumpbag run  registry.user-value.set "path=HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" name=HideFileExt type=DWord value=0 --yes --reason "show file extensions"
jumpbag journal
jumpbag undo <entry-id>
```

Which `jumpbag.exe` to run:

- **Run** `jumpbag ...`: setup puts it on PATH, and the full path is `$env:LOCALAPPDATA\JumpBag\current\jumpbag.exe`. For actions marked `elevation: required` (every HKLM change), start a session (`jumpbag session start` or the `start_session` tool), or run the command in an elevated terminal.
- One journal, `%LOCALAPPDATA%\JumpBag\journal`, holds every change, elevated or not. Changes made before this version as administrator are in `%ProgramData%\JumpBag\journal`: pass `--journal` with that folder to undo one.

## Reference

- [How the registry works](registry/structure.md): hives, keys, value types, 32/64-bit views, policies versus preferences, permissions, and when changes take effect.
- [Settings map](registry/settings-map.md): where common settings live, with values and how they apply.
- [Editing safely](registry/editing.md): value formats, quoting, hazard keys, undo, and troubleshooting.
