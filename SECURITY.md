# Security policy

This project runs an elevated service that changes Windows, so security and safety reports get priority.

## Reporting

Please do not open a public issue for a vulnerability. Use GitHub's private vulnerability reporting on this repository ("Security" tab, "Report a vulnerability").

Include what you found, how to reproduce it, and what an attacker or a misbehaving model could achieve.

## In scope

- Any way to make the service run a command that is not a declared, policy-approved action.
- Any way for text the model reads (web pages, files, logs) to approve or trigger a `confirm` action.
- Bypasses of the Never list or the pack validator.
- Rollback failures that leave a system worse off than before an action.
- Private data (usernames, paths, serial numbers, network names) reaching the model or leaving the machine unmasked.

## Supported versions

Until 1.0, only the latest release gets fixes.
