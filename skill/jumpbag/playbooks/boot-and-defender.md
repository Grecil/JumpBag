# Boot configuration and Defender exclusions

## The hypervisor, test signing, the boot menu

- **VMware, VirtualBox or anti-cheat that needs the hypervisor off:** `boot.hypervisor.set state=off`. Say what it also stops: WSL 2, Hyper-V, Windows Sandbox, and Memory Integrity and the rest of virtualization-based security. `state=auto` turns it back on.
- **Loading a driver in development:** `boot.test-signing.set state=on`. Secure Boot doesn't allow it: the action refuses while Secure Boot is on, and turning that off is a firmware step for the user. Windows shows "Test Mode" while it's on.
- **The boot menu's wait:** `boot.timeout.set seconds=N`. 0 hides a second system until it's raised again.
- **Which Windows starts by default (dual boot):** `boot.default.set entry=<GUID>`. A wrong GUID is refused with the list of entries and their names. Keep the timeout above 0 so the menu shows if the new default doesn't start. Linux started through the firmware's boot order (GRUB) isn't in this menu: that's set in the firmware.

Boot entry changes (hypervisor, test signing) are **tried once**. The change goes on a copy of the entry Windows runs from, the copy boots one time while the old entry stays the default, and BitLocker is suspended for that one restart. Tell the user that's what happens:

1. The plan shows a `boot-trial` hazard; run it with `--yes` after they agree.
2. They restart. If Windows starts, the change is kept about 2 minutes later, by a task; if it doesn't, the next restart is the old entry, unchanged.
3. `jumpbag boot status` shows a change waiting for its restart, or one just started. `jumpbag undo` before the restart cancels it; after it was kept, it puts the old setting back.

One boot change at a time: a second one is refused until the first has had its restart. After a change was kept, the next one also waits for one more restart, which deletes the copy of the entry.

Before any boot change, check where the BitLocker recovery key is (the [bitlocker](bitlocker.md) playbook), even though it's suspended for the trial.

## Defender exclusions

- **A build or repository folder that's slow because Defender scans every file written:** `defender.exclusion.add path=<folder>`. It's a hazard: say that malware saved there isn't found either, and exclude only folders of the user's own code and build output, never Downloads, a whole drive or a profile.
- **An exclusion the user didn't add** (`get_security_status` lists them; `jumpbag diff` against a checkpoint shows new ones): `defender.exclusion.remove path=<folder>`. Exclusions are where malware likes to hide.

Both need administrator rights, as does reading the list. Tamper Protection or an organization's policy can refuse them.

## Defender real-time protection off for a benchmark

`defender.realtime.pause minutes=<1-240>` turns real-time scanning off and registers a one-off SYSTEM task that turns it back on at that time, or at the next start if the PC was off or asleep. Undo turns it back on now. It's a hazard: say the PC isn't scanning files while it's off, so nothing untrusted should be downloaded or opened. For a build folder that's slow every time, an exclusion is the narrower fix. Tamper Protection blocks it, and the action refuses with the steps: turning Tamper Protection off and on again is the user's step in Windows Security, never JumpBag's. With another antivirus active, Defender is passive and there's nothing to turn off.
