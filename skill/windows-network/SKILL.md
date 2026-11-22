---
name: windows-network
description: Diagnose and fix network problems on Windows - no internet, sites that won't load, slow or dropping Wi-Fi, DNS, a 169.254 address, a broken proxy, VPN conflicts, firewall rules blocking traffic, and what is using the network. Checks the network layer by layer with the diagnose_network tool, then fixes the cause with reversible network-pack actions that revert on their own if the network stops working. Use when the internet is slow, drops or doesn't work, a site or app can't connect, Wi-Fi keeps disconnecting, or the user asks about ipconfig, netsh, DNS, proxy or what is using their bandwidth.
---

# Network troubleshooting

## Rules

- **Diagnose before changing anything.** Call `diagnose_network` first. It checks the layers bottom-up, stops at the first broken one, and suggests the fix. Don't guess from symptoms when the tool can tell.
- **Fix through the network pack, one change at a time**, then diagnose again. Never use raw `netsh`, `Set-DnsClientServerAddress` or registry edits for what the pack covers: pack actions save the current setting for undo, verify the result, and revert on their own (dead-man's switch) if the network stays broken.
- **Tiers:**
  - `network.dns.flush` is Auto: harmless.
  - `network.dns.servers.set`, `network.dns.automatic` and `network.proxy.disable` are Auto + undo. Still say what you're about to change before running them.
  - `network.ip.automatic`, `network.adapter.restart` and `network.firewall.block-rule.disable` are Confirm: show `agent plan <action> ...`, get the user's approval, then run with `--yes`.
- **Warn first:** a network change can drop this session's connection to the model for a few seconds. If the network stays broken, the dead-man's switch puts the old setting back by itself, without the model.
- **Prepare the user for being offline.** You run in the cloud, so you can't help once the internet is down. Before any Confirm-tier network change, and whenever the user mentions flaky internet, tell them the two ways to fix it without you (see "When the internet is down" below).
- **Never turn off the firewall** (Never list), even "to test". Turning off one block rule is as far as it goes.
- **Packet capture only with consent.** Ask the user first, then run `agent network capture --seconds 30 --consent` from an administrator terminal while they reproduce the problem. It counts packets and drops per component and keeps no packet contents.
- **Privacy:** Wi-Fi network names and MAC addresses are never collected. Don't print saved Wi-Fi passwords (`key=clear`) unless the user asks for their own network's password.

## When the internet is down

The model can't be reached then, but the tools are local. Tell the user, in plain words:

1. **`agent network fix`** in a terminal (as administrator for most fixes). It works offline: it checks each layer, explains what's wrong, shows the fix, and asks before changing anything. Confirm-tier fixes need "yes" typed out. Every change can be undone with `agent undo <id>`, also offline.
2. **A phone hotspot** (or tethering over USB) gets this session back online. The diagnosis then looks at the real adapter: run `diagnose_network` and read the adapter that isn't the hotspot. Fixes are made to that adapter by name.

Changes made through this skill already protect the user: if one breaks the connection, the dead-man's switch reverts it within half a minute with no model involved, and the command reports why.

## Tools

| Question | Tool | Command line |
| --- | --- | --- |
| The internet is down and the agent can't be reached | none | `agent network fix` |
| Why doesn't the internet (or a site) work? Why is it slow? | `diagnose_network` (`deep: true` adds MTU and a longer router test) | `agent network diagnose [--deep]` |
| Why is Wi-Fi slow or dropping? Which channel? | `get_wifi_details` | `agent network wifi` |
| What is using the network? What listens for connections? | `get_network_connections` | `agent network connections` |
| Where are packets dropped? (with consent) | none | `agent network capture --consent` |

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

Warnings worth explaining even when nothing is broken: weak Wi-Fi signal, packet loss to the router, a slow or dead secondary DNS server, broken IPv6, a low MTU, a machine-wide WinHTTP proxy, a firewall profile turned off.

After a fix, run `diagnose_network` again and confirm the layer is `ok`. To undo: `agent journal` lists changes, `agent undo <id>` reverts one.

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
