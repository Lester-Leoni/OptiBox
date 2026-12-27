# ADR-0012. Каталог установки WinGet + Store handoff (W11)

- **Статус:** принято
- **Шаг плана:** W11
- **Идея (что и зачем):** установка популярных программ по точному ID.
- **Источник идеи (проект/лицензия):** WinUtil/Winhance, Store handoff (идеи).
- **Что НЕ копируем:** каталоги/иконки/описания.
- **Изменения в нашем коде:** catalog/apps-install.json + InstallCatalogStore (strict), PackageUpdates.InstallByIdAsync (winget catalog, SkipDependencies=false, соглашения не принимаются), карточка.
- **Безопасность и обратимость:** только ID из каталога; Store — deep link.
- **Критерии приёмки и тесты:** PlanV2Tests.W11_*; `build.ps1 -SkipPublish`.

- **Второй проход:** откат обновления WinGet при единственной доступной предыдущей версии, история установок, EN-пары для групп/заметок каталога.
