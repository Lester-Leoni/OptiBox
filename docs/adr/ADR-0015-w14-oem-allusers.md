# ADR-0015. OEM-приложения для всех пользователей (W14)

- **Статус:** принято
- **Шаг плана:** W14
- **Идея (что и зачем):** удаление предустановленных AppX для всех пользователей и provisioned-пакетов.
- **Источник идеи (проект/лицензия):** Win11Debloat/Winhance (идеи).
- **Что НЕ копируем:** списки OEM-приложений.
- **Изменения в нашем коде:** catalog/apps-oem.json + OemCatalogStore (strict, запрет ProtectedPackages), Applications/ProvisioningService.cs (PS с валидированным именем), RemoveBloatware payload AllUsers, карточка.
- **Безопасность и обратимость:** только allowlist OEM; protected запрещены; restore point gate; Sysprep не автоматизируется.
- **Критерии приёмки и тесты:** PlanV2Tests.W14_*; `build.ps1 -SkipPublish`.

- **Второй проход:** Sysprep `/audit /reboot` только на VM (флаг `EnableSysprep`, проверка в агенте, двойное подтверждение), проверка `SignatureKind=Store`, список установленных OEM.
