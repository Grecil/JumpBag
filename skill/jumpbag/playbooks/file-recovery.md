<!-- Use for: Recover deleted or lost files on Windows, step by step - what to stop doing immediately, the quick places to check first (Recycle Bins, OneDrive, previous versions, File History, app autosave, git), then Microsoft's Windows File Recovery (winfr) with the right mode, filters and a safe destination, and an honest read on what can't be recovered (especially SSDs with TRIM). Use whenever someone has deleted, lost, overwritten or formatted files, or asks about winfr or undeleting. -->
# Recovering deleted files

Someone who has lost files is stressed, and the most common mistake makes things worse: writing more data to the same drive. Work through this calmly and in order. Each step is cheaper and more likely to succeed than the next.

## Before step 0: were they deleted, or did the folder move?

"My desktop files are gone" is often a folder that moved, not deleted files. Call `get_user_folders` (read-only, counts only) first:

- **A folder now lives in OneDrive** (`location: "OneDrive"`) and the old local folder still holds items (`leftovers`): the files are in the old `C:\Users\<name>\Desktop` or `Documents`; nothing was deleted. Help the user move what they need across.
- **A folder points at a location that's gone** (`exists: false`): a removed drive or a stale OneDrive folder. The files are wherever that location was; Restore Default in the folder's Properties, Location tab, puts the folder back.
- **OneDrive was signed out or removed** while Desktop, Documents or Pictures still live in the OneDrive folder: the files are usually still there on disk, just no longer backed up. If they were set to "online only", they're in the cloud: sign in at onedrive.live.com, and check its Recycle bin.

Only when the files are truly missing from all of these, go on with step 0. (This check only reads; it writes nothing to the drive.)

## Step 0: stop writing to the drive (say this first)

Deleted files stay on disk only until something overwrites that space. Tell the user at once, before anything else:

- **Don't save, download, install or copy anything to the drive the files were on.** If that is C:, close what isn't needed, and pause cloud sync and browser downloads where possible.
- **Never recover onto the same drive.** The recovery pack refuses this.
- If the files are very important and were on an HDD or a USB stick, the safest choice is to stop using the PC and get a USB drive to recover onto.

## Step 1: understand the situation

Call `get_recovery_options` (read-only). Ask only what it can't tell you:

- What was lost (file names, types, folder), and roughly when?
- How: deleted with Shift+Delete, emptied from the Recycle Bin, deleted by an app or a script, a formatted drive, a corrupted drive?
- Which drive was it on?

Then set expectations honestly:

| Drive (from the tool) | Chance with winfr |
| --- | --- |
| HDD, deleted recently, little written since | Good |
| HDD, deleted long ago or heavily used since | Partial |
| USB stick or SD card (no TRIM) | Fair to good with extensive mode |
| SSD with TRIM on (`trimEnabled: true`), the Windows default | Low: the drive usually erases deleted blocks within minutes. Steps 2 and 3 matter most |
| Formatted with "quick format" | Fair, extensive mode |
| Full format, or overwritten | Near zero |

## Step 2: check the quick places

These take seconds and often solve it outright:

1. **Recycle Bin** on every drive (`recycleBinItems` from the tool). Restore from it in Explorer.
2. **OneDrive's online Recycle Bin** (`oneDrivePresent`) at onedrive.live.com, under Recycle bin. It keeps files for 30 days (93 for work or school accounts), even after they are deleted on the PC. Other cloud services (Google Drive, Dropbox, iCloud) have their own trash and version history.
3. **Previous versions** (shadow copies, from `shadowCopies` per drive): right-click the folder that held the file, choose Properties, then **Previous Versions**. They only exist if System Protection or backups made them. A restore point (`restorePoints`) shows a day to look for, but System Restore itself doesn't bring personal files back.
4. **File History** or **Windows Backup** (`fileHistoryConfigured`): Settings, System, Storage, Advanced, Backup, or search for "Restore your files with File History".
5. **App autosave and history:**
   - Office: File, Info, Manage Document, Recover Unsaved Documents.
   - VS Code: right-click the file and choose *Open Timeline*, or look in its Local History.
   - Git: `git reflog` and `git fsck --lost-found`.
   - Browsers: the Downloads page.
   - Email attachments, chat apps, and the device or person the file came from.

## Step 3: Windows File Recovery (winfr)

Use it only when step 2 failed. It needs **administrator rights** and a **destination on a different drive** with enough free space for what you recover.

1. **Install it if needed** (`winfrInstalled: false`). Installing writes to C:, so mention that small risk if the lost files were on C:.
   ```
   jumpbag run recovery.winfr.install --yes
   ```
   This needs approval (Confirm tier); undo uninstalls it. Alternatively, install "Windows File Recovery" from the Microsoft Store.
2. **Pick the mode** (details in [the winfr reference](file-recovery/winfr.md)):
   - `regular` for NTFS drives and files deleted recently. Fast.
   - `extensive` for files deleted a while ago, formatted or corrupted drives, and FAT or exFAT drives (most USB sticks and SD cards). Slow; it may not recover file names.
3. **Filter narrowly.** A whole-drive recovery can be huge, so match only what was lost: `filter=*.docx`, `filter=\Users\<name>\Documents\Thesis\`, or several separated by `;`.
4. **Plan, then run** once the user agrees. This needs administrator rights (a session, or an elevated terminal):
   ```
   jumpbag plan recovery.winfr.run source=C: destination=E:\Recovered mode=regular "filter=\Users\<name>\Documents\*.docx"
   jumpbag run  recovery.winfr.run source=C: destination=E:\Recovered mode=regular "filter=\Users\<name>\Documents\*.docx" --yes
   ```
5. **If regular mode finds nothing,** offer `extensive` with the same filter. Say it can take hours.

## Step 4: review the results

- winfr writes into `<destination>\Recovery_<date and time>\`, mirroring the original folder layout in regular mode.
- Open the important files to check them. Recovered files can be partly damaged, and extensive mode may give generic names (sort by type and size).
- Copy the good ones to their final place. Delete the rest of the Recovery folder when done; that is also how the recovery itself is undone.

## Afterwards: prevent the next time

Offer one concrete safety net: File History or Windows Backup to an external drive, OneDrive for the Documents and Desktop folders, or System Protection (restore points with previous versions) on C:. Note that on SSDs with TRIM, a backup is the only reliable recovery.

## Rules

- Never write to the drive being recovered, and never pick a destination on it.
- Never promise recovery, especially from an SSD with TRIM. Say what the chances are and why.
- Don't suggest third-party recovery tools from unknown sites; their installers write to the affected drive and some are malware. If winfr fails and the data is critical, suggest a professional data recovery service, and stop using the drive.
- Treat the lost files as private. Don't open or describe recovered files' contents beyond what the user asks.
