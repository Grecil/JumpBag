# Network diagnosis and fixes

JumpBag finds out why the network doesn't work, and fixes the common causes. There are four parts:

- **The diagnosis** (`src/JumpBag.Core/Network`) is plain C#. It checks the network from the bottom up and stops at the first broken layer. The model only explains the result and suggests the fix.
- **The tools** are read-only. You can use them through MCP, or as `jumpbag network` commands.
- **The network pack** (`packs/network`) holds the fixes. Each one that can be undone saves the old state. If a change could cut the connection, it has a dead-man's switch.
- **The playbook** (`skill/jumpbag/playbooks/network.md`) tells the agent which tool to use and how to explain the result.

## The layers

| Layer | What JumpBag checks | Broken when |
| --- | --- | --- |
| `adapter` | Adapters, whether they're on and connected, link speed, driver | No adapter is connected to a network |
| `wifi` | Signal, band, channel, standard and link rates (from the Native Wifi API) | Never. A weak signal is a warning |
| `ip` | The IPv4 address and where it came from (DHCP or fixed), the gateway, address conflicts in the event log | The address is 169.254.x.x, or there's no address. Or there's no gateway and nothing on the internet answers |
| `gateway` | Pings to the router, for loss and delay | The router doesn't answer, and nothing past it does either |
| `dns` | Your DNS servers, public ones to compare, and the hosts file. It asks the servers directly, so Windows' cache can't hide a broken one | Your servers don't answer but public ones do, and Windows can't look names up another way. Or the hosts file overrides Windows' connectivity check |
| `internet` | A TCP connection to public addresses, Microsoft's connectivity check, IPv6, and with `--deep` the path MTU | Nothing past the router answers, a sign-in page gets in the way, or a firewall rule blocks web traffic |
| `apps` | Your proxy and its setup script, and whether traffic gets through the proxy. The machine-wide WinHTTP proxy and proxy environment variables. VPN adapters, firewall profiles and block rules | The proxy fails while direct connections work |

When a layer fails, JumpBag skips the layers above it. It also keeps cause and effect apart. If DNS fails only because nothing past the router answers, it marks DNS as skipped and the internet as broken. A router that ignores pings but passes traffic gets a note, not a failure.

Some networks look broken and aren't. JumpBag says what is different about them, and suggests no change:

- A VPN often has no gateway.
- A company network may let only its proxy out. Then browsers work, and programs that don't use the proxy can't connect.
- Some networks block plain DNS while Windows looks names up over HTTPS.

A VPN sets up its own adapter, and a change there can cut it. So JumpBag suggests no fix for a VPN's adapter. It tells you to disconnect the VPN and connect again in its own app.

Each broken layer comes with fixes from the network pack, and the exact command (`jumpbag run network.dns.automatic adapter=Wi-Fi`).

## Tools and commands

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `diagnose_network` | `jumpbag network diagnose [--deep] [--text]` | The state of each layer, the first broken one, suggested fixes and the raw checks. JSON, or readable text with `--text` |
| none | `jumpbag network fix` | Diagnoses, explains and fixes step by step. It asks before each change, and works offline |
| `benchmark_network` | `jumpbag network benchmark [--speed] [--text] [--save N] [--compare N]` | Wi-Fi link and channel width, jitter and loss over 30 pings, route, DNS speed and adapter errors. Optionally speed and bufferbloat. It ranks the bottlenecks and can compare before and after |
| `get_wifi_details` | `jumpbag network wifi [--no-scan] [--days N]` | Your Wi-Fi link, and disconnects with their reasons. The access points on each channel, how busy yours is, and the least crowded 2.4 GHz channel. Whether your network has a faster band, and adapter power saving |
| `get_network_connections` | `jumpbag network connections [--top N]` | Connections and listening ports by process, with the services inside svchost. The busiest remote addresses, and traffic for each adapter |
| none | `jumpbag network capture --consent [--seconds N]` | Packets and drops for each network component, from Packet Monitor |

The tools change nothing, but some of them send traffic:

| When | What is sent, and where |
| --- | --- |
| `diagnose_network`, and the network check in `get_checkup` | Pings to your router. A lookup of `www.msftconnecttest.com`, through Windows, your DNS servers, 1.1.1.1 and 8.8.8.8. A connection to port 443 on 1.1.1.1 and 8.8.8.8, which sends no data. A web request to `www.msftconnecttest.com`, the address Windows itself uses, and one to `ipv6.msftconnecttest.com` if you have IPv6. With `--deep`, pings to 1.1.1.1 |
| `get_checkup` | Also a request to `api.github.com` for the list of JumpBag's releases, to tell you about a newer version. It carries the name JumpBag and nothing about your PC. GitHub sees your IP address, as any website does |
| `benchmark_network` | Everything in the first row. Pings to 1.1.1.1, and to Cloudflare's IPv6 address if you have IPv6. Lookups of five popular names, through your DNS servers, the router, 1.1.1.1, 8.8.8.8 and 9.9.9.9. If you ask for the speed test, a download from and an upload to `speed.cloudflare.com` |

An action that changes the network sends the same kind of traffic, to check that the network still works.

A diagnosis takes about a second when the network works, and up to six seconds when it doesn't.

Windows can't count bytes for each process without tracing, so JumpBag reports traffic for each adapter. To list nearby Wi-Fi networks, Windows needs its location setting on for desktop apps. If it's off, the report says so and still shows your own connection.

### When it works but it's slow

`benchmark_network` measures the network instead of looking for a fault. It runs one step at a time, so that the load of one step doesn't spoil another.

| Step | What it measures |
| --- | --- |
| Wi-Fi | Standard, band, channel, channel width (from the access point's beacon), signal and link rates. Access points on each channel, the least crowded 2.4 GHz channel (1, 6 or 11) and 5 GHz block (36-48 or 149-161) |
| Latency | 30 pings, 200 ms apart, to the router and to 1.1.1.1, and over IPv6. Average, range, loss, and jitter (the average difference between one ping and the next) |
| Route | The first 5 hops to 1.1.1.1, and which of them are on your side. Two home routers in a row mean double NAT |
| DNS | The median lookup time for five popular names, and missed lookups. It tests your servers, the router, Cloudflare, Google and Quad9 |
| Adapter | Error and discard counters |
| Speed (only if you ask) | Download and upload against Cloudflare, about 8 seconds each with 4 connections, with pings the whole time. It reports speed, latency under load and a bufferbloat grade. It can use a few hundred MB |

The bufferbloat grade is how much latency rises under load. Under 5 ms is A+, 30 is A, 60 is B, 200 is C, 400 is D, and anything more is F.

The result lists the bottlenecks, worst first. Each one says who can fix it: you on this PC, your router or your provider.

`--save NAME` keeps a result in `%LOCALAPPDATA%\JumpBag\benchmarks`. `--compare NAME` prints a before and after table. It treats a small difference as no change: less than 10%, or less than 1 ms, 2% loss or 1 Mbps.

Windows doesn't report Wi-Fi noise, so JumpBag can't measure the signal-to-noise ratio. It uses signal strength and link rate instead.

### When the internet is down

Your coding agent runs in the cloud, so it can't help when the internet is down. `jumpbag network fix` can, because it needs no model.

1. It runs the diagnosis and prints one line for each layer, with details for anything broken.
2. It shows the suggested fix and its plan, and then asks. For an Auto-tier fix without hazards, type `y`. For a Confirm-tier fix or a hazard, type `yes`. If there are several fixes, you pick one by number.
3. It runs the fix as it runs any action. It saves the old state, checks the result, and puts the old state back if the network stays broken.
4. It diagnoses again and goes on to the next broken layer, at most three fixes in a row.

It changes nothing without an answer. With nobody at the keyboard, it only reports. `jumpbag network diagnose --text` prints the same report without offering fixes.

You can also connect to a phone's hotspot, or share its connection over USB. Then the agent is online and can diagnose the real adapter.

### Packet capture needs your consent

`jumpbag network capture` runs Windows' Packet Monitor (`pktmon`) while you reproduce the problem. It counts how many packets each network component passed or dropped, and why. It records no packet contents, writes nothing to disk, and stops the monitor afterwards, also when you press Ctrl+C or close the window.

It needs administrator rights, and it won't run without `--consent`. It isn't an MCP tool, because you have to agree first.

## The network pack

| Action | Tier | What it does | Dead-man's switch |
| --- | --- | --- | --- |
| `network.dns.flush` | Auto, no undo | Clears the DNS cache (`ipconfig /flushdns`) | none, because it only clears a cache |
| `network.dns.servers.set` | Auto + undo | Sets an adapter's DNS servers, for example public ones | `dns_answers`, 15 s |
| `network.dns.automatic` | Auto + undo | Removes fixed DNS servers, so the adapter uses the router's | `dns_answers`, 15 s |
| `network.proxy.disable` | Auto + undo | Turns off your proxy and its setup script | `internet_reachable`, 15 s |
| `network.proxy.winhttp-reset` | Confirm + undo | Removes the machine-wide WinHTTP proxy, which Windows Update, the Store and other services use | `internet_reachable`, 20 s |
| `network.ip.automatic` | Confirm + undo | Changes an adapter from a fixed IPv4 address to DHCP | `gateway_reachable`, 30 s |
| `network.adapter.restart` | Confirm, no undo | Turns an adapter off and on, which also asks DHCP again | `gateway_reachable`, 20 s |
| `network.firewall.block-rule.disable` | Confirm + undo | Turns off one local firewall rule that blocks traffic. The firewall stays on | `internet_reachable`, 20 s |

If the check still fails when the time is up, the dead-man's switch reverts the change by itself. It needs no model. The checks take no arguments, so they always test the network as a whole. `dns_answers` asks your DNS servers directly and skips the cache.

JumpBag doesn't reset the network stack (`netsh winsock reset`, `netsh int ip reset`). The skill explains those steps, and you run them.

## Testing

- Unit tests cover every layer with made-up observations. They also cover the DNS packet format, proxy settings, firewall port lists, the hosts file, Wi-Fi channels and the Packet Monitor parser.
- Pack tests run the pack's read-only functions in the engine's own PowerShell session.
- `tests/vm/run-in-sandbox.ps1 -Test network-faults` plants four faults in Windows Sandbox, one at a time. They are DNS servers that don't answer, a fixed 169.254 address, a broken proxy, and a firewall rule that blocks web traffic. It checks that the diagnosis finds each fault, and that its fix makes the network work again. The address fault needs a DHCP server. The test skips it on a network without one, so run it in a VM to cover that fault too.

## Privacy

The Wi-Fi tool returns the names and access point addresses of your network and the ones nearby. The network tools return MAC addresses, and proxy addresses with any user name and password in them. Nothing is masked.
