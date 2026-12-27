# ADR-0016. DoH, диагностика сети, здоровье оборудования (W15)

- **Статус:** принято
- **Шаг плана:** W15
- **Идея (что и зачем):** DoH-профили Windows 11, read-only диагностика, SMART/температуры.
- **Источник идеи (проект/лицензия):** Sophia/Optimizer/IObit (идеи).
- **Что НЕ копируем:** скрипты/команды.
- **Изменения в нашем коде:** Network/NetworkHealthServices.cs (DohService, NetworkDiagnosticsService, HardwareHealthService), capabilities SetDoh/ResetNetwork, карточка.
- **Безопасность и обратимость:** DoH только на Win11 с откатом; сброс сети — отдельное подтверждение; датчики nullable.
- **Критерии приёмки и тесты:** PlanV2Tests.W15_*; `build.ps1 -SkipPublish`.

- **Второй проход:** снимок активности диска (CIM), обновление DHCP выбранного адаптера.
