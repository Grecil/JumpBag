<!-- Use for: Copy, move, back up and mirror large folders safely with robocopy - resumable copies, keeping timestamps, excluding folders, logging, multi-threading, and above all a dry run with /L before anything that deletes (/MIR, /PURGE, /MOVE). Use when the user wants to copy or back up lots of files, move data to another drive, sync two folders, or asks about robocopy. -->

# robocopy

## Rules

- **Always dry-run first with `/L`.** `/L` lists what would be copied, deleted or skipped, and changes nothing. Show the user the summary before the real run.
- **Destructive switches need explicit approval, every time:**
  - `/MIR` and `/PURGE` *delete* files in the destination that aren't in the source. Pointed at the wrong folder, or with source and destination swapped, they wipe data.
  - `/MOVE` and `/MOV` delete files from the source after copying.
- Never `/MIR` into a folder that holds anything else (a drive root, a user folder, a folder with other backups). Mirror into a dedicated folder such as `E:\Backup\Documents`.
- Read the source and destination back to the user in plain words before running: "Copy from C:\Users\you\Documents to E:\Backup\Documents, and delete anything in E:\Backup\Documents that isn't in Documents."
- Copies that only add files are safe and need just a normal yes.

## Basic form

```
robocopy "<source>" "<destination>" [files] [options]
```

robocopy copies folder contents (not the folder itself). Quote paths with spaces, and don't end a quoted path with a backslash (`"E:\Backup\"` breaks quoting; write `"E:\Backup"`).

## Recipes

| Goal | Command |
| --- | --- |
| Copy everything, keep timestamps, resumable, with a log | `robocopy "C:\Data" "E:\Data" /E /COPY:DAT /DCOPY:DAT /Z /R:2 /W:5 /MT:8 /LOG:"$env:USERPROFILE\Desktop\copy.log" /TEE /NP` |
| Dry run of the same | add `/L` |
| Mirror a backup (deletes extras in the destination) | `robocopy "C:\Users\you\Documents" "E:\Backup\Documents" /MIR /COPY:DAT /DCOPY:DAT /R:2 /W:5 /MT:8 /LOG:... /TEE /NP` (after a `/L` run and an explicit yes) |
| Only newer or changed files | the default behavior; add `/XO` to skip files that are older in the source |
| Skip folders or files | `/XD node_modules .git '$RECYCLE.BIN'` and `/XF *.tmp *.log` |
| Move to another drive | `/E /MOVE`, after a `/L` run and an explicit yes; check the copy before anything else is deleted |
| Files in use or protected (admin) | `/B` (backup mode), from an elevated terminal |

Option notes: `/E` includes empty subfolders; `/COPY:DAT` copies data, attributes and timestamps (`/COPYALL` also copies permissions and owner, which needs admin and is rarely wanted for personal backups); `/R:2 /W:5` limits retries (the default of a million retries hangs on locked files); `/MT:8` copies with 8 threads (good for many small files; use fewer on HDDs). In PowerShell, keep the single quotes around `'$RECYCLE.BIN'`: in double quotes it loses its name.

## Exit codes

robocopy's exit codes are bit flags, not errors:

| Code | Meaning |
| --- | --- |
| 0 | Nothing to copy, already in sync |
| 1 | Files copied |
| 2 | Extra files in the destination (not deleted without /MIR or /PURGE) |
| 3 | 1 + 2 |
| 4 | Mismatched files or folders |
| 5-7 | Combinations of the above; still successful |
| 8 or more | Some files failed to copy; read the log |

## Checking the result

Read the summary table at the end of the log (Copied, Skipped, Mismatch, FAILED, Extras). FAILED above 0 means some files didn't copy, usually because they were in use or access was denied; the log names them.
