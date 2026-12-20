<!-- Use for: Understand and manage BitLocker and Device Encryption safely - checking status, making sure the recovery key is backed up, suspending protection before BIOS or firmware updates, turning encryption on, and what to do at a BitLocker recovery screen. Use when the user asks about BitLocker, drive encryption, a recovery key, a blue "BitLocker recovery" screen, or is about to update the BIOS. -->

# BitLocker

## Rules

- **Status checks are read-only:** `manage-bde -status`, `Get-BitLockerVolume` (both admin). `get_security_status` reports the system drive's state without admin.
- **Recovery keys are secrets.** Never print a recovery key into the conversation, a log or a file the user didn't ask for. To check a key is backed up, confirm that a protector of type "Numerical Password" exists, and point the user to where it is stored.
- **Turning BitLocker off (decrypting) weakens security.** Do it only when the user explicitly asks and understands that a lost or stolen laptop then exposes their files. It is Confirm tier, with that warning.
- **Before turning encryption on, the recovery key must be saved** somewhere other than this PC. Without it, a hardware or firmware change can lock the user out of their own data for good.
- Suspending protection before a BIOS update is the right thing to do, and it resumes after the given number of reboots.

## Status

```powershell
manage-bde -status C:
Get-BitLockerVolume | Format-Table MountPoint, VolumeStatus, ProtectionStatus, EncryptionPercentage, KeyProtector
(Get-BitLockerVolume -MountPoint C:).KeyProtector | Format-Table KeyProtectorType, KeyProtectorId  # types and IDs only, never the key
```

| Field | Meaning |
| --- | --- |
| Protection On | Encrypted and protected |
| Protection Off, Fully Encrypted | Suspended: data is encrypted but the key is stored in the clear until it resumes |
| Fully Decrypted | Not encrypted |
| Encryption in progress | Still encrypting; it continues in the background |

## Is the recovery key backed up?

- Microsoft account: the user signs in at `aka.ms/myrecoverykey` and checks that the key ID matches the one shown by `(Get-BitLockerVolume -MountPoint C:).KeyProtector | Select-Object KeyProtectorType, KeyProtectorId` (compare only the first characters of the ID, and don't run `manage-bde -protectors -get`, because it prints the key).
- Work or school PCs: the organization stores it (Entra ID or Active Directory); IT can retrieve it.
- Otherwise: a printed copy or a file on a USB drive. If none exists, back it up before anything else: Control Panel, BitLocker Drive Encryption, "Back up your recovery key".

## Common tasks (Confirm tier)

| Task | Command |
| --- | --- |
| Suspend for one reboot before a BIOS or firmware update | `Suspend-BitLocker -MountPoint C: -RebootCount 1` |
| Resume now | `Resume-BitLocker -MountPoint C:` |
| Turn on (Pro and higher) | Control Panel, BitLocker Drive Encryption, "Turn on BitLocker". It walks through saving the key |
| Device Encryption (Home) | Settings, Privacy & security, Device encryption. It needs a Microsoft account to store the key |
| Turn off (decrypt) | `Disable-BitLocker -MountPoint C:`, only on explicit request, with the warning above |

## At a BitLocker recovery screen

1. It shows a **key ID**. Find the key with that ID: `aka.ms/myrecoverykey` from another device, the organization's IT, or the printed copy.
2. Common triggers: a BIOS or firmware update without suspending, changed boot order or Secure Boot settings, a moved disk, a TPM reset, or repeated failed sign-ins.
3. After entering the key, Windows starts normally. If it asks again on every boot, the trigger is still there (for example, a boot setting that changed); suspend and resume BitLocker once settings are back to normal so it resets its measurements.
4. Without the key, the data can't be recovered. Don't suggest tools that claim otherwise.
