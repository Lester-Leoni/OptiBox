# ADR-0011. Driver Center: проблемные устройства, DriverStore, восстановление (W10)

- **Статус:** принято
- **Шаг плана:** W10
- **Идея (что и зачем):** инвентарь проблемных устройств и пакетов DriverStore, восстановление из бэкапа.
- **Источник идеи (проект/лицензия):** CCleaner/IObit/Sophia (идеи).
- **Что НЕ копируем:** базы драйверов, скрипты.
- **Изменения в нашем коде:** Systems/DriverCenterService.cs (CIM ConfigManagerErrorCode, парсер pnputil /enum-drivers), capability RestoreDriverPackage, карточка «Драйверы».
- **Безопасность и обратимость:** только oemNN.inf; восстановление только из папки бэкапа вне Windows; прошивка не выполняется.
- **Критерии приёмки и тесты:** PlanV2Tests.W10_*; `build.ps1 -SkipPublish`.

- **Второй проход:** размеры пакетов DriverStore, кнопка «Прошивка — только OEM».
