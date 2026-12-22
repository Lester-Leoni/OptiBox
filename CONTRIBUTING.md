# Contributing to OptiBox

Thank you for your interest in contributing to **OptiBox**.

## Quick start (build & offline checks)

Run everything in one command from the repository root (safe on an everyday workstation — no OS mutations, no publish, no live tests):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipPublish
```

This runs:
1. `dotnet build` in `Release` for `Wc.Core`, `Wc.Agent`, `Wc.App`, and `Wc.Tests`
2. External and embedded catalog validation (`OptiBox.exe --validate-catalogs`)
3. Static release safety checks (`tests\ReleaseSafety.Static.ps1`)
4. Offline xUnit suite (`Wc.Tests`; `[LiveFact]` tests are skipped by default)

For packaging/installer tests, use a disposable Windows VM only (see [AGENTS.md](AGENTS.md)).

## Project layout

See the detailed module-by-module map in [КАРТА_ПРОЕКТА.md](КАРТА_ПРОЕКТА.md) and the audit entry point in [AGENTS.md](AGENTS.md).

High-level directories:
- `catalog/` — declarative JSON rule catalogs (`privacy.json`, `cleaning.json`, `apps.json`, `i18n/en.json`), embedded into the binary at build time. **This is the hand-curated source of truth.**
- `src/Wc.Core/` — core engine (primitives, journal, broker, cleanup engine, localization, safety gates).
- `src/Wc.Agent/` — dev/test shim for the elevated agent host.
- `src/Wc.App/` — WinForms UI (`asInvoker`, single-file EXE target).
- `tests/` — `ReleaseSafety.Static.ps1` and xUnit suite (`Wc.Tests`).
- `tools/` — **historical** catalog migration scripts (guarded with `-AllowHistoricalRun`; do not use for routine updates).

## Non-negotiable security invariants

Any change that weakens these invariants will be rejected:

1. **Privilege separation:** `OptiBox.exe` UI always runs as `asInvoker`. Privileged actions go through `OptiBox.exe --agent` and the closed `WcCapability` enum in `src/Wc.Core/Elevation/Broker.cs`.
2. **Plan before delete:** cleanup must stay two-phase (`Analyze → Clean`) with opaque session rule IDs, `DeletionPathPolicy` enforcement, reparse-point skipping, and live re-measurement.
3. **Reversibility & journal integrity:** OS configuration writes go through `src/Wc.Core/Primitives/`, emit an `IRevertStep`, and are recorded in the DPAPI + HMAC journal. Revert must remain conflict-aware.
4. **Safe file I/O:** never use raw `File.WriteAllText`/`AppendAllText` on persistent settings, logs, or repair artifacts — use `Platform.SafeFileOps`.
5. **No silent failures:** skipped, locked, refused, or failed items must be surfaced honestly in receipts.
6. **PowerShell 5.1 BOM:** any `.ps1` file containing Cyrillic must retain UTF-8 with BOM (enforced by `ReleaseSafety.Static.ps1`).

## Adding or changing a cleaning catalog rule

`catalog/cleaning.json` is the **hand-curated source of truth**. Do **not** regenerate it with `tools/gen-cleaning.ps1` (that script is historical and depends on external files).

### Policy: evidence is mandatory

> **A cleaning rule without `verification.evidence` and `verification.references` will not be accepted.**

When adding or modifying a rule in `catalog/cleaning.json`:

1. **Evidence & references (required):**
   - `verification.evidence`: explain what files live at the path, why deleting them is safe, and what is *not* touched (cookies, passwords, sessions, user documents, settings).
   - `verification.references`: official documentation, upstream source paths, or reproducible inspection notes.
   - `verification.verifiedAt`: ISO date (`YYYY-MM-DD`) of verification.
2. **Risk grade (by consequence, matching wave 1):**
   - `low` — purely disposable caches, temp files, or old logs that rebuild automatically without losing user state or progress.
   - `medium` — clearing may require re-downloading large data, re-indexing, re-compiling shaders, or signing back in / losing minor convenience state.
   - `high` — deleting may destroy diagnostic artifacts, offline data, or hard-to-rebuild state; must be clearly warned and justified.
3. **Never pre-selected:** `defaultSelected` must always be `false`.
4. **`skipIfRunning`:** specify executable image name(s) whenever the owning process is unambiguous (e.g., browsers, desktop apps).
5. **`minAgeDays`:** prefer `1` for caches and `7` for logs/crash dumps so fresh files stay protected. If you use `minAgeDays: 0`, you **must** justify why zero age is safe in `verification.evidence` (for example, one-shot browser cache guarded by `skipIfRunning`).
6. **Localization:** add matching English display title (and group, if new) to `catalog/i18n/en.json`.
7. **Validation & tests before PR:** run `.\build.ps1 -SkipPublish` and confirm both external and embedded catalog checks pass with `0` errors and `CatalogValidatorTests` / `CatalogTextTests` / `LocalizationTests` pass.

See [catalog/SCHEMA.md](catalog/SCHEMA.md) for full field definitions.

## Pull request checklist

- All offline checks pass (`.\build.ps1 -SkipPublish`).
- No live OS mutation tests (`WC_RUN_LIVE_TESTS=1`) run or enabled by default in automated tests.
- Catalog changes include `evidence`, `references`, accurate risk grade, `defaultSelected: false`, and `catalog/i18n/en.json` entries.
- Security invariants (broker, plan preview, journal, `SafeFileOps`) are preserved.
- UI strings follow Russian source + `Loc.Tr`/`Loc.Text` + matching `En*.cs` entries (checked by `LocalizationTests`).

## Commit style

Based on the repository's existing history, use concise imperative English commit messages summarizing the change and, when applicable, the scope/audit ID:

- `Prepare OptiBox 3.0.0-alpha18 RC: harden USB eject, pre-elevation setup gate, ...`
- `Wave 1 (Lex audit): reversible Simple Mode (P1-1), honest risk grades (P1-2), ...`
- `Fix installer trust/shortcut handling, skipped test count, ...`
