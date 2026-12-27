# OptiBox CLI commands and JSON response fields

All commands run as `OptiBox.exe --cli <verb> ...` on the local Windows machine. Always verify available flags with `--cli contract` from the installed binary.

## Verb table

First column holds exact verb names from `CliContract.GetVerbs()` / `--cli contract`.

| Verb | Positional arguments and key flags | Mutating? | Typical status values |
|---|---|---|---|
| `status` | None. Read-only system load and drives. | No | `ok` |
| `scan` | `--preset safe\|standard\|advanced` or `--rules id1,id2` (clean preview, never deletes). | No | `ok` |
| `clean` | `--preset <p>`, `--rules`, `--what-if`, `--elevate`, `--request-token`, or `--yes` plus optional `--confirm-token <base64>`. | Yes (Recycle by default) | `ok`, `partial`, `failed`, `needs_confirmation`, `token_required`, `token_invalid` |
| `maintenance` | Subcommand `run --preset safe --yes` (scheduled preset). | Yes (Recycle only) | `ok`, `partial`, `failed`, `needs_confirmation` |
| `updates` | Subcommand `check` (read-only Windows Update + WinGet offers). | No | `ok` |
| `drivers` | `inventory` (read-only) or `export --out <abs-dir> [--yes]` (UAC, Recycle does not apply — writes backup files with HMAC manifest outside Windows). | `export` writes backup files | `ok`, `failed`, `needs_confirmation` |
| `config` | `export --out <file.json>` or `import <file.json> [--yes]`. | `import` yes | `ok`, `failed` |
| `journal` | `verify --in <file.proof.json> [--expect-sha256 <64hex>]` or `list [--limit 1..100]`. | No | `ok`, `failed`, `usage_error` |
| `contract` | None. Returns `{ ok, status: "ok", schema, optiboxVersion, cli, capabilities }`. | No | `ok` |
| `repair` | Subcommand `status` (read-only dirty bit, disks, minidump counts, error count; never repairs). | No | `ok`, `failed` |

## Common JSON fields

- `ok` (bool) — domain success of the operation. For clean runs, `ok` is true only with zero unaccounted errors and clean audit counters.
- `status` (string) — machine status vocabulary:
  - `ok` — completed successfully (exit code `0`). Note `journal verify` returns `ok` only when both schema and SHA-256 pass.
  - `failed` — operation failed (exit code `1`).
  - `partial` — cleaning removed part of the plan but some items failed or were skipped (exit code `1`).
  - `needs_confirmation` — mutating command refused before running because `--yes` or a GUI token was missing (exit code `2`).
  - `token_required` — `--request-token` issued a `requestHash` without executing cleanup (exit code `2`).
  - `token_invalid` — `--confirm-token` failed verification (expired, already used, wrong arguments, corrupt/unreadable store) (exit code `1`). Never retry with altered flags.
  - `usage_error` — argument validation failed before any work (exit code `2`).
- `detail` / `error` / `errors` — human-readable details. Show them to the user verbatim.

## Exit codes (fixed, do not reassign)

- `0` — success (`ExitOk`).
- `1` — runtime/domain failure or failed proof verification (`ExitError`).
- `2` — bad arguments, confirmation required or token_required (`ExitUsage`).
- `3` — CLI disabled in OptiBox settings (`EnableCli = false`, `ExitDisabled`).
