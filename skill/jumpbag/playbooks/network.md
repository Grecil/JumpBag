<!-- Use for: Diagnose and fix network problems on Windows - no internet, sites that won't load, slow or dropping Wi-Fi, DNS, a 169.254 address, a broken proxy, VPN conflicts, firewall rules blocking traffic, and what is using the network. Checks the network layer by layer with the diagnose_network tool, then fixes the cause with reversible network-pack actions that revert on their own if the network stops working. Use when the internet is slow, drops or doesn't work, a site or app can't connect, Wi-Fi keeps disconnecting, or the user asks about ipconfig, netsh, DNS, proxy or what is using their bandwidth. -->

# Network troubleshooting

## Rules

- **Diagnose before changing anything.** Call `diagnose_network` first. It checks the layers bottom-up, stops at the first broken one, and suggests the fix. Don't guess from symptoms when the tool can tell.
- **Fix through the network pack, one change at a time**, then diagnose again. Never use raw `netsh`, `Set-DnsClientServerAddress` or registry edits for what the pack covers: pack actions save the current setting for undo, verify the result, and revert on their own (dead-man's switch) if the network stays broken.
- **Tiers:**
  - `network.dns.flush` is Auto: harmless.
  - `network.dns.servers.set`, `network.dns.automatic` and `network.proxy.disable` are Auto + undo. Still say what you're about to change before running them.
  - `network.ip.automatic`, `network.adapter.restart`, `network.firewall.block-rule.disable` and `network.proxy.winhttp-reset` (a stale machine-wide proxy breaking Windows Update and the Store; ask first whether an employer set it) are Confirm: show `jumpbag plan <action> ...`, get the user's approval, then run with `--yes`.
- **Warn first:** a network change can drop this session's connection to the model for a few seconds. If the network stays broken, the dead-man's switch puts the old setting back by itself, without the model.
- **Prepare the user for being offline.** You run in the cloud, so you can't help once the internet is down. Before any Confirm-tier network change, and whenever the user mentions flaky internet, tell them the two ways to fix it without you (see "When the internet is down" below).
- **Turning off the firewall is a hazard**, not a fix. Prefer turning off the one block rule; if the user wants the whole firewall off to test, say what's exposed, and turn it back on right after.
- **Packet capture:** ask first, then run `jumpbag network capture --seconds 30 --consent` from an administrator terminal while they reproduce the problem (packet and drop counts per component). For full packets, `pktmon start --capture --pkt-size 0` and `pktmon etl2pcap` from your shell.
- **Wi-Fi names, access point addresses and MAC addresses come back from the tools.** Saved Wi-Fi passwords (`netsh wlan show profile name=<name> key=clear`) are there too when the user asks.

## When the internet is down

The model can't be reached then, but the tools are local. Tell the user, in plain words:

1. **`jumpbag network fix`** in a terminal, an elevated one for fixes that need administrator rights. It works offline: it checks each layer, explains what's wrong, shows the fix, and asks before changing anything. Confirm-tier fixes need "yes" typed out. Every change can be undone with `jumpbag undo <id>`, also offline.
2. **A phone hotspot** (or tethering over USB) gets this session back online. The diagnosis then looks at the real adapter: run `diagnose_network` and read the adapter that isn't the hotspot. Fixes are made to that adapter by name.

Changes made through this skill already protect the user: if one breaks the connection, the dead-man's switch reverts it within half a minute with no model involved, and the command reports why.

## Tools

| Question | Tool | Command line |
| --- | --- | --- |
| The internet is down and the agent can't be reached | none | `jumpbag network fix` |
| Why doesn't the internet (or a site) work? | `diagnose_network` (`deep: true` adds MTU and a longer router test) | `jumpbag network diagnose [--deep]` |
| It works but is slow, laggy or unstable; how good is it? | `benchmark_network` (`speed_test: true` with consent) | `jumpbag network benchmark [--speed] [--save N] [--compare N]` |
| Why is Wi-Fi slow or dropping? Which channel? | `get_wifi_details` | `jumpbag network wifi` |
| What is using the network? What listens for connections? | `get_network_connections` | `jumpbag network connections` |
| Where are packets dropped? (with consent) | none | `jumpbag network capture --consent` |

## Slow or unstable, but working: benchmark

When the network works but feels slow, laggy or unstable, `diagnose_network` finds nothing broken. Use `benchmark_network` instead. It measures step by step, never in parallel, so idle latency isn't polluted by load: the Wi-Fi link (band, channel, channel width, signal, link rate) and channel congestion; 30 pings each to the router and to 1.1.1.1 with jitter and loss; a 5-hop route; DNS times for the servers in use, the router, Cloudflare, Google and Quad9; and adapter error counters. It returns bottlenecks ranked by impact, each marked as fixable on this PC, on the router, or by the provider.

- **Speed test:** `speed_test: true` adds download and upload speed and latency under load (bufferbloat, graded A+ to F), the usual cause of "speed tests are fine but calls and games lag". It uses up to a few hundred MB, so ask first.
- **Report:** a short baseline with the exact numbers, then the ranked bottlenecks. Skip placebo tweaks (TCP auto-tuning, "network throttling" registry values, QoS reservations): none of them fix a measured bottleneck.
- **Fixes on this PC** go through the network pack, for example the DNS order the benchmark suggests (`network.dns.servers.set`).
- **Router fixes:** ask for the router model, or a screenshot or paste of its wireless settings page, before giving click-by-click steps. The usual ones, only where a measurement supports them:
  - 5 GHz channel width 80 MHz (160 MHz only with few neighbours); 6 GHz 160 MHz.
  - The least crowded channels from the scan: 2.4 GHz only 1, 6 or 11; 5 GHz the quieter of the 36-48 and 149-161 blocks.
  - Wi-Fi 6 features (OFDMA, WMM) on; band steering or "Smart Connect" off if the PC keeps landing on 2.4 GHz or roaming drops.
  - SQM or Smart Queue for bufferbloat, at about 90% of measured speeds.
  - Unused guest networks off; for double NAT, the provider's modem-router in bridge mode or your router in access-point mode.
  - For loss past the router: the modem's signal page (power levels, SNR, uncorrectable errors), then the provider.
- **Before and after:** from the command line, `jumpbag network benchmark --speed --save before`, change the settings, then `jumpbag network benchmark --speed --compare before` prints a before/after table that ignores run-to-run noise. Through the tool, run it again with the same options and compare the two results in a table.

## Reading a diagnosis

`firstBrokenLayer` is the layer to fix; `layers` has each layer's status (`ok`, `warning`, `failed`, `skipped`) and findings in plain words; `fixes` holds the suggested actions with their exact `command`. Explain the finding in one or two sentences, then propose the fix.

| Broken layer | Usual cause | Fix |
| --- | --- | --- |
| `adapter` | Wi-Fi off or not connected, cable unplugged, adapter disabled, driver missing | The user reconnects; check Device Manager for a missing driver |
| `ip`, 169.254 address with DHCP | The router didn't answer DHCP | `network.adapter.restart`; restart the router |
| `ip`, fixed address | A wrong or leftover fixed IP | `network.ip.automatic` (Confirm: fixed IPs are often deliberate) |
| `gateway` | Router down, weak Wi-Fi, bad cable | Restart the router; `network.adapter.restart` |
| `dns`, fixed servers | Leftover DNS servers from a tool or VPN | `network.dns.automatic` |
| `dns`, router's servers | The router's DNS is broken | `network.dns.servers.set servers=1.1.1.1,8.8.8.8` (or 9.9.9.9) |
| `dns`, hosts file | A script blocked Microsoft's connectivity check | The user removes those lines (as administrator) |
| `internet`, nothing answers | Modem, router uplink or provider outage | Restart modem and router; check the provider's status page |
| `internet`, sign-in portal | Hotel, airport or guest Wi-Fi | Open a browser and sign in |
| `internet`, firewall rule | A block rule for all programs | `network.firewall.block-rule.disable rule=<id>` (Confirm) |
| `apps`, proxy | A leftover proxy (VPN, ad blocker, malware) | `network.proxy.disable` |
| `apps`, machine-wide proxy | A stale WinHTTP proxy (VPN, old corporate setup) breaking updates | `network.proxy.winhttp-reset` |
| any layer, the adapter is a VPN | The diagnosis suggests no change to a VPN's adapter, because that can cut a VPN that works | Disconnect it in its own app, and diagnose again. If the network works then, connect the VPN again |
| `apps`, two VPNs | Both claim all traffic (`routes`); connections drop or go the wrong way | Use one VPN at a time |
| `apps`, VPN covers the local network | Printer, NAS or router page unreachable while the VPN is on (`routes.overlaps`) | The VPN's split-tunnel setting excluding the local network, or another home network range on the router |
| `apps`, Wi-Fi over Ethernet | A hand-set interface metric | Automatic metric in both adapters' IPv4 advanced settings (the user's step) |
| `dns`, DNS over HTTPS only | Encrypted-only DNS blocked by a sign-in page or filter (`dnsOverHttps`) | Settings, adapter, DNS server assignment: "encrypted preferred" or off |
| `apps`, reserved ports | Hyper-V, WSL or Docker reserved a dev port (error 10013 on listen) | `net stop winnat` then `net start winnat` as administrator (the user's step); dev playbook |

Warnings worth explaining even when nothing is broken: weak Wi-Fi signal, packet loss to the router, a slow or dead secondary DNS server, broken IPv6, a low MTU, a machine-wide WinHTTP proxy, a firewall profile turned off.

After a fix, run `diagnose_network` again and confirm the layer is `ok`. To undo: `jumpbag journal` lists changes, `jumpbag undo <id>` reverts one.

## Wi-Fi

`get_wifi_details` gives signal, band and channel, link rates, how many access points compete on the channel (2.4 GHz channels overlap unless five apart), the least crowded of channels 1, 6 and 11, whether the same network is available on a faster band, adapter power saving, and disconnects with their reasons over the last days.

| Finding | Advice |
| --- | --- |
| Weak signal | Move closer, remove obstacles, use a cable or a mesh point |
| Crowded 2.4 GHz channel, or a faster band available | Connect to the 5 or 6 GHz network; change the router's channel |
| Disconnects "by the driver", power saving on | Update the Wi-Fi driver from the PC or adapter maker; Device Manager, the adapter, Power Management, untick "Allow the computer to turn off this device" |

Wi-Fi settings themselves aren't automated yet. For a longer history, `netsh wlan show wlanreport` (admin) writes `C:\ProgramData\Microsoft\Windows\WlanReport\wlan-report-latest.html`.

## Symptoms the ladder can't see

| Symptom | Likely cause | What to do |
| --- | --- | --- |
| Large downloads stall, small pages work | MTU or VPN | `diagnose_network` with `deep: true`; compare with the VPN off |
| Games lag but speed tests are fine | Jitter or bufferbloat under load | Ping the router while downloading; enable SQM/QoS on the router; use a cable |
| One app can't connect, others can | That app's firewall rule, proxy setting or the service itself | `Test-NetConnection <host> -Port <port>`; the diagnosis lists block rules for specific programs |
| Everything broke after a VPN or "network booster" | Leftover proxy, filter driver or Winsock entries | Uninstall the tool, diagnose again; stack reset as a last resort |

## Manual steps (not automated yet, Confirm tier)

- **Machine-wide WinHTTP proxy** (used by Windows Update and services): `netsh winhttp show proxy`; remove a stale one with `netsh winhttp reset proxy` as administrator.
- **Resetting the network stack** (last resort): `netsh winsock reset`, then `netsh int ip reset`, then reboot. It removes fixed IPs, DNS servers and some VPN components, so save `ipconfig /all` first.
