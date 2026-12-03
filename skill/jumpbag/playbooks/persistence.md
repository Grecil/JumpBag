# Cleaning up where malware hides

When something starts at every sign-in, a program won't open (or opens something else), or a security tool is
blocked, look at the places malware uses to start itself, then put them back with an undoable action.

1. **Look first.** `get_startup_items` lists Run keys, Startup folders and scheduled tasks. `query_registry` reads the
   rest:
   - `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon`: `Shell` should be `explorer.exe` and `Userinit`
     `C:\Windows\system32\userinit.exe,` with nothing after it; `HKCU\...\Winlogon` shouldn't have a `Shell`.
   - `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\<program>.exe`: a `Debugger`
     there runs something else instead. Watch the accessibility programs (`sethc.exe`, `utilman.exe`, `osk.exe`,
     `narrator.exe`, `magnify.exe`): a debugger on them is a backdoor at the sign-in screen.
   - `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows`: `AppInit_DLLs` should be empty.
   - Defender exclusions (`get_security_status`): malware adds its own folder.
2. **Put them back**, after the user agrees (each is a hazard, so `--yes`):
   - `persistence.winlogon.reset`: Windows' own shell and userinit, no per-user shell.
   - `persistence.ifeo-debugger.remove exe=<program>.exe`: one hijacked program.
   - `persistence.appinit.clear`: no DLLs loaded into every program.
   - `defender.exclusion.remove path=<folder>`: an exclusion the user didn't add.
   Each refuses when there's nothing to clean, and undo puts back exactly what it removed.
3. **Then scan.** Removing the entry doesn't remove the files it pointed at: run a Microsoft Defender full or offline
   scan, and say what the entries pointed at so the user can check those files.

A custom shell or a developer's debugger can be there on purpose: show the user what's there before removing it.
