# План внедрения рекомендаций OptiBox v2 (clean-room)

- **Дата:** 2026-12-27
- **Основа:** `AUDIT_REPORT.md`, `FEATURE_GAP_ANALYSIS.md`, `REMEDIATION_PLAN.md`, сравнение с открытыми GitHub-проектами.
- **Главное правило:** **не копируем чужой код, тексты, правила, иконки и данные**. Берём только идеи и общедоступные Windows API/стандарты; реализация, формулировки, тесты и структура — собственные.
- **Лицензионная гигиена:** BleachBit (GPL), Optimizer (GPL-3.0), Winhance (PolyForm Shield, source-available), WinUtil и Win11Debloat (MIT) — код не переносим даже из MIT-проектов; фиксируем источник идеи в ADR и пишем независимую реализацию.
- **Базовые инварианты:** UI `asInvoker`; любые привилегированные изменения — только через закрытый `WcCapability` + `AgentHost`; журнал/откат или явное подтверждение необратимости; никаких произвольных команд; каталоги/правила валидируются; RU/EN; DPI 125–200%; без телеметрии.

---

## 0. Общие принципы и Definition of Done

Для каждого шага обязательно:

1. Отдельная запись ADR: какую идею заимствуем, из какого проекта, почему, что не копируем.
2. Новые привилегированные операции — только новыми элементами `WcCapability` с классификацией в `WcCapabilityPolicy`; никаких «универсальных shell» capability.
3. Обратимые изменения — через `RegistryService`/`ChangeSet`/`RevertJournal`; необратимые — с `RestorePointGate` (где применимо), явным предупреждением и записью в аудит.
4. Все новые внешние команды — только `ProcessProbe` с `ArgumentList`, фиксированными путями System32 и таймаутами; никаких пользовательских строк в командной строке.
5. Новые файлы — только через `SafeFileOps`; новые пути удаления — через `DeletionPathPolicy` и повторную проверку в агенте.
6. Для каждого шага: unit-тесты на логику/политику, локализация, `.\build.ps1 -SkipPublish`, ручная проверка на одноразовой VM для live-операций.
7. Рискованные функции по умолчанию выключены (feature flag в `AppSettings`), включаются явно.

---

## 1. Этапы и зависимости

```
W0 (clean-room + каркас)
 ├─ W1 Pulse widget ── W2 Process manager
 ├─ W3 Windows Update Center
 ├─ W4 Config profile export/import ── W5 CLI/silent/presets ── W6 Scheduled maintenance + notifications
 ├─ W7 Cleanup packs ── W8 User cleaner import (winapp2-подобный формат) ── W9 Secure wipe
 ├─ W10 Driver Center expansion
 ├─ W11 WinGet install catalog + Store handoff
 ├─ W12 Default apps / folder relocation / Optional Features
 ├─ W13 Extended personalization / context menu / PATH
 ├─ W14 OEM / all-users / sysprep
 └─ W15 DoH / network diagnostics / hardware health
        W16 Localization infrastructure (можно параллельно после W0)
```

**Критический путь:** `W0 → W3 → W4 → W5 → W6`.
**Быстрые победы:** `W1`, `W2`, `W10`, `W11`.
**Высокий риск (только после W0 и VM):** `W6`, `W8`, `W9`, `W12`, `W14`, `W15`.

---

## 2. Пошаговый план

### W0. Clean-room фундамент и каркас новых модулей

- **Идея:** инженерная гигиена; источники идей фиксируем, код не заимствуем.
- **Что меняем:**
  - `docs/CLEANROOM.md`: правила «идея → собственная реализация», список лицензий-ориентиров, запрет копирования.
  - `docs/adr/ADR-0001-windows-center-v2.md` (шаблон ADR для каждого W-пункта).
  - `src/Wc.Core/Systems/` — единый namespace для новых сервисов; общий `IPrivilegedOperation`/DTO-паттерн по образцу `BrokerJobs`.
  - `AppSettings`: `FeatureFlags` (например, `EnableWidget`, `EnableWindowsUpdateWrites`, `EnableSecureWipe`, `EnableOptionalFeatures`, `EnableCli`), все по умолчанию `false` для рискованных.
  - `WcCapabilityPolicy` + тест `Categories` для новых capability (без реализации бизнес-логики).
- **Файлы/модули:** `docs/`, `AGENTS.md`, `src/Wc.Core/Settings/AppSettings.cs`, `src/Wc.Core/Elevation/Broker.cs`, `tests/Wc.Tests/Wave2AuditTests.cs`, новые `tests/Wc.Tests/PlanV2PolicyTests.cs`.
- **Зависимости:** нет.
- **Критерии приёмки:** ADR и clean-room документ есть; сборка/статические проверки зелёные; все новые capability классифицированы fail-closed; feature flags читаются/сохраняются; ни одного файла/строки из чужих репозиториев.

### W1. OptiBox Pulse — виджет нагрузки системы

- **Идея:** постоянный монитор RAM/CPU/диска/сети, как в коммерческих performance-виджетах и Rainmeter-скинах (только идея; код не берём).
- **Что меняем:**
  - `Status/SystemLoadSampler.cs`: `GlobalMemoryStatusEx`, `GetPerformanceInfo` (commit/cached/standby), `GetSystemTimes` (дельты CPU), PDH-счётчики диска/сети; без WMI; опрос 1 с, потокобезопасный снимок.
  - `Status/ProcessSampler.cs`: топ процессов по `WorkingSet64` (честная подпись «рабочий набор»), без убийства процессов.
  - `src/Wc.App/SystemLoadWidget.cs`: три режима — Mini (полоса ОЗУ + CPU + свободно на C:), Compact (макет выше), Expanded (история 60 с, топ-5, пороги).
  - `AppSettings`: `WidgetEnabled`, `WidgetMode`, `WidgetOpacity`, `WidgetPosition`, `WidgetTopMost`, `WidgetHideFullscreen`, `WidgetHotkey`.
  - `MainForm`: пункт трея «Показать виджет», горячая клавиша, сохранение позиции; `UiTheme` для цветов/DPI.
  - Локализация RU/EN, доступность с клавиатуры, `TopMost`, snap к краю, пауза при скрытии.
- **Файлы/модули:** `src/Wc.Core/Status/SystemLoadSampler.cs`, `src/Wc.App/SystemLoadWidget.cs`, `MainForm.cs`, `AppSettings.cs`, `En*.cs`, `tests/Wc.Tests/SystemLoadSamplerTests.cs`, `WidgetTests.cs`.
- **Зависимости:** W0; существующие трей/`UiTheme`.
- **Критерии приёмки:** RAM used/available/cached совпадают с Диспетчером задач в пределах допуска; CPU — по дельте; нагрузка виджета <0,3% CPU; работает без администратора; не течёт при скрытии/закрытии; DPI 125–200%; RU/EN; нет кнопки «ускорить RAM»; тесты порогов/форматирования/сэмплера.

### W2. Менеджер процессов

- **Идея:** process management из Microsoft PC Manager / IObit / Optimizer (идея, не код).
- **Что меняем:**
  - `Status/ProcessService.cs`: список процессов (PID, имя, RAM, CPU-дельты, путь, подпись/статус), защита системных имён, проверка `StartTimeUtc` + имени перед завершением (по образцу `FileLockInspector`), graceful close → kill только по подтверждению.
  - `src/Wc.App/ProcessesDialog.cs` или карточка в «Центре Windows»: поиск, сортировка, топ RAM/CPU, «Открыть Диспетчер задач», «Завершить процесс» с подтверждением.
  - Без новых capability: действия только над процессами своего пользователя, без повышения прав.
- **Файлы/модули:** `Status/ProcessService.cs`, `ProcessesDialog.cs`, `MainForm.SystemCenter.cs`, `En*.cs`, `tests/Wc.Tests/ProcessServiceTests.cs`.
- **Зависимости:** W1 (сэмплер CPU/RAM), существующий `FileLockInspector`.
- **Критерии приёмки:** защищённые процессы (System, csrss, lsass, winlogon, MsMpEng и т.п.) не завершаются; PID-reuse защищён; нет админ-требований; процессы/хэндлы освобождаются; подтверждение и понятный отказ.

### W3. Windows Update Center: установка, пауза, активные часы, repair

- **Идея:** управление обновлениями Windows из WinUtil / Winhance / Win11Debloat; WU repair из Sophia (идеи).
- **Что меняем:**
  - Расширить `Systems/WindowsUpdateService.cs`: поиск обновлений через WUA COM (Software, не драйверы), точное разрешение выбранных UpdateID + revision, установка, reboot-флаги, история, активные часы/пауза (через поддерживаемые параметры или deep link, если Windows не даёт API).
  - Новые capability:
    - `InstallWindowsUpdates` (`IrreversibleMutation`): payload — список выбранных `UpdateId`/revision, `RestorePointGate`, повторный поиск, отказ при EULA/ручном вводе, отчёт по каждому обновлению.
    - `ConfigureWindowsUpdate` (`ReversibleMutation`): только активные часы/пауза через документированные механизмы; если ОС не поддерживает — честный отказ + deep link. Никаких отключений `wuauserv`/политик «навсегда».
  - WU repair: расширить `RunOsRepair` операцией `WuRepair` — `DISM /Online /Cleanup-Image /RestoreHealth` + `SFC /scannow` + очистка кэша обновлений существующим `CleanEngine`; без правки реестра служб.
  - UI: карточка в `MainForm.SystemCenter` — статус, список обновлений с чекбоксами, «Установить выбранные», «Активные часы/пауза», «Проверить/починить компоненты», история.
- **Файлы/модули:** `Systems/WindowsUpdateService.cs`, `Broker.cs`, `AgentHost.cs`, `MainForm.SystemCenter.cs`, `En*.cs`, `tests/Wc.Tests/WindowsUpdateServiceTests.cs`, `PlanV2PolicyTests.cs`.
- **Зависимости:** W0; существующие WUA-паттерны `DriverUpdates`, `RestorePointGate`.
- **Критерии приёмки:** обновления выбираются только явно; повторное разрешение ID+revision; restore point gate; EULA/ручной ввод не обходятся; отчёт по каждому; пауза/часы обратимы или честный handoff; WU-службы не отключаются; live-тест только на VM.

### W4. Профиль конфигурации: экспорт/импорт настроек

- **Идея:** config export/import из Win11Debloat / Winhance / Optimizer templates (идея).
- **Что меняем:**
  - `Settings/ConfigProfile.cs`: версионируемая схема (schema=1) для `AppSettings` (без секретов), выбранных tweaks/правил, feature flags, widget settings, exclusions, update preferences; строгая десериализация, лимит размера, запрет неизвестных полей.
  - `ConfigProfileService`: `Export`, `PreviewImport` (diff: что изменится), `ApplyImport` (только после подтверждения; никаких авто-применений); не включает пароли/токены/пути, которые нельзя переносить.
  - UI: кнопки «Экспорт настроек…», «Импорт с предпросмотром…» в настройках/Центре Windows; файл `.optiboxconfig.json`.
- **Файлы/модули:** `Settings/ConfigProfile.cs`, `ConfigProfileService.cs`, `MainForm.cs`/`SystemCenter`, `tests/Wc.Tests/ConfigProfileTests.cs`.
- **Зависимости:** W0; `ReinstallProfile` как пример безопасного профиля.
- **Критерии приёмки:** экспорт не содержит секретов; импорт не применяет ничего без preview/confirm; битый/чужой файл отклоняется; неизвестные поля запрещены; RU/EN; тесты round-trip/limits/diff.

### W5. CLI, silent-режим и пресеты

- **Идея:** CLI/silent/`-WhatIf`/presets из Win11Debloat, WinUtil, Optimizer (идеи).
- **Что меняем:**
  - `src/Wc.App/Program.cs`: новый verb `--cli` (до WinForms), фиксированные подкоманды: `status`, `scan`, `clean --preset safe|standard`, `updates check`, `drivers inventory`, `config export/import`, `maintenance run`; JSON-вывод, коды возврата, `--what-if`, `--yes` для необратимых.
  - `Cli/CliRunner.cs`: только вызовы существующих сервисов/брокера; никаких произвольных команд; `--preset` — закрытый enum; destructive-операции без `--yes` не выполняются.
  - Пресеты: `safe` (только Temp/кэши low-risk, корзина), `standard` (safe + безопасные проверки), `advanced` (явный список, только с подтверждением).
- **Файлы/модули:** `Program.cs`, `Cli/CliRunner.cs`, `Cli/Presets.cs`, `MainForm` не требуется, `tests/Wc.Tests/CliTests.cs`.
- **Зависимости:** W0, W3, W4, W7/W10 (команды по мере готовности); W6 зависит от W5.
- **Критерии приёмки:** CLI не запускает UI; `--what-if` ничего не меняет; без `--yes` destructive-команды отказывают; JSON стабилен; exit codes документированы; нет shell-инъекций; тесты на пресеты и запрет неизвестных команд.

### W6. Плановое обслуживание в Планировщике Windows + уведомления

- **Идея:** scheduled cleanup tasks с toast из Sophia Script; фоновые уведомления из коммерческих health-monitor'ов.
- **Что меняем:**
  - `Systems/ScheduledMaintenanceService.cs`: создание/удаление задачи только в папке `\OptiBox\`, фиксированное действие `OptiBox.exe --cli maintenance run --preset safe --yes` (или `--scheduled`), без пользовательских аргументов; Task Scheduler COM; удаление задачи при деинсталляции/выключении.
  - `AppSettings`: `ScheduledMaintenanceEnabled`, `ScheduledMaintenanceDays`, `ScheduledMaintenancePreset`, `NotifyLowDisk`, `NotifyUpdates`.
  - Уведомления: tray/toast при низком месте, доступных обновлениях, завершении плановой очистки; без автоматического удаления, если пресет не `safe`.
  - UI: карточка «Автоматизация» — включить/выключить, день/время, пресет, «Проверить сейчас», статус последней задачи.
- **Файлы/модули:** `Systems/ScheduledMaintenanceService.cs`, `MainForm.SystemCenter.cs`, `AppSettings.cs`, `Program.cs`/`Cli`, installer/uninstaller (удаление задачи), `tests/Wc.Tests/ScheduledMaintenanceTests.cs`.
- **Зависимости:** W5 (CLI), W0; существующий автозапуск.
- **Критерии приёмки:** задача создаётся только по явному opt-in; аргументы фиксированы; удаление задачи работает; уведомления не спамят; при выключенном флаге ничего не создаётся; тест на fixed args/cleanup; VM-проверка.

### W7. Cleanup packs: дополнительные системные папки

- **Идея:** дополнительные цели очистки из Sophia (`$WinREAgent`, `$SysReset`, `$Windows.~WS`, `$GetCurrent`, `ESD`, `PerfLogs`) и категории BleachBit/CCleaner (идеи).
- **Что меняем:**
  - `catalog/cleaning.json`: новые правила (по одному на безопасную цель), `defaultSelected:false`, `risk`/`requiresAdmin` по факту; `Windows.old` — **не** прямое удаление, а только размер + handoff в `cleanmgr`.
  - `CatalogValidator`/`DeletionPathPolicy`: разрешить новые пути только точным списком, запрет корней/Windows-поддерева вне whitelist; проверить, что ни одно правило не задевает пользовательские данные.
  - UI: новые правила автоматически появляются в «Правилах очистки»; в «Центре Windows» — подсказки по размерам.
- **Файлы/модули:** `catalog/cleaning.json`, `src/Wc.Core/Catalog/CatalogValidator.cs`, `Clean/DeletionPathPolicy.cs`, `tests/Wc.Tests/CatalogValidatorTests.cs`, `PathPolicyTests.cs`, docs/счётчики.
- **Зависимости:** W0; обновить документацию по количеству записей.
- **Критерии приёмки:** все новые правила `defaultSelected:false`; политика удаления проходит; `Windows.old` не удаляется приложением; предпросмотр показывает пути/размеры; тесты на запрет опасных путей.

### W8. Импорт пользовательских правил (winapp2-подобный формат)

- **Идея:** импорт `winapp2.ini` и пользовательские cleaner definitions из BleachBit (идея; **не включаем чужие правила в поставку**).
- **Что меняем:**
  - `Clean/UserCleanerImportService.cs`: парсер пользовательского файла (секции, `FileKey`, `ExcludeKey`, `DetectOS`), преобразование в `CleanRule` с собственным ID `user.*`, проверка каждого пути через `DeletionPathPolicy`, запрет UNC/`..`/ADS/Windows/корней/переменных вне allowlist; лимит размера/числа правил; карантин невалидных секций.
  - `BrokerJobs.CleanAnalyzePayload`/`CleanExecutePayload`: опциональные `CustomRules` (валидируются в агенте повторно, не доверяем UI); `CleanEngine` уже принимает `CleanRule`.
  - UI: импорт файла → предпросмотр правил → сохранить локально в `%LOCALAPPDATA%\OptiBox\UserCleaners` (SafeFileOps); без предпросмотра не сканировать/не удалять.
- **Файлы/модули:** `Clean/UserCleanerImportService.cs`, `Broker.cs`, `AgentHost.cs`, `CleanEngine`/`SelectRules`, `MainForm.SystemCenter`/Clean page, `tests/Wc.Tests/UserCleanerImportTests.cs`.
- **Зависимости:** W7 (политика/каталог), W0; W9 (secure wipe) не зависит.
- **Критерии приёмки:** синтетические ini-тесты; path traversal/UNC/Windows/ADS отклоняются; чужие правила не поставляются; агент повторно валидирует; лимиты; нет выполнения без preview/confirm.

### W9. Secure wipe: затирание файлов и свободного места

- **Идея:** file shredder / free-space wipe из BleachBit и CCleaner (идея).
- **Что меняем:**
  - `Clean/SecureWipeService.cs`: затирание выбранных файлов (фиксированные паттерны, несколько проходов), затирание свободного места на выбранном томе; честное предупреждение, что на SSD/TRIM это не гарантирует физическое уничтожение.
  - Новая capability `SecureWipe` (`IrreversibleMutation`), payload — список путей/том, только после явного подтверждения; аудит; отмена между файлами; без автоматического запуска.
  - UI: отдельная high-risk карточка в «Центре Windows»/«Очистке», двойное подтверждение, отчёт.
- **Файлы/модули:** `Clean/SecureWipeService.cs`, `Broker.cs`, `AgentHost.cs`, `MainForm.SystemCenter`/Maintenance, `tests/Wc.Tests/SecureWipeTests.cs`.
- **Зависимости:** W0, `SafeDeleter`, `DeletionPathPolicy`; W7/W8 не обязательны.
- **Критерии приёмки:** только явный запуск; пути проверяются политикой; отмена работает; на SSD выводится предупреждение; тест на временном файле; VM-проверка.

### W10. Driver Center: проблемные устройства, DriverStore, восстановление

- **Идея:** Driver Booster/CCleaner Driver Updater + Sophia/Windows DriverStore (идеи; без чужих баз драйверов).
- **Что меняем:**
  - `Systems/DriverInventoryService`: список проблемных устройств (`Win32_PnPEntity.ConfigManagerErrorCode`), версии/даты, INF; чтение DriverStore (`pnputil /enum-drivers` или `Get-WindowsDriver -Online` через агент), размеры.
  - Расширить `ManageDrivers` ops: `ListStore`, `Export`, `DeletePackage`, `RestoreFromBackup` (`pnputil /add-driver <backup>\*.inf /install` только из папки бэкапа), `FirmwareHandoff` (только ссылка/OEM, без прошивки).
  - UI: карточка «Драйверы» — проблемные устройства, топ DriverStore, экспорт, удаление, восстановление, OEM-ссылки.
- **Файлы/модули:** `Systems/WindowsHealthServices.cs`/`DriverInventoryService`, `Broker.cs`, `AgentHost.cs`, `MainForm.SystemCenter`, `tests/Wc.Tests/DriverCenterTests.cs`.
- **Зависимости:** W0, существующий `ExportDrivers`/`DeleteDriverPackage`.
- **Критерии приёмки:** read-only инвентарь; удаление только `oemNN.inf` и только при наличии бэкапа; восстановление из бэкапа; firmware не прошивается; VM-тест с тестовым драйвером.

### W11. WinGet Install Catalog + Store handoff + зависимости/откат

- **Идея:** Install-каталог WinUtil/Winhance, Software Updater CCleaner, Store handoff (идеи).
- **Что меняем:**
  - `catalog/apps-install.json`: собственный курируемый список (ID, название, категория, заметка), без копирования чужих каталогов; строгая валидация.
  - `PackageUpdates`: установка из каталога по точному ID, `SkipDependencies=false` для install-каталога, подтверждение условий, откат версии только если предыдущая версия доступна в каталоге; история уже есть.
  - UI: карточка «Установить программы» в «Центре Windows»/Updates: поиск по каталогу, выбор, установка, прогресс.
  - Store: только deep link `ms-windows-store://downloadsandupdates` + уведомление, без неподдерживаемых API.
- **Файлы/модули:** `catalog/apps-install.json`, `PackageUpdates.cs`, `MainForm.SystemCenter`/Updates, `CatalogStore`/validator, `tests/Wc.Tests/PackageInstallCatalogTests.cs`.
- **Зависимости:** W0; существующий WinGet COM; W4 (история/настройки) желательно.
- **Критерии приёмки:** только ID из каталога; точное разрешение; условия; зависимости включаемы; откат только при доступной версии; Store — handoff; нет произвольных команд.

### W12. Приложения по умолчанию, ассоциации, перенос папок, Optional Features

- **Идея:** Sophia (ассоциации по расширениям, перенос папок), Winhance (Optional Features/Legacy Capabilities), Win11Debloat (personalization) — идеи.
- **Что меняем:**
  - `DefaultAppsService`: чтение текущих ассоциаций (`AssocQueryString`), экспорт в JSON/XML; импорт — только через документированный `DISM /Online /Import-DefaultAppAssociations` (provisioning) или handoff в параметры; **не взламываем UserChoice hash**.
  - `FolderRelocationService`: `SHSetKnownFolderPath` для Desktop/Documents/Downloads/Pictures/Music/Videos; проверка целевой папки (не корень, не Windows, не reparse), журнал before/after, откат.
  - `OptionalFeaturesService`: `DISM /Online /Get-Features` и Enable/Disable только из закрытого allowlist; capability `ManageOptionalFeatures`, restore point gate, явное подтверждение.
  - UI: карточки в «Центре Windows»/«Персонализация».
- **Файлы/модули:** `Systems/DefaultAppsService.cs`, `FolderRelocationService.cs`, `OptionalFeaturesService.cs`, `Broker.cs`, `AgentHost.cs`, `MainForm.SystemCenter`, `tests/Wc.Tests/DefaultAppsTests.cs`, `FolderRelocationTests.cs`.
- **Зависимости:** W0; W3/W4 для профилей; VM для DISM.
- **Критерии приёмки:** UserChoice не взламывается; перенос папок обратим; Optional Features только allowlist + restore point; экспорт ассоциаций корректен; RU/EN.

### W13. Расширенная персонализация, контекстное меню, PATH, UAC/звук/уведомления

- **Идея:** Winhance (Start/обои/локаль/UAC/звук/уведомления), Optimizer (контекстное меню, Run, PATH), Win11Debloat (Start/taskbar/search/effects) — идеи.
- **Что меняем:**
  - `CustomizeService`: безопасные HKCU-настройки — звук/уведомления, Start-меню (рекомендации/плитки), время/регион/локаль (только пользовательские), обои/слайдшоу через `SystemParametersInfo` с откатом.
  - `ContextMenuService`: добавление/удаление собственных пунктов контекстного меню HKCU (`shell` verbs) с журналом и откатом; без правки системных CLSID.
  - `UserPathService`: только пользовательский `PATH` (HKCU\Environment), резервная копия, журнал, запрет пустых/опасных элементов.
  - UAC: **только чтение и handoff в параметры** (никаких автоматических изменений `EnableLUA`/`ConsentPromptBehaviorAdmin` — риск lockout).
- **Файлы/модули:** `CustomizeService.cs`, `ContextMenuService.cs`, `UserPathService.cs`, `Broker.cs`/`AgentHost.cs` (новые capability `ApplyContextMenu`, `SetUserPath`), `MainForm.Customize`/`SystemCenter`, `tests`.
- **Зависимости:** W0; существующий `RegistryService`/`CustomizeService`.
- **Критерии приёмки:** только HKCU; UAC не меняется; PATH/меню откатываются; нет правки системных ключей; тесты на журнал/откат.

### W14. OEM-bloatware, all-users, Sysprep и провижининг

- **Идея:** Win11Debloat (OEM bloatware, all-users, Sysprep), Winhance (unattend/ISO) — идеи; без копирования списков.
- **Что меняем:**
  - `catalog/apps-oem.json`: собственный курируемый список OEM/предустановленных AppX (не копия чужого); `RemoveAllUsers` — capability `RemoveBloatware` расширить payload `AllUsers=true`, строгий allowlist + Store-signature check, только admin.
  - `ProvisioningService`: удаление provisioned-пакетов (`Remove-AppxProvisionedPackage`) для выбранных allowlist-пакетов; Sysprep/audit-режим — только отдельная VM-функция с явным подтверждением, без автоматического запуска.
  - UI: «Приложения» — фильтр «для всех пользователей»/«OEM», отдельная high-risk зона.
- **Файлы/модули:** `catalog/apps-oem.json`, `AppxService.cs`, `Broker.cs`, `AgentHost.cs`, `MainForm.Apps`, `tests/Wc.Tests/OemRemovalTests.cs`.
- **Зависимости:** W0; W5 CLI для Sysprep-сценария; VM.
- **Критерии приёмки:** только allowlist; Store-signature/ProtectedPackages; all-users только admin; Sysprep не запускается без явного флага; тесты на отказ protected/не-Store.

### W15. DoH, сетевая диагностика, SMART/температуры

- **Идея:** Sophia (DNS-over-HTTPS), Optimizer (сетевые tweaks/hardware), IObit/Glary (hardware monitor) — идеи.
- **Что меняем:**
  - `DnsService`: DoH-профили через `netsh dns add encryption`/поддерживаемые параметры (Windows 11), откат; capability `SetDoh` (`ReversibleMutation`), только известные шаблоны.
  - `NetworkDiagnosticsService`: read-only адаптеры, MTU, TCP-соединения, DNS-серверы; сброс сети — только через отдельную capability `ResetNetwork` с подтверждением и предупреждением.
  - `HardwareHealthService`: SMART-прогноз (`MSStorageDriver_FailurePredictStatus`), температуры (`MSAcpi_ThermalZoneTemperature`, если доступно), дисковая активность (PDH); nullable-поля, честное «н/д».
  - UI: карточки в «Центре Windows»/«Сеть и утилиты».
- **Файлы/модули:** `Network/DnsService.cs`, `Network/NetworkDiagnosticsService.cs`, `Status/HardwareHealthService.cs`, `Broker.cs`, `AgentHost.cs`, `MainForm.SystemCenter`, `tests`.
- **Зависимости:** W0, W1 (PDH-сэмплер), VM.
- **Критерии приёмки:** DoH только на поддерживаемой ОС и с откатом; диагностика read-only; сброс сети только явно; датчики nullable и не выдумывают значения; тесты парсинга.

### W16. Инфраструктура локализации

- **Идея:** мультиязычность Optimizer/WinUtil (идея, без копирования переводов).
- **Что меняем:**
  - `Localization`: вынести строки в версионируемые языковые пакеты/таблицы, fallback RU, проверка плейсхолдеров и отсутствия кириллицы в EN; добавить основу для DE/FR без машинного мусора.
  - Не переводить всё сразу; сначала инфраструктура и 1–2 языка после стабилизации строк.
- **Файлы/модули:** `Localization/Loc.cs`, `EnStrings`/`En*.cs`, `tests/Wc.Tests/LocalizationTests.cs`, docs.
- **Зависимости:** W0; после стабилизации UI-строк W1–W15.
- **Критерии приёмки:** нет дубликатов ключей; плейсхолдеры совпадают; fallback работает; тесты зелёные; новые языки не ломают RU/EN.

---

## 3. Порядок выполнения по волнам

### Волна 1 — фундамент и быстрые победы (после W0)
1. **W1** Pulse widget.
2. **W2** Process manager.
3. **W10** Driver Center.
4. **W11** WinGet Install Catalog.
5. **W15** DoH/диагностика/SMART (read-only часть).

### Волна 2 — обновления и автоматизация
6. **W3** Windows Update Center.
7. **W4** Config profile export/import.
8. **W5** CLI/silent/presets.
9. **W6** Scheduled maintenance + notifications.

### Волна 3 — очистка и кастомизация
10. **W7** Cleanup packs.
11. **W8** User cleaner import.
12. **W9** Secure wipe.
13. **W12** Default apps / folder relocation / Optional Features.
14. **W13** Extended personalization / context menu / PATH.

### Волна 4 — корпоративные и языковые
15. **W14** OEM/all-users/Sysprep.
16. **W16** Localization infrastructure.

**Правило остановки волны:** все acceptance criteria выполнены, `.\build.ps1 -SkipPublish` зелёный (кроме ожидаемых live/NonElevated skip), новые рискованные функции по умолчанию выключены, обновлены ADR/документация.

---

## 4. Матрица «идея → источник → наш модуль»

| Идея | Источник идеи | Наш модуль | Не копируем |
|---|---|---|---|
| RAM/CPU/disk widget | Rainmeter-скины, IObit/PC Manager | `SystemLoadWidget`, `SystemLoadSampler` | Код, темы, иконки, тексты |
| Process manager | PC Manager, IObit, Optimizer | `ProcessService`, `ProcessesDialog` | UI/код/списки процессов |
| WU install/pause/history | WinUtil, Winhance, Win11Debloat | `WindowsUpdateService`, `InstallWindowsUpdates` | Скрипты, политики, тексты |
| WU repair | Sophia | `RunOsRepair` (`WuRepair`) | PowerShell-функции |
| Scheduled cleanup + toast | Sophia | `ScheduledMaintenanceService`, CLI | Скрипты, задачи, тексты |
| Config export/import | Win11Debloat, Winhance, Optimizer | `ConfigProfileService` | Схемы/JSON-файлы |
| CLI/silent/presets | Win11Debloat, WinUtil, Optimizer | `CliRunner`, `Presets` | Скрипты/команды |
| Extra cleanup dirs | Sophia, BleachBit, CCleaner | `cleaning.json`, `DeletionPathPolicy` | Списки правил/пути как есть |
| winapp2-подобный импорт | BleachBit | `UserCleanerImportService` | Чужие cleaners/ini |
| Secure wipe | BleachBit, CCleaner | `SecureWipeService` | Код/алгоритмы/тексты |
| Driver inventory/OEM/DriverStore | CCleaner, IObit, Sophia | `DriverInventoryService`, `ManageDrivers` | Базы драйверов, скрипты |
| Install catalog/Store handoff | WinUtil, Winhance, CCleaner | `apps-install.json`, `PackageUpdates` | Каталоги/иконки/описания |
| Default apps/folder relocation/Optional Features | Sophia, Winhance, Win11Debloat | `DefaultAppsService`, `FolderRelocationService`, `OptionalFeaturesService` | Скрипты/XML/списки |
| Context menu/PATH/Start/time/region | Optimizer, Winhance, Win11Debloat | `ContextMenuService`, `UserPathService`, `CustomizeService` | Код/ключи/тексты |
| OEM/all-users/Sysprep | Win11Debloat, Winhance | `apps-oem.json`, `AppxService`, `ProvisioningService` | Списки OEM-приложений |
| DoH/network/hardware health | Sophia, Optimizer, IObit | `DnsService`, `NetworkDiagnosticsService`, `HardwareHealthService` | Скрипты/команды |
| i18n infrastructure | Optimizer/WinUtil (как идея) | `Localization` | Переводы/строки |

---

## 5. Сквозные критерии приёмки всей программы

1. **Clean-room:** ни одного файла/фрагмента/строки/правила из чужих репозиториев; в ADR указан только источник идеи.
2. **Безопасность:** новые привилегированные операции — только закрытые capability; ни одной «универсальной команды»; все destructive-действия с подтверждением/restore point/аудитом.
3. **Обратимость:** всё, что можно откатить, — в журнале; необратимое — явно помечено и не включено по умолчанию.
4. **Тесты:** unit-тесты на политику/парсинг/форматирование/откат; live-тесты только на одноразовой VM; `.\build.ps1 -SkipPublish` без новых предупреждений.
5. **UX:** стандартный режим не перегружается; опасные функции — только в расширенном/с подтверждением; RU/EN; DPI 125–200%; клавиатурная доступность.
6. **Документация:** обновлены `README.ru.md`, `docs/TECHNICAL.md`, `AGENTS.md`, `FEATURE_GAP_ANALYSIS.md`/`IMPLEMENTATION_PLAN_V2.md`, счётчики каталогов/тестов.
7. **Отсутствие регрессий:** существующие 843+ теста и 54 статические проверки остаются зелёными (кроме ожидаемых `[LiveFact]`/`[NonElevatedFact]` и sandbox-ограничений).
