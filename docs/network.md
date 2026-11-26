# Network diagnosis and fixes (phase 4)

Phase 4 finds out why the network doesn't work, and fixes the common causes as reversible transactions. It has four parts:

- **The diagnosis ladder** in `src/JumpBag.Core/Network`: plain C# that checks the network bottom-up and stops at the first broken layer. The model only explains the result and proposes the fix.
- **Read-only MCP tools** and `jumpbag network` commands that expose it.
- **The network pack** (`packs/network`): the fixes, each with its previous state saved for undo and, where a change could cut the connection, a dead-man's switch.
- **The network playbook** (`skill/jumpbag/playbooks/network.md`): when to use which tool, how to explain the results, and the rules for changing anything.

## The ladder

| Layer | What is checked | Broken when |
| --- | --- | --- |
| `adapter` | Adapters, enabled and connected, link speed, driver | No adapter is connected to a network |
| `wifi` | Signal, band, channel, standard, link rates (Native Wifi API) | Never broken; weak signal is a warning |
| `ip` | IPv4 address and source (DHCP or fixed), gateway, address conflicts in the event log | A 169.254.x.x address, no address, or no gateway |
| `gateway` | Pings to the router: loss and latency | The router doesn't answer and nothing past it does either |
| `dns` | The DNS servers in use, asked directly so Windows' cache can't hide a broken one; public resolvers for comparison; the hosts file | The servers in use don't answer while public ones do, or the hosts file overrides the connectivity check |
| `internet` | A TCP connection to public addresses, Microsoft's connectivity check (direct), IPv6, and with `--deep` the path MTU | Nothing past the router answers, a sign-in portal intercepts, or a firewall rule blocks web traffic |
| `apps` | This user's proxy and setup script (tested through the proxy too), the machine-wide WinHTTP proxy, proxy environment variables, VPN adapters, firewall profiles and block rules | The proxy fails while direct connections work |

When a layer fails, the layers above it are skipped, except that cause and effect are kept apart: if DNS fails only because nothing past the router answers, DNS is "skipped" and the internet layer is the broken one. A router that ignores pings while traffic passes is a note, not a failure.

Each failed layer carries suggested fixes as network-pack actions, with the exact command (`jumpbag run network.dns.automatic adapter=Wi-Fi`).

## Tools and commands

| MCP tool | Command | What it reports |
| --- | --- | --- |
| `diagnose_network` | `jumpbag network diagnose [--deep] [--text]` | The ladder: each layer's status and findings, the first broken layer, suggested fixes, and the raw checks (as JSON, or readable text with `--text`) |
| none | `jumpbag network fix` | Diagnose, explain and fix step by step, asking before each change; works offline |
| `benchmark_network` | `jumpbag network benchmark [--speed] [--text] [--save N] [--compare N]` | Wi-Fi link and channel width, jitter and loss over 30 pings, route, DNS timing, adapter errors, optional speed and bufferbloat; ranked bottlenecks; before/after |
| `get_wifi_details` | `jumpbag network wifi [--no-scan] [--days N]` | The Wi-Fi link, access points per channel, congestion on yours, the least crowded 2.4 GHz channel, whether a faster band of your network is available, adapter power saving, and disconnects with their reasons |
| `get_network_connections` | `jumpbag network connections [--top N]` | Connections and listening ports grouped by process (with the services inside svchost), busiest remote addresses, and traffic per adapter |
| none | `jumpbag network capture --consent [--seconds N]` | Packets and drops per network component, from Packet Monitor |

The tools send test traffic (pings, DNS queries, one HTTP request to `www.msftconnecttest.com`, the address Windows itself uses) and change nothing. A diagnosis takes about a second when the network works and up to six seconds when it doesn't.

Windows doesn't count bytes per process without tracing, so traffic is reported per adapter. Nearby Wi-Fi networks need Windows' location setting for desktop apps; without it the report says so and still shows your own connection.

### When it works but is slow: the benchmark

`benchmark_network` and `jumpbag network benchmark` measure instead of diagnose, one step at a time so idle latency isn't measured under load:

| Step | Measures |
| --- | --- |
| Wi-Fi | Standard, band, channel, channel width (read from the access point's beacon), signal, link rates; access points per channel, the least crowded 2.4 GHz channel (1, 6, 11) and 5 GHz block (36-48 or 149-161) |
| Latency | 30 pings, 200 ms apart, to the router and to 1.1.1.1 (and over IPv6): average, range, jitter (mean difference between consecutive pings), loss |
| Route | The first 5 hops to 1.1.1.1, marking which are on your side; two home-network routers in a row is double NAT |
| DNS | Median lookup time over five popular names for the servers in use, the router, Cloudflare, Google and Quad9, and missed lookups |
| Adapter | Error and discard counters |
| Speed (opt-in) | Download and upload against Cloudflare for about 8 seconds each with 4 connections, pinging throughout: speed, latency under load, and the bufferbloat grade (latency rise: under 5 ms A+, 30 A, 60 B, 200 C, 400 D, else F). Uses up to a few hundred MB |

The result ends with bottlenecks ranked by impact, each saying whether this PC, the router or the provider can fix it, and how. `--save NAME` keeps a result in `%LOCALAPPDATA%\JumpBag\benchmarks`, and `--compare NAME` prints a before/after table in which changes within run-to-run noise (10%, or 1 ms, 2% or 1 Mbps) count as the same.

Windows doesn't report Wi-Fi noise, so signal-to-noise ratio can't be measured; signal strength and link rate stand in for it.

### When the internet is down: `jumpbag network fix`

The coding agent runs in the cloud, so it can't help once the internet is down, which is exactly when network help is needed. `jumpbag network fix` covers that case without a model:

1. It runs the diagnosis and prints one line per layer, with the findings for anything broken.
2. It shows the suggested fix and its plan (what is saved, changed and checked), then asks. Auto-tier fixes take `y`; Confirm-tier fixes need `yes` typed out. With several fixes, the person picks one by number.
3. It runs the fix through the same engine: state saved for undo, verified, and reverted by the dead-man's switch if the network stays broken.
4. It diagnoses again, and repeats for the next broken layer, at most three fixes in a row.

Nothing changes without an answer, so with no one at the keyboard (input closed) it only reports. `jumpbag network diagnose --text` prints the same readable report without offering fixes.

The other way back is a phone hotspot or USB tethering, which gets the agent online so it can diagnose the real adapter.

### Packet capture needs consent

`jumpbag network capture` runs Packet Monitor (`pktmon`) in counters-only mode while the user reproduces the problem: it records how many packets each network component passed or dropped, and why. No packet contents are recorded, nothing is written to disk, and the monitor is always stopped afterwards. It is not an MCP tool: the user must agree first, and the command refuses to run without `--consent`. It needs administrator rights.

## The network pack

| Action | Tier | What it does | Dead-man's switch |
| --- | --- | --- | --- |
| `network.dns.flush` | Auto | Clears the DNS cache (`ipconfig /flushdns`) | none (it only clears a cache) |
| `network.dns.servers.set` | Auto + undo | Sets an adapter's DNS servers, for example public ones | `dns_answers`, 15 s |
| `network.dns.automatic` | Auto + undo | Removes fixed DNS servers, so the router's are used | `dns_answers`, 15 s |
| `network.proxy.disable` | Auto + undo | Turns off this user's proxy and setup script | `internet_reachable`, 15 s |
| `network.ip.automatic` | Confirm | Switches an adapter from a fixed IPv4 address to DHCP | `gateway_reachable`, 30 s |
| `network.adapter.restart` | Confirm | Turns an adapter off and on, which also retries DHCP | `gateway_reachable`, 20 s |
| `network.firewall.block-rule.disable` | Confirm | Turns off one local firewall block rule; the firewall stays on | `internet_reachable`, 20 s |

The dead-man's switch reverts a change on its own, without the model, if its check still fails after the window. Its checks take no arguments, so they always test the network as a whole; `dns_answers` asks the DNS servers in use directly, bypassing the cache.

Not automated yet: resetting the network stack (`netsh winsock reset`, `netsh int ip reset`) and the machine-wide WinHTTP proxy (`netsh winhttp reset proxy`). The skill explains them as Confirm-tier steps the user runs.

## Testing

- Unit tests cover the DNS packet format, proxy settings parsing, firewall port lists, the hosts file, Wi-Fi channel math and findings, the Packet Monitor parser, and every rung of the ladder with planted observations.
- Pack tests run the network pack's read-only functions inside the engine's ConstrainedLanguage session, and check that pack scripts stay constrained after Windows' network modules load.
- `tests/vm/run-in-sandbox.ps1 -Test network-faults` plants four faults in Windows Sandbox, one at a time (DNS servers that don't answer, a fixed 169.254 address, a proxy that doesn't work, a firewall rule blocking web traffic), and checks that the diagnosis finds each one and that its suggested fix, run through the engine, makes the network work again.

## Privacy

Wi-Fi network names and hardware (MAC) addresses are never collected: nearby networks are counted per channel, and "your network on another band" is worked out in memory. Proxy addresses have any user name and password masked. As with the other tools, user and computer names in the output are masked.
