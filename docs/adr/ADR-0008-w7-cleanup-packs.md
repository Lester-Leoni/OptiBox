# ADR-0008. Cleanup packs: системные папки (W7)

- **Статус:** принято
- **Шаг плана:** W7
- **Идея (что и зачем):** дополнительные безопасные цели очистки.
- **Источник идеи (проект/лицензия):** Sophia/BleachBit/CCleaner (идеи).
- **Что НЕ копируем:** списки правил и пути как есть.
- **Изменения в нашем коде:** catalog/cleaning.json (+6 правил), CatalogValidator (точный allowlist SystemRootTargetTemplates, запрет Windows.old), DeletionPathPolicy (SystemRootTargets, запрет Windows.old).
- **Безопасность и обратимость:** все правила defaultSelected=false, requiresAdmin=true, minAgeDays>=1; Windows.old только cleanmgr.
- **Критерии приёмки и тесты:** CatalogValidatorTests (174), PlanV2Tests.W7_*; `build.ps1 -SkipPublish`.

- **Решение по шрифтам:** правило очистки шрифтов сознательно не добавляется (системные шрифты и кэш шрифтов заблокированы службой и удаление небезопасно); `Windows.old` — только размер и переход в `cleanmgr`.
