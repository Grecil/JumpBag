<!-- Use for: Understand and manage disks, partitions and volumes on Windows - reading the layout safely with PowerShell, extending or shrinking partitions, the recovery partition problem, formatting and fixing USB sticks, and the dangerous diskpart commands (clean, format, delete) with the checks that keep the wrong disk from being wiped. Use when the user asks about partitions, diskpart, Disk Management, a USB stick that shows the wrong size or won't work, or extending C:. -->

# Disks, partitions and volumes

## Rules

- **Reading the layout is free and must come first:** `Get-Disk`, `Get-Partition`, `Get-Volume`, `Get-PhysicalDisk`. These need no admin for most fields.
- **Destructive operations are the most dangerous thing in this repository's scope.** `diskpart clean` and `clean all`, `delete partition`, `format`, `convert`, and `Clear-Disk` erase data instantly and can't be undone.
  - Never run them yourself. Give the user the exact steps, and let them run them.
  - Before giving them, identify the disk **three ways**: number, size and model (`Get-Disk | Format-Table Number, FriendlyName, Size, BusType, PartitionStyle`). Read them back: "Disk 2, SanDisk Ultra, 29.8 GB, USB. Everything on it will be erased."
  - Never on disk 0 or the disk holding C: or the boot partition, unless the user is deliberately reinstalling Windows and has a backup.
- **Resizing** (shrink and extend) keeps data, but a failure can corrupt the volume. It is Confirm tier and needs a backup of anything important first.
- Prefer **Disk Management** (`diskmgmt.msc`) for one-off GUI changes; it shows the layout visually and makes the wrong disk harder to pick.

## Reading the layout

```powershell
Get-Disk | Format-Table Number, FriendlyName, Size, BusType, PartitionStyle, OperationalStatus
Get-Partition | Format-Table DiskNumber, PartitionNumber, DriveLetter, Size, Type
Get-Volume | Format-Table DriveLetter, FileSystemLabel, FileSystem, Size, SizeRemaining, HealthStatus
```

`get_system_overview` and `get_recovery_options` also give drive types, file systems and free space.

## Typical tasks

| Task | How |
| --- | --- |
| Extend C: | Needs **unallocated space directly after C:**. Usually a Recovery partition sits in the way. Moving or recreating it needs care: `reagentc /info` (read-only) shows whether WinRE uses it; use Disk Management or ask before changing anything. Then: `Resize-Partition -DriveLetter C -Size (Get-PartitionSupportedSize -DriveLetter C).SizeMax` |
| Shrink a partition | `Get-PartitionSupportedSize -DriveLetter D` (read-only) shows the limit; `Resize-Partition -DriveLetter D -Size <bytes>`. Unmovable files (pagefile, hibernation, shadow copies) limit how far it shrinks |
| New partition in free space | `New-Partition -DiskNumber <n> -UseMaximumSize -AssignDriveLetter`, then `Format-Volume -DriveLetter <X> -FileSystem NTFS -NewFileSystemLabel "Data"` |
| Change a drive letter | `Set-Partition -DriveLetter E -NewDriveLetter F`. Never change C:; programs installed on that drive may break |
| USB stick shows the wrong size, or won't format | User runs diskpart: `list disk`, `select disk <n>` (checked three ways), `clean`, `create partition primary`, `format fs=exfat quick`, `assign`. It erases the stick |
| Which file system | NTFS for internal drives; exFAT for USB sticks shared with Macs, TVs or cameras; FAT32 only for old devices (4 GB file limit) |

## MBR or GPT

`PartitionStyle` from `Get-Disk`: GPT is required for UEFI boot and disks over 2 TB. Converting a data disk with `convert gpt` erases it. Converting the system disk without data loss uses `mbr2gpt /validate` (read-only check) and then `mbr2gpt /convert` (add `/allowFullOS` when running from Windows instead of Windows PE), and the firmware must then be switched to UEFI. It is Confirm tier with a backup first.

## Health first

Before any partition work, check `get_hardware_health`: a disk that isn't healthy needs a backup, not a resize.
