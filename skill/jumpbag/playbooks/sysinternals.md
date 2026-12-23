<!-- Use for: Use Microsoft's Sysinternals tools to see deeper than Task Manager - Autoruns (everything that starts automatically), Process Explorer (what a process really is), Process Monitor (what a program does to files and the registry), Handle (what is locking a file), TCPView (network connections), Sigcheck (signatures and VirusTotal) and RAMMap. Use when something unexplained starts, runs, locks a file, uses the network, or looks suspicious, or when the user asks about a Sysinternals tool. -->

# Sysinternals

## Rules

- Install only from Microsoft: `winget install --id Microsoft.Sysinternals.Suite --exact` (an app install, Confirm tier), or download from `learn.microsoft.com/sysinternals`. Never from other sites.
- Each tool shows a license prompt on first run. `-accepteula` accepts it on the user's behalf; use it only after telling them.
- Use the tools **read-only.** Changes they offer (deleting Autoruns entries, killing processes, closing handles) are risky: deleting an autorun entry can't be undone, and force-closing a handle can corrupt the program's data.
  - To turn off a startup entry, use the startup pack (reversible), or untick it in Autoruns, which keeps it. Never delete.
  - Prefer closing the program properly over killing it or closing its handles.
- Most tools need administrator rights to see everything.

## Which tool for which question

| Question | Tool | How |
| --- | --- | --- |
| What starts with Windows, all of it? | Autoruns / `autorunsc` | `autorunsc -a * -c -h -s -m -accepteula > "$env:USERPROFILE\Desktop\autoruns.csv"` lists every autostart place as CSV, with hashes and signatures, hiding Microsoft entries (`-m`) |
| Is this process legitimate? | Process Explorer | Check the Company and Verified Signer columns (Options, Verify Image Signatures); the VirusTotal column (Options, Check VirusTotal) uploads hashes only |
| What is a program doing? | Process Monitor | Set a filter first (Process Name is X), capture briefly, then stop. Unfiltered captures are huge |
| What is locking this file? | `get_file_locks` first, then Handle | `get_file_locks` needs no download. For a folder that stays locked with no program listed: `handle.exe -accepteula "<part of the path>"` (admin) also shows programs that work inside it |
| What is connecting to the network? | TCPView | Shows each connection with its process; `tcpvcon -a -c` for CSV |
| Is this file signed, or known bad? | Sigcheck | `sigcheck -accepteula -a -h "<file>"`; with `-v` it checks hashes on VirusTotal (sends hashes, not files) |
| Where did my RAM go? | RAMMap | The Use Counts tab shows standby, modified and driver memory that Task Manager hides |
| Live process tree from the CLI | PsList | `pslist -t` |

## Reading Autoruns

Focus on entries that are unsigned or from an unknown publisher, in unusual places (Winlogon, Image Hijacks, AppInit, Services, Scheduled Tasks), or pointing at files in Temp, Downloads or AppData\Roaming. Highlighted rows ("File not found") are leftovers from uninstalled software; they are harmless but can be unticked.

A suspicious entry is a reason to scan with Microsoft Defender (full scan or offline scan), not to delete things by hand.
