<!-- Use for: End-to-end guide to the Windows registry - how it is organized, where common settings live, what is safe to change, how to change it reversibly with the registry pack (saved old value, undo, protected keys refused), when changes take effect, and how to troubleshoot edits that don't apply. Use whenever the user asks about regedit, registry keys or values, "registry tweaks", or a Windows setting that lives in the registry. -->

# Windows registry

The registry is Windows' settings database. Almost every setting lives there, but editing it by hand is how people break Windows. This skill makes registry work **precise, reversible and refused where dangerous**.

## Rules

1. **Never write the registry directly.** No `regedit`, `reg add`, `reg delete`, `reg import`, `Set-ItemProperty` or `New-ItemProperty`. Every change goes through the registry pack, which saves the old value and type, checks the result, and can undo it. Direct writes skip all of that.
2. **Reading is fine.** Use `reg query` or `Get-ItemProperty` to look at current values before proposing anything.
3. **Prefer the right tool over a raw edit.** Use Settings when the setting is there, and a dedicated pack when one exists: the startup pack for startup programs, and the curated tweaks in the **privacy**, **gaming** and **explorer** packs (`jumpbag actions` lists them). A curated tweak is reviewed, labelled with when it takes effect, and undoable as one unit. Use a raw registry edit when none of these covers it.
4. **Every edit is Confirm tier.** Show the user the plan: what changes, the current value, the new value, when it takes effect, and how to undo it. Run it only after the user says yes in chat.
5. **Never weaken security,** and don't try to work around protected keys. When the core refuses a key, explain why; don't look for another way in.
6. **No "registry cleaners," no `.reg` files from the internet,** and never take ownership of keys owned by TrustedInstaller.

## Workflow

1. **Find the setting.** Check [the settings map](registry/settings-map.md). If it isn't there, explain the structure from [how the registry works](registry/structure.md) and say what you are unsure of. Don't guess value names.
2. **Read the current value** with `query_registry` (read-only, no shell needed), for example path `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced` and value `HideFileExt`. It won't read the SAM or SECURITY hives or the keys holding Wi-Fi names.
3. **Plan the change.** `jumpbag plan` validates it and shows each step without changing anything.
4. **Ask the user.** Give the current value, the new value, the effect, when it applies, and the undo command.
5. **Run it** once the user has agreed: the JumpBag service asks them to approve HKLM changes in a dialog at the desktop (without the service, pass `--yes`).
6. **Make it take effect.** Tell the user whether it needs nothing, an Explorer restart, a sign-out or a reboot. Don't restart Explorer or reboot yourself; ask.
7. **Confirm it worked.** If it didn't, check [troubleshooting](registry/editing.md#troubleshooting), and offer `jumpbag undo`.

Full command reference and examples: [editing safely](registry/editing.md).

## The commands

The registry pack has four actions, all Confirm tier:

| Action | Writes | Needs admin |
| --- | --- | --- |
| `registry.user-value.set` | HKCU (your account) | No |
| `registry.user-value.delete` | HKCU | No |
| `registry.machine-value.set` | HKLM (all users) | Yes |
| `registry.machine-value.delete` | HKLM | Yes |

```powershell
jumpbag plan registry.user-value.set "path=HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" name=HideFileExt type=DWord value=0
jumpbag run  registry.user-value.set "path=HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced" name=HideFileExt type=DWord value=0 --yes --reason "show file extensions"
jumpbag journal
jumpbag undo <entry-id>
```

Which `jumpbag.exe` to run:

- **From an elevated terminal** (any action marked `elevation: required`, or when Claude Code runs as administrator): `& "C:\Program Files\JumpBag\cli\jumpbag.exe" ...`. It's the only copy that will run elevated; the one in the user's folder refuses, because other programs the user runs could change it. Its journal is `%ProgramData%\JumpBag\journal`. If it isn't installed, the user runs `skill\install.ps1 -Machine` from an elevated prompt.
- **Without administrator rights**: `& "$env:LOCALAPPDATA\JumpBag\cli\jumpbag.exe" ...`, with a per-user journal.
- Undo with the same copy that made the change, since each keeps its own journal. Changes made elevated before the machine install are in the per-user journal; undo those with `--journal "$env:LOCALAPPDATA\JumpBag\journal" --allow-untrusted` only after telling the user why that flag exists.

## Reference

- [How the registry works](registry/structure.md): hives, keys, value types, 32/64-bit views, policies versus preferences, permissions, and when changes take effect.
- [Settings map](registry/settings-map.md): where common settings live, with values and how they apply.
- [Editing safely](registry/editing.md): value formats, quoting, protected keys, undo, and troubleshooting.
