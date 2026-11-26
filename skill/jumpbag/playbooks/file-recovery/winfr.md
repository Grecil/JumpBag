# Windows File Recovery (winfr) reference

winfr is Microsoft's free command-line recovery tool, from the Microsoft Store (product 9N26S50LN705). It needs Windows 10 version 2004 or later, and administrator rights. It reads the source drive directly and never writes to it; recovered files go into a `Recovery_<date and time>` folder inside the destination.

**Syntax changes between winfr versions.** Before relying on a switch beyond the basics below, read the installed version's help, which is read-only: `winfr /?` and `winfr /!` (advanced switches).

## Basic form

```
winfr <source-drive>: <destination-folder> /<mode> [/n <filter>]... [switches]
```

The recovery pack builds exactly this: the source drive, the destination folder, `/regular` or `/extensive`, `/a` (accept prompts, because the run was already approved), and one `/n` per filter.

## Choosing a mode

| Situation | File system | Mode |
| --- | --- | --- |
| Deleted recently | NTFS | `/regular` |
| Deleted a while ago, or the drive has been used a lot since | NTFS | `/extensive` |
| After a quick format | NTFS | `/extensive` |
| Corrupted drive | NTFS | `/extensive` |
| USB stick, SD card, camera card | FAT or exFAT | `/extensive` |
| ReFS | ReFS | `/extensive` |

Check the file system with `get_recovery_options` (`fileSystem` per drive).

- **Regular** uses NTFS's file table: it is fast, and keeps names and folders.
- **Extensive** scans the whole drive: it is slow (hours on large drives), and files found only by their content signature may lose their names and folders.

## Filters (`/n`)

| Filter | Matches |
| --- | --- |
| `/n *.docx` | All Word documents |
| `/n \Users\<name>\Documents\` | Everything that was in that folder (note the trailing backslash) |
| `/n \Users\<name>\Pictures\*.jpg` | JPEGs in that folder |
| `/n *invoice*` | Any file with "invoice" in its name |

Paths in filters start at the drive's root, without the drive letter. Several filters can be combined; in the recovery pack, separate them with `;`. Filters on names and paths work best in regular mode; extensive mode may not know original names.

## Other switches (check `winfr /!` for your version)

| Switch | Use |
| --- | --- |
| `/k` | Also recover system files |
| `/u` | Also recover files that weren't deleted (for example, from the Recycle Bin) |
| `/o:a`, `/o:n`, `/o:b` | When a file already exists in the destination: overwrite always, never, or keep both |
| `/e` | Turn off the default exclusion of some file types |
| `/a` | Accept all prompts (the pack always adds this) |

The recovery pack exposes only source, destination, mode and filters. For anything else, show the user the full command, explain it, and let them run it themselves in an elevated terminal. Keep the same rule: the destination must be on a different drive.

## Destination and space

- The destination must be on a different drive than the source. A different partition of the same physical disk is safe for the data, but slower than a USB drive.
- It needs free space for everything matched. Filter narrowly when space is short.
- winfr creates the destination folder if needed, and puts results in `Recovery_<date and time>` under it.

## Reading the result

- winfr reports progress and how many files it recovered. The pack records the last lines in the journal (`jumpbag journal <entry-id>`).
- Zero files in regular mode: try extensive mode. Zero in extensive mode on an SSD with TRIM is expected; the data is gone from the drive.
- winfr has no undo and needs none: it never changed the source. Delete the Recovery folder to clean up.
