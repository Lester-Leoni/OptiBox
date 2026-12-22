# Security Policy

## Reporting a Vulnerability

Do **not** open a public GitHub issue for security vulnerabilities.

- **Security contact:** `OWNER_DECISION:` (to be filled in by the project owner before public release — e.g., a dedicated email address and/or GitHub Private Vulnerability Reporting).
- **Expected response timeline:** `OWNER_DECISION:` (no response SLA is committed before the project owner sets one).

When reporting an issue, please include:
1. Affected commit or version (`VERSION.txt`).
2. Minimal reproduction steps (preferably in a disposable VM or offline test).
3. Impact description and whether elevation (`--agent`) or user-controlled paths are involved.

## What Counts as a Security Vulnerability in OptiBox

High-priority security issues include:

- **Plan or broker bypass:** executing an action not authorized by the current plan/session or outside the closed `WcCapability` allowlist in `src/Wc.Core/Elevation/Broker.cs`.
- **Arbitrary or out-of-rule deletion:** deleting files outside approved `catalog/cleaning.json` rules, bypassing `DeletionPathPolicy`, or following symlinks/reparse points/junctions (TOCTOU).
- **Journal or audit tampering:** bypassing DPAPI/HMAC verification, forging session integrity, or failing to detect conflict/tampering during revert.
- **Privilege escalation / unsafe file I/O:** writing persistent state, logs, or repair artifacts with raw file APIs instead of `Platform.SafeFileOps`, or relying on predictable `%TEMP%` paths from elevated helpers.
- **Protected resource removal:** bypassing the server-side protected AppX whitelist (`AppxService.cs`), OS volume/disk guards (`UsbDriveService.cs`), or critical process protections (`FileLockInspector.cs`).

## Supported Versions

Only the current development head on `master` (`3.0.0-alpha18`, unreleased) is maintained. No public binary release has been published yet.

## Safety Boundary for Contributors & Auditors

Never run live OS integration suites (`WC_RUN_LIVE_TESTS=1`), installer scripts, or release packaging on an everyday workstation. Always test destructive or elevated paths inside a disposable Windows VM snapshot.
