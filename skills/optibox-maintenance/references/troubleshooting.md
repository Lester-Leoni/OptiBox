# OptiBox CLI troubleshooting (agent reference)

## Exact `ProcessStartInfo` invocation on Windows PowerShell 5.1

`OptiBox.exe` has a WinExe (GUI) entry point. In PowerShell 5.1, the `&` operator does not reliably populate `$LASTEXITCODE` for WinExe processes in non-interactive hosts. Use the same recipe as `build.ps1`:

```powershell
$exe = $env:OPTIBOX_EXE   # or a path explicitly provided by the user
$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $exe
$psi.Arguments = '--cli contract'
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
$psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
$p = [System.Diagnostics.Process]::Start($psi)
try {
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit(120000)) { $p.Kill(); throw "OptiBox CLI timed out" }
    $stdout = $outTask.GetAwaiter().GetResult()
    $stderr = $errTask.GetAwaiter().GetResult()
    $code = $p.ExitCode
} finally {
    $p.Dispose()
}
# Parse $stdout with ConvertFrom-Json (use $code for the exit status, never $LASTEXITCODE here).
```

If you pass multiple arguments containing spaces (such as `--rules` lists or paths), build a single pre-escaped argument string with each argument individually quoted (`'"'` + arg.replace('"', '\"') + `'"'`).

## Common failure cases

### `OptiBox.exe` not found
- Do not search random directories or download binaries from the web.
- Ask the user for the exact path to `OptiBox.exe` or to set `OPTIBOX_EXE`. Verify with `[System.IO.File]::Exists($exe)` before launching.

### Exit code `3` and `"CLI отключён в настройках (EnableCli)."`
- Exact behavior of OptiBox when `FeatureFlags.EnableCli` is `false`: JSON is `{ "ok": false, "error": "CLI отключён в настройках (EnableCli)." }` and process exit code is `3`.
- Do not edit `settings.json` yourself. Ask the user to enable the CLI flag in OptiBox Settings if they want CLI access.

### UAC cancelled or broker failure
- If the user dismisses UAC, the broker returns an error containing `"UAC cancelled by user"`. Domain status is `"failed"` with exit code `1`.
- Never retry UAC in a loop. Tell the user an administrator prompt was dismissed and let them decide whether to try again.

### `reg.exe` blocked by an agent sandbox (host test environment)
- Some sandboxes blacklist `reg.exe` (`PROGRAM BLOCKED BY SECURITY POLICY`). OptiBox's registry backup gate is intentionally fail-closed: if the `.reg` backup cannot be created, the whole change batch stops (`SafetyGateException`, nothing mutated).
- Never attempt to bypass a command blacklist (no copying/renaming binaries, no alternate shells). Report the block to the user.

### `status: "token_invalid"` on `--confirm-token`
- Reasons returned in `error` include: `token-expired` (older than 5 minutes), `token-already-used` (single use only), `request-hash-mismatch` (any of `--rules`, `--preset`, `--permanent`, `--elevate`, `--what-if` or positional arguments differed from the approved set), `token-not-found` and `token-store-fail-closed:...` (DPAPI or disk read/write failure — deliberately fail-closed).
- Resolution: run `--request-token` again with the intended parameters and ask the user to approve a fresh token in OptiBox GUI.

### `AuditSkipped` / `AuditWriteFailures` > 0
- `AuditSkipped` (`AuditSkippedCount` in local clean): a permanent-deletion item was skipped because the write-ahead audit record could not be persisted. For Recycle runs it should normally be 0.
- `AuditWriteFailures`: at least one audit-log write failed during deletion. Deleted files that already moved to the Recycle Bin stay recoverable from the Recycle Bin, but OptiBox refuses to report full success (`ok: false`).
- Always surface both counters to the user verbatim. Never edit `deletion-audit.jsonl` manually.

### Agent or PowerShell cold start takes a long time
- Some read-only probes (`Get-PhysicalDisk`, `Get-ScheduledTask`, Windows Update) take 10–35 seconds on a cold system. Use timeouts of at least 120 seconds for CLI commands and do not start parallel OptiBox broker runs — broker batches share a per-session mutex (`Local\OptiBox.Broker`) and cleaning shares `Local\OptiBox.Clean`.
