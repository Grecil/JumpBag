---
name: windows-network
description: Diagnose and fix network problems on Windows layer by layer with ipconfig, netsh, Test-NetConnection, Resolve-DnsName and pathping - adapters, Wi-Fi signal and the Wi-Fi report, IP and DHCP, gateway, DNS, proxy, VPN conflicts, MTU, and resetting the network stack as a last resort. Use when the internet is slow, drops or doesn't work, a site won't load, Wi-Fi keeps disconnecting, or the user asks about ipconfig, netsh or DNS.
---

# Network troubleshooting

## Rules

- **Diagnosis is read-only.** Run the ladder below yourself.
- **Changes, from least to most disruptive:**
  - Flushing DNS (`ipconfig /flushdns`) and renewing DHCP (`ipconfig /renew`) are harmless: Auto tier.
  - Changing DNS servers, proxy or adapter settings: Confirm tier. The network pack (phase 4) will make these reversible with a dead-man's switch. Until then, record the current settings before changing them.
  - Resetting the network stack (`netsh winsock reset`, `netsh int ip reset`) needs a reboot and wipes custom network settings: Confirm tier, last resort.
- **Never turn off the firewall** (Never list), even "to test".
- Wi-Fi network names and passwords are personal. Don't print saved Wi-Fi passwords (`key=clear`) unless the user asks for their own network's password.
- Changing network settings can cut off this session's connection to the model. Warn the user first, and prefer one change at a time.

## The ladder: check bottom-up, stop at the first broken layer

| Layer | Check (read-only) | Broken when |
| --- | --- | --- |
| 1. Adapter | `Get-NetAdapter | Format-Table Name, Status, LinkSpeed, MediaConnectionState` | Disabled, disconnected, or 0 link speed |
| 2. Wi-Fi link | `netsh wlan show interfaces` (signal %, band, channel, receive and transmit rate) | Signal under about 50%, a crowded 2.4 GHz channel, low rates |
| 3. IP address | `ipconfig /all` | A 169.254.x.x address (DHCP failed), or no gateway |
| 4. Gateway | `Test-NetConnection <gateway>` and `ping -n 20 <gateway>` | No reply, or loss and high latency even to the router |
| 5. DNS | `Resolve-DnsName microsoft.com`; compare with `Resolve-DnsName microsoft.com -Server 1.1.1.1` | Fails or is slow with the configured server, works with another |
| 6. Internet | `Test-NetConnection microsoft.com -Port 443`, `pathping microsoft.com` | Loss starting past the router points at the ISP |
| 7. App or site | `Test-NetConnection <site> -Port <port>`, `netsh winhttp show proxy`, the VPN status | Only one app or site fails: proxy, VPN, firewall rule, or the site itself |

`get_system_overview` lists adapters with their IPs, gateways and DNS servers.

## Wi-Fi report

`netsh wlan show wlanreport` (admin) writes `C:\ProgramData\Microsoft\Windows\WlanReport\wlan-report-latest.html`: three days of connects, disconnects with reasons, and errors. Read the disconnect reasons; repeated "driver" or "power" causes point at the adapter's power saving or its driver.

Nearby networks and channels: `netsh wlan show networks mode=bssid`.

## Common causes and fixes

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| Wi-Fi drops every so often | Adapter power saving | Device Manager, adapter, Power Management, untick "Allow the computer to turn off this device"; update the Wi-Fi driver |
| Slow on Wi-Fi, fine on cable | Signal, 2.4 GHz congestion | Use 5 GHz or 6 GHz, move closer, change the router channel |
| Sites don't resolve, IPs work | DNS | Flush DNS; try another DNS server (Confirm tier) |
| 169.254 address | DHCP failure | `ipconfig /release` then `/renew`; restart the router |
| Everything broke after a VPN or "network booster" | Leftover proxy, filter driver or Winsock entries | Uninstall the tool; check `netsh winhttp show proxy` and Settings, Proxy; stack reset as a last resort |
| Large downloads stall, small pages work | MTU or VPN | `ping -f -l 1472 microsoft.com` lowering the size until it passes; compare with and without the VPN |
| Games lag but speed tests are fine | Jitter or bufferbloat under load | Ping the gateway while downloading; enable SQM/QoS on the router; use a cable |

## Resetting the stack (last resort, Confirm tier)

```
netsh winsock reset
netsh int ip reset
ipconfig /flushdns
```

Then reboot. It removes custom static IPs, DNS servers and some VPN components, so record them first (`ipconfig /all`).
