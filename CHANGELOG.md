# Changelog

All notable changes to **OptiBox** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
No public binary release has been published. The current development branch is `main`.

## [Unreleased] — Audit follow-up for 3.0.0-alpha18

- Recorded file moves and checksums before folder redirection. Ambiguous rollback now reports a conflict. SQLite maintenance makes a unique backup and retains it on failure after backup.
- Aligned profile preview, import and schedule handling. CLI automation can distinguish partial imports, incomplete scans and separate receipts for `clean` and `maintenance run`.
- Corrected WinGet catalog export, minimal unattended XML, OneDrive sampling, disk and boot summaries, update search results, network deltas and cache alert settings.
- Reused installation comparisons, bounded file and SQLite reads, prevented overlapping work, removed a redundant journal save and moved widget sampling off the UI thread.
- Added 38 regression cases. Offline verification passed 1,212 tests with 10 live cases skipped. See the [19 findings and measurements (Russian)](docs/REAUDIT_19.md) and [outstanding VM checks (Russian)](docs/VM_ACCEPTANCE_V3.md).

## [Unreleased] — Wave 3 (Open-source preparation)

### Changed
- Marked `tools/gen-cleaning.ps1` and `tools/gen-apps.ps1` as historical scripts with an explicit `-AllowHistoricalRun` guard so hand-curated catalogs in `catalog/` are protected from accidental overwrites.
- Changed default dev self-signed certificate subject in `build.ps1` from personal handle to neutral `CN=OptiBox`.
- Added app `Description` assembly metadata (`src/Wc.App/Wc.App.csproj`); standalone metadata contains no company brand (`Directory.Build.props`).
- Expanded `.gitignore` for private keys, logs, `.trx`, IDE folders, and local audit reports.
- Updated `THIRD_PARTY_NOTICES.txt` with explicit NuGet dependency entries and marked FluentCleaner's missing upstream copyright text as `NOT_VERIFIED` pending offline verification.
- Rewrote `README.md` (English) and added `README.ru.md` (Russian) with mutual header links.
- Added `CONTRIBUTING.md`, `SECURITY.md`, `CHANGELOG.md`, GitHub issue/PR templates, `.github/workflows/ci.yml`, `global.json`, and minimal `.editorconfig`.

## [Unreleased] — Wave 2 (Lex audit, commit `f44a63c`)

### Security & Changed
- Encrypted scan plans and hashed audit entries (P2-1).
- Write-ahead permanent deletion audit logging (P2-2).
- `WcCapabilityPolicy` restricting capabilities when the journal is tampered (P2-3).
- Process-check cache in `CleanEngine` to reduce redundant lookups within a short window (P2-4).

## [Unreleased] — Wave 1 (Lex audit, commit `48028b8`)

### Changed
- Made Simple Mode actions reversible (P1-1).
- Applied honest risk grades across cleaning catalog entries (P1-2).
- Added whole-plan preview totals and stratified preview slice (P1-3).
- Unified documentation counts across `README.md`, `AGENTS.md`, and `КАРТА_ПРОЕКТА.md` (P2-7).

## [3.0.0-alpha18] — Unreleased RC (commit `567b3b8`)

### Security & Added
- Hardened USB eject (OS volume and physical disk protection).
- Added pre-elevation `setup.ps1` trust verification gate before `install.ps1`.
- Added WSL2 export cancellation support.
- Audited catalog `minAgeDays=0` justifications.
- Prior history includes rebrand from WinControl to OptiBox (`ba6d10b`), `LICENSE` and `THIRD_PARTY_NOTICES.txt` (`486a8b7`), and lazy `RestorePointProviderFactory` evaluation (`2435738`).
