# Slow PC: memory and CPU

Goal: find what is using memory and CPU, and whether the machine simply needs more RAM.

1. Call `get_memory_usage`. Call `get_system_overview` too if you need RAM size, disk type or free space.
2. Read the memory pressure:
   - `usedPercent` over about 85% while the PC feels slow means memory pressure.
   - `committedBytes` close to `commitLimitBytes` means Windows is relying heavily on the pagefile. That is slow, especially on an HDD.
3. Name the top memory users (`topByMemory`). They are grouped by name, so "chrome" is all Chrome processes. Common patterns:
   - Browsers with many tabs: suggest closing tabs or enabling the browser's memory saver.
   - `vmmem` / `vmmemWSL`: WSL or other virtual machines. A memory limit in `.wslconfig` caps it (`wsl.config.set key=memory value=8GB`). `wsl --shutdown` frees it right away.
   - Electron apps (Discord, Teams, VS Code, Slack) use 300 MB to 1 GB each.
   - `Memory Compression` is Windows compressing memory under pressure. It is a symptom, not the cause.
4. Name the top CPU users (`topByCpu`). It's a one-second sample, so say "right now". If nothing is busy, the slowness probably isn't CPU.
5. Check other causes from the overview: a nearly full system drive (under 10% free), an HDD as the system disk, or 8 GB of RAM or less for modern use.
6. Recommend, in order: close or limit the top consumers, remove unneeded startup items (see [slow boot](slow-boot.md)), then hardware. If `slotsUsed` is less than `slotsTotal`, adding a RAM module is an easy upgrade; otherwise modules must be swapped.

## Slower and slower until a restart: kernel memory

When the PC gets slower the longer it's on, memory looks full while Task Manager's processes add up to far less, or programs fail with error 1450 ("insufficient system resources"), the memory may be in the kernel, where no process shows it.

1. `get_kernel_memory`. Nonpaged pool over about a gigabyte (or 10% of RAM) is high; `topTags` names what holds it and, where known, the driver (`owner`).
2. **One look can't prove a leak.** Call it with `remember: true` (it saves pool sizes only, in JumpBag's own folder), tell the user to keep using the PC normally without restarting, and call again hours later: `growth` lists tags that grew. Growth between two samples isn't proof: the kernel also uses more as more programs run. A tag that grows in every sample, while the PC does the same work, is a leak. The driver behind it is what to update, roll back (drivers playbook) or remove. A restart only buys time.
3. **Trace sessions near the limit** (error 1450 when starting tools that trace; tag `EtwB`): vendor utilities each start their own. Removing the ones the user doesn't use frees them.
4. **A process holding tens of thousands of handles** grows the kernel's memory through its handles (tags `Toke`, `File`, `Even`): restart that program, then update it.

For a tag with no known owner, the tool searches the driver files for it; `owner: "found in x.sys"` names the candidate file. Several candidates means it's ambiguous: say so.
