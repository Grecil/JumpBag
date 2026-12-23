# Broken-PC scenarios

Round trips test that undo works. Scenarios test that the diagnosis works. Each one plants a real fault in a throwaway Windows. Then it checks that the right tool names the cause, and the action that fixes it.

## The scenario file

The scenarios are in `tests/scenarios/scenarios.yaml`. Each one has these fields:

| Field | What it is |
| --- | --- |
| `question` | What a person would ask, in their words |
| `plant` | PowerShell that creates the fault. It runs as an administrator |
| `cleanup` | PowerShell that removes the fault, so the next scenario starts clean |
| `check` | The `jumpbag` command whose JSON should explain the fault. The MCP tool returns the same data |
| `expect.finding` | A regular expression that one of the `problems` or `findings` must match |
| `expect.action` | The action id, or the start of one, that the finding or a network fix must name. Leave it out when no action applies and the explanation is the answer |

## Running them

The command is `jumpbag scenario run <file> [--only <id>] [--out <file>]`. It changes Windows for real, so it runs only on a disposable virtual machine. It uses the same check as the round trips. In Windows Sandbox:

```powershell
./tests/sandbox/Invoke-RoundTrips.ps1 -Scenarios -DisableAppControlInSandbox
```

A scenario passes only when a finding matches and names the fix. If the tool finds the cause but not the fix, the scenario fails. In that case the model would have to make up a fix, and finding those gaps is the point.

A unit test checks the file itself. Every scenario needs a plant, a cleanup and a valid pattern, and every expected action must exist in the packs.

## Through the checkup

With `--checkup` (`Invoke-RoundTrips.ps1 -Scenarios -Checkup`), each fault is checked against `jumpbag checkup` instead of the area's own tool. A first checkup runs on the clean PC. The expected finding is then ranked among the findings that the clean PC didn't have.

`dead-dns-servers` fails here in Windows Sandbox. There, Windows asks the DNS servers for the Sandbox's own name before it answers each WMI query, and waits 8 seconds for each one. The checkup then runs out of time. A normal PC knows its own name.

## Adding a scenario

Pick a fault that people really have, and that you can plant and remove without a restart. Write down what a good answer must contain, not what the tool says today. If the scenario fails, you found something to fix.
