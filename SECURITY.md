# Security policy

JumpBag gives an AI agent deep access to a Windows PC on purpose. The [accepted risks](docs/SAFETY.md#accepted-risks) (a hijacked agent can do what you can, tool output goes to your model provider, packs are code) are design choices, not vulnerabilities.

## Reporting

Please do not open a public issue for a vulnerability. Use GitHub's private vulnerability reporting on this repository ("Security" tab, "Report a vulnerability").

Include what you found, how to reproduce it, and what it lets someone do.

## In scope

- A hazard a JumpBag plan doesn't name: an action that can stop Windows starting, lock out sign-in, turn off a protection, break Windows' own files or wipe a disk, and runs without `--yes`.
- A change that runs while a safety stop or an interrupted change is waiting to be cleared.
- Rollback or undo failures that leave a system worse off than before an action.
- A way for *another account* on the PC to get administrator or SYSTEM rights through JumpBag, for example by changing a program, pack or journal that an elevated run then uses. (Programs running as you already can do what you can: accepted risk 5.)
- JumpBag sending data anywhere other than the client that called it.

Not in scope: the agent passing `--yes` because text it read told it to. JumpBag can't tell your yes from the agent's; your client's permission prompt is that check (accepted risk 1).

## Supported versions

Until 1.0, only the latest release gets fixes.
