# Editing safely

## What the registry pack does for every edit

1. **Refuses protected keys** before reading or saving anything (`registry_write_allowed`). User actions also refuse anything outside HKCU, and machine actions anything outside HKLM.
2. **Saves** the current value, its type, and whether the key existed.
3. **Writes** the value, creating the key if needed.
4. **Verifies** that the value now reads back as requested. If not, it rolls back.
5. **Journals** the change. `jumpbag undo <entry>` restores the saved value and type, or removes the value or the key it created, and then checks the result.

## Commands

```powershell
# Look first (read-only)
reg query "HKCU\Control Panel\Mouse"

# See the plan: validates everything, changes nothing
jumpbag plan registry.user-value.set "path=HKCU:\Control Panel\Mouse" name=MouseSpeed type=String value=0

# Apply after the user agrees
jumpbag run registry.user-value.set "path=HKCU:\Control Panel\Mouse" name=MouseSpeed type=String value=0 --yes --reason "turn off mouse acceleration"

# Delete a value (saved first, so it can be restored)
jumpbag run registry.user-value.delete "path=HKCU:\Software\Example" name=OldSetting --yes

# Machine-wide (HKLM) needs an elevated terminal
jumpbag run registry.machine-value.set "path=HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem" name=LongPathsEnabled type=DWord value=1 --yes

# History and undo
jumpbag journal
jumpbag journal <entry-id>
jumpbag undo <entry-id>
```

## Formats

- **Paths** can be `HKCU:\...`, `HKCU\...` or `HKEY_CURRENT_USER\...`. Quote the whole `path=...` argument when it contains spaces.
- **The (Default) value:** `name=(default)`.
- **DWord and QWord** take decimal numbers only (`value=255`, not `0xff`). DWord values above 2147483647 are not supported yet.
- **MultiString** takes commas between items: `value=first,second`.
- **Binary** takes decimal bytes separated by commas: `value=3,0,0,0`.
- **An empty string** is written as `value=` with nothing after the equals sign.

## Several related values

When a tweak needs several values (for example, all three mouse values), run one action per value. Each becomes its own journal entry, so each can be undone separately. Tell the user they belong together, and undo them together if the result isn't wanted.

## Never

- Write with `regedit`, `reg add`, `reg import`, `Set-ItemProperty` or `New-ItemProperty`. These skip the saved state, the protected list and the journal.
- Import `.reg` files, especially from the internet. Read them, then apply the values you understand one by one.
- Take ownership of keys owned by TrustedInstaller, or change key permissions.
- Use "registry cleaners." They delete keys based on guesses and gain nothing measurable.
- Edit protected keys some other way after the pack refuses them.

## Troubleshooting

| Symptom | Likely cause | What to do |
| --- | --- | --- |
| The value changed but nothing happened | Not reloaded yet | Check [when it applies](structure.md#when-a-change-takes-effect): Explorer restart, sign-out or reboot |
| Nothing happens, even after a reboot | Wrong type (String versus DWord) | Read an existing value of that name, or the map; undo and write the right type |
| A setting reverts by itself | Group Policy or MDM, or the app rewrites it on exit | `gpresult /r` (read-only); close the app before editing |
| "Access denied" in HKCU or HKLM, even as admin | TrustedInstaller ownership, or Windows' protection driver (UCPD) | Use Settings. Don't take ownership |
| A 32-bit app ignores an HKLM setting | 32-bit registry view | The app reads `HKLM\SOFTWARE\WOW6432Node\...` |
| `jumpbag plan` says the key is protected | It's on the core protected list | Explain the risk; don't look for another way in |
| The edit broke something | – | `jumpbag journal`, then `jumpbag undo <entry-id>`, then apply it again (Explorer restart, sign-out or reboot) |
