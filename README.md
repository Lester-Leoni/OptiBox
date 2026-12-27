# OptiBox

**OptiBox** — a transparent Windows maintenance, cleaning, and privacy utility where every change is previewed before it runs, logged with an honest receipt, and reversible where Windows allows.

[English](README.md) · [Русский](README.ru.md)

> **`3.0.0-alpha18`** · No public binary release yet. After the **Obsidian Telemetry / Daylight Precision** UI redesign and [19 audit fixes (Russian)](docs/REAUDIT_19.md), 1,222 offline tests passed and 10 live tests were skipped. [Disposable VM acceptance (Russian)](docs/VM_ACCEPTANCE_V3.md) is pending.

---

## Why OptiBox is different

- **Plan before action:** file cleanup uses a two-phase `Analyze → Clean` flow with an explicit preview of what matches, why it matched, and what will be skipped.
- **Honest receipts:** skipped, locked, refused, and failed items are reported as they are — never silently ignored or counted as cleaned.
- **Conflict-aware revert:** configuration changes are recorded in a DPAPI + HMAC-protected journal with before/after snapshots. If Windows or another tool changed a value later, revert reports a `Conflict` instead of overwriting it.
- **Nothing pre-selected:** catalog rules ship with `defaultSelected: false` — OptiBox does not decide what to delete or change on your behalf.
- **Least privilege:** the UI always runs as `asInvoker`. Privileged actions go through an isolated elevated helper (`OptiBox.exe --agent`) behind a closed capability allowlist (`WcCapability`).
- **Offline and private:** no telemetry, no accounts, no cloud sync.

## Simple mode (3 steps)

OptiBox opens in **Simple mode** (*Maintenance*) for everyday upkeep:

1. **Scan** — run a read-only check of disposable caches, closed browser caches, system status, and optional maintenance items.
2. **Review** — inspect the preview plan, exact sizes, risk grades, and what will be skipped (for example, running apps). Nothing is selected automatically.
3. **Apply (and keep the receipt)** — run the chosen items (Recycle Bin by default for cleanup), review the verified receipt, and revert configuration changes later from the **Journal** if needed.

## Advanced mode

A toggle in the top bar switches to **Advanced mode** (remembered between runs):

- **System** — per-volume space, hardware summary, status cards, and large-file/duplicate analysis. **Duplicate cleanup** (`Удалить дубликаты в корзину…`) opens a manual review dialog: every group starts unchecked, you choose which copy to keep (or apply a keep strategy without auto-checking groups), and only explicitly selected extras move to the Windows Recycle Bin. **Store leftovers** can be reviewed and moved to the Recycle Bin after a live re-check that each folder is still an orphan (direct child of `%LOCALAPPDATA%\Packages`, not a link, and not re-registered to an installed package); restoration is via the Windows Recycle Bin.
- **Disk map (treemap) and 7-day reliability summary** — interactive proportional folder map for fixed drives with drill-down, open-in-Explorer and safe Recycle cleanup only for policy-allowed cache folders (`Downloads`, `Documents`, `Windows` and volume roots are refused by `DeletionPathPolicy` with a clear reason; synthetic "Other folders" nodes never have actions). A one-click 7-day Windows System error summary groups repeated errors and extracts BugCheck hex codes with neutral hypotheses (WHEA, power loss, storage) and links to the minidump folder and Event Viewer (read-only — never clears logs or dumps).
- **Cloud footprint without download or cloud deletion** (System Center disk card, «Облачный след места…») — reads registered Cloud Files sync roots from `HKCU` `SyncRootManager` (or a manually picked folder verified to contain cloud attributes) and inspects only NTFS directory metadata (attributes and logical length). Cloud placeholder files carry the reparse flag, so enumeration deliberately includes reparse entries (`AttributesToSkip = 0`), yet **no file stream is ever opened** — scanning cannot hydrate/download cloud-only files, and junction/symlink folders are never entered. Shows an `≈` logical estimate for locally available files, a separate logical total for cloud-only/offline items and top-30 local files, and hands one chosen item to Explorer (`/select,`) so you can use the native **Free up space** command. OptiBox never deletes files from a cloud folder.
- **Translator template & language pack validator** (Settings next to language options) — exports a versioned `LanguagePack` JSON template (source RU keys mapped to current EN values, ID `zz`) via `SafeFileOps` and validates a pack `.json` (≤2 MB, non-reparse absolute path, strict schema, `{0}` placeholder/format parity, Cyrillic rules and source-string coverage) **without switching the UI language**. The interface switcher remains RU/EN for this release.
- **Install snapshot** (opt-in flag `EnableInstallSnapshot`) — before/after snapshots of fixed Program Files/AppData/shortcut folders, Uninstall entries, services and tasks (no kernel driver, no file content reading, reparse and cloud-recall safe). Shows new whole folders separately from files added inside old shared folders (the latter are view-only). After the built-in uninstaller is run, selected new leftover folders go to the Windows Recycle Bin only via journaled broker `CleanAnalyze`/`CleanExecute` (`Recycle` only), never executing registry `UninstallString` and never deleting service/task records.
- **Focus session** (opt-in flag `EnableFocusSession`) — a journaled quiet/power profile: switches a chosen power plan, pauses OptiBox's own background checks, pauses only explicitly checked non-Microsoft scheduled tasks and gently closes selected apps (`CloseMainWindow` only, never `Kill`). Never touches Windows services, Windows Update or Defender. A crash-safe manifest restores power/tasks with one click (power plan changed manually by the user is respected; tasks already disabled before the session are never re-enabled) and never auto-prompts UAC at startup.
- **Storage health passport** — shows SSD/NVMe consumed life (%), drive temperature, power-on hours and health status from the built-in Windows Storage provider (no third-party drivers), a local wear/temperature history trend (sampled at most once per 20 h per disk), honest "n/a" when counters are unavailable, and a one-click handoff to backup settings.
- **OptiBox Pulse widget** — non-activating (`WS_EX_NOACTIVATE`) overlay with a two-segment RAM bar (used + available, cache explained in tooltip, never double-counted), Commit Charge bar, bar/donut styles, 60 s / 10 min area history, click-to-open top-50 private-memory consumers with graceful close only (never forced kill), optional hysteresis memory alerts and a fullscreen app whitelist.
- **Cleaning rules** — 75 declarative rules (system/user temp, crash dumps, GPU shader caches, Windows Update/Delivery Optimization caches, browsers, messengers, game launchers, developer/IDE caches) with per-file preview and exclusions.
- **Privacy** — 61 reversible registry/service/scheduled-task rules (telemetry, ads, AI features, browser policies, repair rules) plus drift checking after Windows updates.
- **Customization** — 24 reversible Explorer, taskbar, desktop, and system toggles.
- **Apps & Startup** — Win32/MSI and Store app inventory with a protected AppX whitelist; inspection and reversible disabling of startup entries.
- **Journal & Restore** — DPAPI + HMAC session history, conflict-aware revert, manual restore-point creation (restore-point deletion is disabled in OptiBox), and **Proof Reports**: export selected/summary sessions as `.proof.json` + script-free HTML (strict CSP, XSS-escaped, paths masked as `<USER>` by default) + `.sha256.txt` with agent-verified HMAC marks (`macAuthenticated` only when actually verified). Verify locally via `OptiBox.exe --cli journal verify --in <file.proof.json>` (exit codes `0` ok, `1` hash/structure failure, `2` bad arguments).
- **Network & Tools** — DNS profiles with revert, `hosts` editor, read-only open ports viewer, read-only duplicate finder, file-lock inspector (Restart Manager), safe/forced USB eject (protecting OS volume and physical disk), and WSL2 management.
- **Updates & Reinstall profile** — separate WinGet and Windows Update checks with explicit confirmation; portable `.wcprofile.json` import/export without auto-apply.
- **Microsoft Defender (real-time toggle only)** — shows actual status and toggles real-time protection only. OptiBox never disables Tamper Protection or Defender services; Windows may re-enable protection automatically.

## What OptiBox does NOT do

- It does **not** claim to "speed up Windows", "boost FPS", or free RAM magically.
- It does **not** batch-clean the Windows registry.
- It does **not** delete Windows restore points or alter system trust stores.
- It does **not** run elevated by default or hide silent failures.

## Requirements

- **OS:** Windows 10 (2004 / build `19041` or newer) or Windows 11, **x64** (`win-x64`).
  - Core/agent target `net10.0-windows10.0.19041.0`; UI targets `net10.0-windows10.0.26100.0` with `SupportedOSPlatformVersion` `10.0.19041.0`.
- **Runtime:**
  - **Deploy build** (default): requires **.NET 10 Desktop Runtime (x64)**.
  - **Portable build** (`-Portable`): self-contained single-file executable (bundles .NET).
- **Building from source:** .NET 10 SDK (pinned via `global.json` to `10.0.404` with `latestPatch` roll-forward) and Windows PowerShell 5.1.

## CLI reference and AI agent usage

OptiBox has a local headless CLI (`OptiBox.exe --cli ...`) guarded by `FeatureFlags.EnableCli` (enabled by default; disabling it returns exit code `3`). Run `--cli contract` for the live self-describing JSON contract of all verbs and all 45 broker capabilities.

| Verb | Purpose | Mutating? |
|---|---|---|
| `status` | System load, RAM/commit and drive summary | No |
| `scan [--preset …] [--rules …]` | Dry cleaning scan and byte totals | No |
| `clean …` | Cleaning (`--what-if` preview, Recycle Bin default; `--permanent` only with `--elevate`) | Yes |
| `maintenance run --preset safe --yes` | Scheduled maintenance preset | Yes |
| `updates check` | Windows Update + WinGet offers | No |
| `drivers inventory` / `drivers export --out <dir> --yes` | Driver list / manifest-backed backup outside `Windows` | `export` writes backups (UAC) |
| `config export` / `config import` | Settings profile export / previewed import | `import` yes |
| `journal verify --in <file.proof.json>` / `journal list [--limit N]` | Verify proof SHA-256/schema / list journal metadata | No |
| `contract` | Live JSON contract of verbs and 45 capabilities | No |
| `repair status` | Read-only dirty-bit/minidump diagnostic status | No |

**WinExe exit codes on Windows PowerShell 5.1:** `OptiBox.exe` is a GUI-subsystem binary; in PS 5.1 use `ProcessStartInfo` (as in `build.ps1`) rather than `& $exe` to read the real exit code:

```powershell
$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $env:OPTIBOX_EXE
$psi.Arguments = '--cli contract'
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.StandardOutputEncoding = [Text.Encoding]::UTF8
$psi.StandardErrorEncoding = [Text.Encoding]::UTF8
$p = [Diagnostics.Process]::Start($psi)
try {
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    $null = $p.WaitForExit(120000)
    $stdout = $outTask.GetAwaiter().GetResult()
    $exitCode = $p.ExitCode
} finally { $p.Dispose() }
```

### Profile import and result completeness

- For a valid profile, `--cli config import <file.json>` without `--yes` previews changes and exits with code 2. Profiles are limited to 128 KiB. Enable the CLI before enabling scheduled maintenance.
- On `status=partial` (exit 1), check `settingsApplied`, `scheduleApplied` and `skippedTweaks`. The scheduled task may have changed before settings failed to save. Confirm tweaks separately in the GUI.
- `truncated=true` indicates an incomplete scan. Manual `clean` and `maintenance run` keep separate receipts.

### Using OptiBox from an AI agent (WorkBuddy, Claude Code, Codex, Cursor)

The repository ships a clean-room, MIT-licensed Agent Skill in **`skills/optibox-maintenance/`** (tracked in Git only — OptiBox's installer never copies it into user profile folders):

- **Manual install (user action):** copy the `skills/optibox-maintenance` folder into your agent host's skills directory — e.g. `~/.workbuddy-ai/skills/optibox-maintenance` for WorkBuddy AI, or the documented `skills/` folder of Claude Code, Codex or Cursor.
- **Requirements:** the agent host must execute shell commands **locally on the Windows PC** (not inside a cloud sandbox without local filesystem access), and `OPTIBOX_EXE` (or an explicit path from the user) must point to `OptiBox.exe`.
- **Safety model enforced by the skill:** start from `--cli status` and `--cli contract`; always preview cleaning with `--what-if` and show the plan to the user; **never** use `--permanent` and never add `--yes` silently. Recommended protected clean uses `--request-token` (returns `requestHash` with exit `2` and `status: "token_required"`), explicit human approval in OptiBox GUI under **Windows Center → Automation → Agent access** (issuing a 5-minute, single-use token), then `--yes --confirm-token <token>` with the exact same parameters. Tokens store only SHA-256(token) in a DPAPI-protected file, are consumed atomically on first use and fail closed on storage errors. Never bypass OptiBox refusals with manual `reg delete`, `takeown` or service stops.

## Build from source

```powershell
# Safe offline verification: Release build, catalog checks, static checks, offline xUnit tests
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipPublish

# Full publish pipeline (use in a build/VM environment only; creates app\OptiBox.exe + dist\*.zip)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

By default, closing the window exits OptiBox; minimize-to-tray, auto-start with Windows, and reminders are opt-in in Settings.

> **Important:** do not run live OS mutation tests (`WC_RUN_LIVE_TESTS=1`), installer scripts, or release packaging on an everyday workstation. Use a disposable Windows VM. See [CONTRIBUTING.md](CONTRIBUTING.md) and [AGENTS.md](AGENTS.md).

## Reverting changes

1. Open **Advanced mode → Journal** (or the revert control after a Simple mode run).
2. Select the session you want to undo and review its items.
3. Click **Revert**. Each entry is checked against its recorded `before` and `after` values; if something else modified the setting since, OptiBox reports a `Conflict` rather than overwriting it.

**Folder moves and browser maintenance.** Until VM acceptance is complete, use copies of your data. If rollback reports `Conflict`, check both folders before retrying. Close browsers before VACUUM. If maintenance fails after a successful backup, keep the `*.optibox-vacuum.bak` file for manual recovery. OptiBox does not replace the database automatically.

## Screenshots

*Not captured yet (`NOT_RUN`).* Screenshots will only be added from a clean, synthetic test profile with no personal paths, usernames, or real disk contents:

- `docs/screenshots/simple-mode.png` — *Placeholder: Simple mode (Maintenance) before scan*
- `docs/screenshots/clean-preview.png` — *Placeholder: Two-phase cleanup preview dialog with risk grades and skip reasons*
- `docs/screenshots/journal-revert.png` — *Placeholder: Journal view showing a reversible session and receipt*
- `docs/screenshots/advanced-privacy.png` — *Placeholder: Advanced mode — Privacy rules and drift check*

## Documentation

- [Russian README](README.ru.md)
- [CONTRIBUTING.md](CONTRIBUTING.md) — developer setup, catalog rule policy, PR guidelines
- [SECURITY.md](SECURITY.md) — security model and vulnerability reporting
- [CHANGELOG.md](CHANGELOG.md) — history of recent changes
- [AGENTS.md](AGENTS.md) — agent entry point, audit protocol and safety invariants
- [docs/TECHNICAL.md](docs/TECHNICAL.md) — technical architecture, broker policy, journal, cleanup pipeline, CI & rollback (Russian)
- [КАРТА_ПРОЕКТА.md](КАРТА_ПРОЕКТА.md) — detailed module map (Russian)
- [catalog/SCHEMA.md](catalog/SCHEMA.md) — catalog schema v1 and risk policy (Russian)

## License & third-party notices

OptiBox is licensed under the [MIT License](LICENSE).
Third-party data, patterns, and library attributions are documented in [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).
