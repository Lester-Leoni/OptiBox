# ADR-0013. Приложения по умолчанию, перенос папок, компоненты Windows (W12)

- **Статус:** принято
- **Шаг плана:** W12
- **Идея (что и зачем):** экспорт ассоциаций, перенос папок пользователя, Optional Features из allowlist.
- **Источник идеи (проект/лицензия):** Sophia/Winhance/Win11Debloat (идеи).
- **Что НЕ копируем:** скрипты/XML/списки.
- **Изменения в нашем коде:** Systems/UserEnvironmentServices.cs (DefaultAppsService, FolderRelocationService SHSetKnownFolderPath + журнал, OptionalFeaturesService DISM allowlist), capability ManageOptionalFeatures.
- **Безопасность и обратимость:** UserChoice hash не взламывается; перенос обратим; компоненты — restore point gate + подтверждение.
- **Критерии приёмки и тесты:** PlanV2Tests.W12_*; `build.ps1 -SkipPublish`.

- **Второй проход:** опциональный перенос файлов при переносе папки, capability `ReadOptionalFeatures` (ReadOnly) для чтения состояния компонентов.
