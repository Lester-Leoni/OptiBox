# ADR-0006. CLI, silent-режим и пресеты (W5)

- **Статус:** принято
- **Шаг плана:** W5
- **Идея (что и зачем):** headless-команды для обслуживания и диагностики.
- **Источник идеи (проект/лицензия):** Win11Debloat/WinUtil/Optimizer (идеи).
- **Что НЕ копируем:** скрипты/команды.
- **Изменения в нашем коде:** src/Wc.App/Cli/CliRunner.cs, Presets.cs (safe/standard/advanced), Program.cs --cli; коды выхода 0/1/2/3; --what-if/--yes.
- **Безопасность и обратимость:** только существующие сервисы; destructive без --yes отказ; флаг EnableCli.
- **Критерии приёмки и тесты:** PlanV2Tests.W5_*; `build.ps1 -SkipPublish`.

- **Второй проход:** `--elevate` (analyze+execute одним пакетом брокера) и `--permanent` (только с `--elevate`).
