# Security policy

JumpBag gives an AI agent deep access to a Windows PC on purpose. Some risks come with that. A hijacked agent can do what you can, your model provider sees what the tools read, and packs are code. These are [accepted risks](docs/SAFETY.md#accepted-risks), not vulnerabilities.

## Reporting

Please don't open a public issue for a vulnerability. Use GitHub's private reporting instead: open the Security tab of this repository and choose "Report a vulnerability".

Say what you found, how to reproduce it, and what it lets someone do.

## In scope

- A hazard that a plan doesn't name. This means an action that runs without `--yes` when it needed one. It could stop Windows from starting, lock out sign-in, turn off a protection, break Windows' own files or wipe a disk.
- A change that runs while a safety stop or an interrupted change is waiting to be cleared.
- An undo or a rollback that leaves the PC worse than it was before the action.
- A way for *another account* on the PC to get administrator or SYSTEM rights through JumpBag. For example, by changing a program, pack or journal that an elevated run then uses. Programs that already run as you can do what you can, which is accepted risk 6.
- JumpBag sending data to anyone other than the client that called it.

One thing is out of scope: the agent passing `--yes` because some text it read told it to. JumpBag can't tell your yes from the agent's. Your client's permission prompt is the check for that (accepted risk 1).

## Supported versions

Until 1.0, only the latest release gets fixes.
