---
name: optibox-maintenance
description: "Use when a user on the local Windows PC asks to check system load or disk space with OptiBox, preview or run temporary-file cleanup with OptiBox, verify an OptiBox journal proof report or list OptiBox journal sessions, read OptiBox driver inventory, or export a manifest-backed OptiBox driver backup. Когда пользователь просит проверить нагрузку/диск, очистить временные файлы через OptiBox, проверить чек журнала OptiBox или экспортировать бэкап драйверов."
license: MIT
compatibility: "Windows 10/11 x64, OptiBox 3.0.0-alpha18+, local shell execution only (does NOT work in a cloud agent sandbox without local access to the Windows PC)"
metadata:
  version: "1.0.0"
---

# OptiBox Maintenance Agent Skill

OptiBox is a local Windows maintenance utility. Every command runs through `OptiBox.exe --cli ...` and returns JSON with `ok` and `status` fields. Privilege escalation, when required, happens through OptiBox's closed elevated broker and Windows UAC — never by running a shell as administrator yourself.

## Hard rules (never violate)

1. **Local Windows shell only.** Before calling OptiBox, confirm your shell runs locally on the target Windows 10/11 machine. If you run in a cloud sandbox without the local filesystem, stop and tell the user to run the commands locally — do not pretend they ran.
2. **Find `OptiBox.exe` honestly.** Use the environment variable `OPTIBOX_EXE` if the user set it, or the exact path explicitly given by the user. **Never guess paths blindly across `C:\` and never download OptiBox binaries from the internet.** Verify the file exists before invoking it.
3. **Invoke via `ProcessStartInfo` (PS 5.1 WinExe trap).** `OptiBox.exe` is a Windows GUI (`WinExe`) subsystem binary: in Windows PowerShell 5.1, calling `& $exe ...` can misreport exit codes. Always use `[System.Diagnostics.ProcessStartInfo]` with `UseShellExecute = $false` and redirected standard output, drain `ReadToEndAsync()`, `WaitForExit(timeoutMs)` and read `ExitCode` (exact recipe in `references/troubleshooting.md`).
4. **Read the live contract first.** Always start a session with `--cli status` and `--cli contract`. Base command names, option flags and capability fields on the returned JSON from the installed binary — do not rely on memorized parameters.
5. **Preview before cleaning.** Before any `clean` or `maintenance` run, execute the exact same rule/preset selection with `--what-if` (no `--yes`). Show the user a concise table/summary: preset, selected rule IDs, file count, total bytes and delete mode (`Recycle`). Ask the human explicitly whether to proceed.
6. **Never use `--permanent` and never self-approve `--yes`.**
   - Never pass `--permanent` (permanent deletion bypasses the Recycle Bin). All skill clean runs stay on the Recycle Bin (`Recycle`).
   - Never insert `--yes` silently just to "get the job done".
   - **Recommended safe path for `clean`:** run `clean --preset <preset> [--rules <ids>]` with `--request-token` (without `--yes`). The command returns `{ status: "token_required", requestHash }` and exit code `2` without cleaning. Ask the user to open OptiBox GUI -> **Windows Center -> Automation and notifications -> Agent access: one-time confirmation tokens**, select the **same** parameters (the displayed `requestHash` must equal the agent's `requestHash`), click **"Issue one-time token for 5 minutes"** and copy the token. Then run the exact same arguments plus `--yes --confirm-token <base64-token>`. Tokens last 5 minutes, bind to exact parameters and are consumed on first use.
7. **Driver export needs explicit destination consent.** For `drivers export --out <dir>`: ask the user to name the exact backup folder (outside `C:\Windows`, not a drive root, not UNC). Only pass `--yes` after the user explicitly agrees to create a backup of third-party drivers in that folder (it creates copies and uses UAC; it does not delete drivers).
8. **Forward results honestly.** If `ok` is false or `status` is not `"ok"` (`partial`, `failed`, `needs_confirmation`, `token_required`, `token_invalid`, `usage_error`), pass the returned `error`/`detail`/`errors`/`warnings` to the user verbatim. Never claim "successfully fixed" when items were skipped, failed or audit-skipped. `AuditSkipped`/`AuditWriteFailures` > 0 must be reported to the user explicitly.
9. **Never bypass OptiBox safety refusals.** Do NOT run manual `reg delete`, `reg add`, `takeown`, `icacls`, `sc delete`, `net stop` on Windows services or registry edits to force through an OptiBox refusal. Refusals are deliberate safety gates (especially `reg.exe` sandbox blocks and `ProtectedNames`/service protection).
10. **Forbidden actions through this skill:** never run GUI installers, never try to delete system restore points (OptiBox permanently disables restore-point deletion), never run Sysprep, never enable `EnableSysprep` or `WC_RUN_LIVE_TESTS`.

## Standard workflows

### Check status and discover the contract (read-only)
1. Run `status` and `contract`. Parse stdout as JSON.
2. For proof file verification run `journal verify --in <path>` (exit `0` = valid and SHA-256 matches; exit `1` = failed; exit `2` = bad args). For recent session metadata run `journal list --limit 20` (read-only display metadata, never writes or signs).
3. For dirty-bit/minidump diagnostics run `repair status` (read-only — never launches repairs).

### Safe cleaning with a GUI token (recommended)
1. Run `clean --preset safe` (or chosen preset / explicit `--rules`) with `--what-if` and show the user the plan summary.
2. If the user agrees, run the same arguments with `--request-token` (no `--yes`). Read `requestHash`.
3. Ask the user to issue the token in OptiBox GUI matching those exact parameters and paste the token back to you.
4. Run the **exact same** arguments plus `--yes --confirm-token "<base64-token>"`. On `status == "token_invalid"`, stop and ask the user to issue a fresh token — never retry with different flags on the same token.

## Command reference

See `references/commands.md` for the verb table and response fields, and `references/troubleshooting.md` for exact `ProcessStartInfo` invocation and failure codes. Always confirm against `--cli contract` from the installed binary.
