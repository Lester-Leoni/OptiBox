# ADR-0004. Windows Update Center: установка, пауза, активные часы, ремонт (W3)

- **Статус:** принято
- **Шаг плана:** W3
- **Идея (что и зачем):** установка выбранных обновлений Windows, активные часы/пауза, ремонт компонентов.
- **Источник идеи (проект/лицензия):** WinUtil/Winhance/Win11Debloat (установка), Sophia (repair) — идеи.
- **Что НЕ копируем:** скрипты, политики, тексты.
- **Изменения в нашем коде:** Systems/WindowsUpdateCenterService.cs (WUA COM, повторное разрешение UpdateId+revision, EULA не принимается), capability InstallWindowsUpdates/ConfigureWindowsUpdate, RunOsRepair WuRepair, карточка ЦУ.
- **Безопасность и обратимость:** InstallWindowsUpdates — IrreversibleMutation + RestorePointGate; ConfigureWindowsUpdate — ReversibleMutation через журнал.
- **Критерии приёмки и тесты:** PlanV2Tests.W3_*; live — только VM; `build.ps1 -SkipPublish`.
