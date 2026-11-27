# Security policy

JumpBag gives an AI agent deep access to a Windows PC on purpose. The [accepted risks](docs/SAFETY.md#accepted-risks) (a hijacked agent can do what you can, tool output goes to your model provider, packs are code) are design choices, not vulnerabilities.

## Reporting

Please do not open a public issue for a vulnerability. Use GitHub's private vulnerability reporting on this repository ("Security" tab, "Report a vulnerability").

Include what you found, how to reproduce it, and what it lets someone do.

## In scope

- A hazard the plan doesn't name: a change that can stop Windows starting, lock out sign-in, turn off a protection or break Windows' own files, and runs without `--yes`.
- Any way for text the model reads (web pages, files, logs) to approve a hazard or a Confirm-tier action on its own.
- Rollback or undo failures that leave a system worse off than before an action.
- A way for another program or account to get administrator rights through JumpBag that it didn't already have.
- JumpBag sending data anywhere other than the client that called it.

## Supported versions

Until 1.0, only the latest release gets fixes.
