# Explain my PC

Goal: a short, accurate portrait of the machine and anything that needs attention.

1. Call `get_system_overview`. Then call `get_hardware_health`, `get_crash_history` with `days=30`, and `get_security_status`.
2. Describe the machine in a few lines:
   - Model and maker, Windows edition, version and build. Age: the BIOS date and Windows install date are good hints.
   - CPU: name, cores and threads, and what class of machine it makes (thin-and-light, gaming laptop, workstation).
   - RAM: total, speed, and modules in use versus slots (`slotsUsed` / `slotsTotal`). One free slot means an easy upgrade. Two equal modules means it already runs dual-channel.
   - GPU: name, VRAM, driver version and driver date. Flag a driver older than about 6 months on a gaming or CUDA machine.
   - Storage: SSD or HDD, bus (NVMe is fastest), disk health, and free space per volume.
   - Battery, on laptops: wear from `get_hardware_health`.
3. Then list what needs attention, most important first. Typical thresholds:
   - A volume under 15% free (under 10% hurts performance and updates).
   - Disk health other than "healthy".
   - Battery wear over 20% (noticeable) or over 40% (consider replacing).
   - Stability index under 7, or any blue screens.
   - Many unexpected shutdowns (more than 2 in 30 days).
   - Security problems from the [security playbook](security.md).
4. End with one or two concrete next steps, and offer to look deeper at whichever finding matters most.

Keep it to about 15 lines. People want the gist, not an inventory.
