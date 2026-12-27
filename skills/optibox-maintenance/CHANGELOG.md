# Changelog — optibox-maintenance skill

## 1.0.0 — 2026-12-27

Initial release of the clean-room OptiBox Agent Skill (MIT).

- Documents self-discovery through `--cli status` and `--cli contract`.
- Covers verbs: `status`, `scan`, `clean` (including `--what-if`, `--request-token`, `--yes --confirm-token`), `maintenance run`, `updates check`, `drivers inventory`, `drivers export --out <dir> --yes`, `config export`/`import`, `journal verify`, `journal list`, `contract`, `repair status`.
- Enforces hard agent rules: local Windows shell only, `OPTIBOX_EXE` / user-supplied path, `ProcessStartInfo` exit code capture on PS 5.1, no `--permanent`, no self-granted `--yes`, verbatim failure reporting, no bypass of OptiBox policy or `reg.exe` blocks, no restore-point deletion and no Sysprep.
