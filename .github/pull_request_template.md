## Summary

Describe what changed and why (reference the relevant issue or audit ID if applicable).

## Checklist

- [ ] Offline build and checks pass: `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipPublish`
- [ ] No live OS mutation tests (`WC_RUN_LIVE_TESTS=1`) are run or enabled by default
- [ ] Catalogs validated (both external and embedded) with `0` errors
- [ ] Any new/changed catalog rule includes `verification.evidence`, `verification.references`, honest risk grade, `defaultSelected: false`, and `catalog/i18n/en.json` entry
- [ ] Security invariants preserved (`asInvoker` UI, closed `WcCapability` broker, two-phase `Analyze -> Clean`, DPAPI+HMAC journal, `SafeFileOps`)
- [ ] UI strings added in Russian source (`Loc.Tr`/`Loc.Text`) with matching `En*.cs` entries (if UI changed)
- [ ] `.ps1` files containing Cyrillic retain UTF-8 with BOM (if scripts changed)
