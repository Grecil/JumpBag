# Slow PC: memory and CPU

Goal: find what is using memory and CPU, and whether the machine simply needs more RAM.

1. Call `get_memory_usage`. Call `get_system_overview` too if you need RAM size, disk type or free space.
2. Read the memory pressure:
   - `usedPercent` over about 85% while the PC feels slow means memory pressure.
   - `committedBytes` close to `commitLimitBytes` means Windows is relying heavily on the pagefile. That is slow, especially on an HDD.
3. Name the top memory users (`topByMemory`). They are grouped by name, so "chrome" is all Chrome processes. Common patterns:
   - Browsers with many tabs: suggest closing tabs or enabling the browser's memory saver.
   - `vmmem` / `vmmemWSL`: WSL or other virtual machines. A memory limit in `.wslconfig` caps it (WSL pack, phase 6). `wsl --shutdown` frees it right away.
   - Electron apps (Discord, Teams, VS Code, Slack) use 300 MB to 1 GB each.
   - `Memory Compression` is Windows compressing memory under pressure. It is a symptom, not the cause.
4. Name the top CPU users (`topByCpu`). It's a one-second sample, so say "right now". If nothing is busy, the slowness probably isn't CPU.
5. Check other causes from the overview: a nearly full system drive (under 10% free), an HDD as the system disk, or 8 GB of RAM or less for modern use.
6. Recommend, in order: close or limit the top consumers, remove unneeded startup items (see [slow boot](slow-boot.md)), then hardware. If `slotsUsed` is less than `slotsTotal`, adding a RAM module is an easy upgrade; otherwise modules must be swapped.
