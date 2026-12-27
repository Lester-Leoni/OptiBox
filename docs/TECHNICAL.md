# OptiBox — Техническая документация (`3.0.0-alpha18`)

> **Актуальный репозиторий:** `https://github.com/Lester-Leoni/OptiBox` (ветка `main`)  
> **Точка входа для агента:** [AGENTS.md](../AGENTS.md) · **Пофайловая карта модулей:** [КАРТА_ПРОЕКТА.md](../КАРТА_ПРОЕКТА.md)

---

[Повторный аудит 19 пунктов и пять оптимизаций](REAUDIT_19.md). Действующие правила переноса, импорта и фоновой работы описаны в конце документа.

## 1. Общая архитектура и стек

- **Платформа:** Windows 10 (2004 / build `19041`+) и Windows 11, `win-x64`.
- **Рантайм:** .NET 10 (`global.json`: SDK `10.0.404`, `rollForward: latestPatch`).
  - `src/Wc.Core` (`132` `.cs` файла) — ядро логики и безопасности (`net10.0-windows10.0.19041.0`; неиспользуемый `DeleteProbe.cs` удалён).
  - `src/Wc.Agent` (`1` `.cs` файл) — dev/test-хост для запуска `AgentHost` (`net10.0-windows10.0.19041.0`).
  - `src/Wc.App` (`53` `.cs` файла: `50` в корне + `3` в `Cli/`) — WinForms UI (`OptiBox.exe`, `net10.0-windows10.0.26100.0`, `PerMonitorV2`, single-file EXE, Obsidian Telemetry / Daylight Precision UI).
  - `tests/Wc.Tests` (`74` файла `.cs`) — xUnit, `1232` теста. В обычной сессии `1222` проходят офлайн, ещё `10` требуют `[LiveFact]` на одноразовой VM.
- **Единый бинарник:** публикуется только `OptiBox.exe` (`app.manifest` → `asInvoker`). При необходимости повышенных прав UI запускает собственный образ с флагом `--agent` через UAC (`Broker` → `AgentHost`).

```mermaid
flowchart LR
    UI["OptiBox.exe (UI, asInvoker)"] -->|"Named Pipe + ParentSecret + SHA-256"| Agent["OptiBox.exe --agent (Elevated)"]
    Agent --> Policy["WcCapabilityPolicy (45 ops)"]
    Policy --> Prim["Primitives (Registry / Service / Task / AppX)"]
    Policy --> Clean["CleanEngine + SafeDeleter + WindowsRecycler"]
    Policy --> Tools["DNS / Hosts / USB Eject / WSL Update / DISM"]
    Prim --> Journal["RevertJournal (DPAPI + HMAC-SHA256)"]
    Clean --> Audit["Write-Ahead Audit (deletion-audit.jsonl)"]
    Catalog["Embedded catalog/*.json (240 rule entries in 5 catalogs)"] --> UI
    Catalog --> Agent
```

---

## 2. Разделение привилегий и протокол брокера

Файлы: `src/Wc.App/app.manifest`, `src/Wc.Core/Elevation/{Broker.cs,AgentHost.cs,PipeBrokerProtocol.cs,ProgressFile.cs}`.

1. **Изоляция UI:** `OptiBox.exe` всегда стартует как `asInvoker` и никогда не требует прав администратора при открытии.
2. **Транспорт:** Named Pipe (`maxNumberOfServerInstances: 1`) с ACL: текущий пользователь (`ReadWrite`), `SYSTEM` и `Administrators` (`FullControl`).
3. **Проверка подлинности:**
   - Взаимная сверка PID через `GetNamedPipeClientProcessId` / `GetNamedPipeServerProcessId`.
   - Одноразовый 128-битный `ParentSecret`, проверяемый в constant-time (`AgentHost.ConstantTimeEquals` → `CryptographicOperations.FixedTimeEquals`).
   - Проверка SHA-256 JSON-пакета заданий до десериализации.
   - В production-режиме (`CallerBindingRequired() == true`) legacy-режим `--session` отклоняется (код `2` после проверки `CallerIsLegitUi`, которая возвращает `5` для чужого процесса).
4. **Контекст пользователя:** `Platform/UserContext.cs` перенаправляет операции над `HKCU` и профилем на вызывающего пользователя, если UAC выполнен под другой учётной записью администратора.
5. **Закрытый контракт `WcCapability` (`45` операций, историческое ядро ниже — 27; полный список в `Broker.cs` и `--cli contract`):**

| Категория | Возможности | При битом ключе журнала |
|---|---|---|
| `ReadOnly` (5) | `PlanCatalogEntry`, `CleanAnalyze`, `ListBloatware`, `RestorePoints`, `JournalIntegrity` | Разрешены |
| `JournalRepair` (1) | `RepairJournal` | Разрешена |
| `Protective` (1) | `CreateRestorePoint` | Заблокирована |
| `ReversibleMutation` (9) | `ApplyCatalogEntry`, `ApplyCatalogBatch`, `RevertLastSession`, `RevertSession`, `SetStartupEntry`, `SetDns`, `EditHosts`, `SetStartupTask`, `ApplyCustomizations` | Заблокированы |
| `IrreversibleMutation` (11) | `CleanExecute`, `RemoveBloatware`, `EmptyRecycleBin`, `FlushDns`, `DeleteRestorePoint` (удаление отключено), `ComponentCleanup`, `InstallDriverUpdates`, `EnableDefenderRealtime`, `DisableDefenderRealtime`, `WslUpdate`, `ForceEjectDrive` | Заблокированы |

Неизвестная возможность классифицируется fail-closed как `IrreversibleMutation` и отклоняется в `AgentHost.ExecuteJob`.

---

## 3. Единые точки записи, обратимость и журнал

Файлы: `src/Wc.Core/Primitives/*`, `src/Wc.Core/Changes/*`, `src/Wc.Core/Journal/*`, `src/Wc.Core/Apply/*`.

- **Инвариант `ChangeSet`:** каждая применённая операция `ChangeKind.Change` обязана иметь `IRevertStep`.
- **Паттерн записи ОС:** `snapshot before → skip (no-op / safe refusal) → write → read-back verify → emit Change`.
- **Документированные исключения вне `Primitives/`:**
  1. `Settings/MaintenanceReminder.cs` — переключатель автозапуска `HKCU\...\Run\OptiBox`.
  2. `Customize/CustomizeService.cs` — `CleanupEmptyRegistryBranch` (удаление пустых оболочек ключей глубиной до 2 только при `remove && string.IsNullOrEmpty(b.Name) && ch.Kind == ChangeKind.Change`).
- **Журнал (`RevertJournal`):**
  - Шифрование DPAPI (`CurrentUser`) + encrypt-then-MAC (`HMAC-SHA256`, проверка через `FixedTimeEquals`).
  - Ключ `journal.key` хранится в `C:\ProgramData\OptiBox` с защищённым Admin-only DACL; повреждённый/подменённый ключ никогда не перезаписывается — блокируются все не-read-only задания до `RepairJournal`.
  - Конфликт-чувствительный откат: перед возвратом `before` живое состояние сравнивается с `before` и `after`; внешние правки маркируются как `Conflict`.
  - `PrivacyDriftService` повторно сверяет ранее применённые правила приватности с живым состоянием ОС (после обновлений Windows).
  - `JournalRepair` проверяет reparse points на пользовательском `journalDir` и на каждом переносимом файле (`overwrite: false`).

---

## 4. Файловая безопасность, очистка и внешние процессы

Файлы: `src/Wc.Core/Platform/SafeFileOps.cs`, `ProcessProbe.cs`, `src/Wc.Core/Clean/*`.

- **`SafeFileOps`:**
  - `IsReparsePoint` — fail-closed (при неожиданных ошибках I/O/доступа возвращает `true`; `FileNotFound`/`DirectoryNotFound` → `false`).
  - `EnsureSafeDirectory` — проверяет **все существующие родительские сегменты** до вызова `Directory.CreateDirectory`.
  - Запись/добавление без следования по symlink/junction и защита от hardlink (`nNumberOfLinks == 1`, `FILE_FLAG_OPEN_REPARSE_POINT`).
  - `AppendLineNoFollowCore` — атомарный `CreateNew` с переходом к append при `ERROR_FILE_EXISTS` (без TOCTOU-перезаписи).
  - `AppendLineRotated` — проверка `VerifyExistingTargetSafe` на всех ротируемых файлах.
- **`ProcessProbe`:** единый таймаут на stdout EOF, stderr EOF и `WaitForExitAsync` (плюс перегрузка с `ArgumentList` и `environment`). Используется в `AgentHost.JobFlushDns`, `AppxService` (`$env:WC_PKG`), `RegistryBackupService` (`reg.exe`), `DnsService`, `DefenderControl`.
- **Двухфазная очистка (`Analyze → Clean`):**
  - `DeletionPathPolicy`: запрещает корни томов, UNC, `\\?\`, управляющие символы (`< 0x20`), 8.3 имена, ADS (`:`) и `C:\Windows` (кроме явного белого списка: `SoftwareDistribution\Download`, `Temp`, `SystemTemp`, `ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache`).
  - `ScanPlanCrypto`: планы шифруются AES-256-GCM с HKDF-SHA256 и AAD `(sessionId, targetUserSid)`.
  - `FileScanner`: ручной стек без следования по `ReparsePoint`, учёт `minAgeDays` и лимита 250k.
  - `SafeDeleter`: write-ahead `intent` в `deletion-audit.jsonl` перед перманентным удалением; повторная сверка идентичности (`FILE_ID_INFO`, `CreationTime`, `nNumberOfLinks == 1`, `FinalPathOf`).
  - `WindowsRecycler`: перенос в корзину Windows без автоматического отката на перманентное удаление.

---

## 5. Платформенные, сетевые и диагностические модули

| Модуль | Назначение | Ключевые гарантии |
|---|---|---|
| `Platform/UsbDriveService.cs` | Безопасное и принудительное (UAC) извлечение USB | Защита тома ОС и `PhysicalDiskNumber`; привязка к `UsbDeviceIdentity`; блокировка всех разделов до размонтирования; `AllowAndEjectMedia()` вызывается только после размонтирования всех томов |
| `Platform/FileLockInspector.cs` | Поиск процессов, удерживающих файл/папку (Restart Manager) | Fail-closed при `StartTimeUtc == DateTime.MinValue`; повторная сверка имени и времени запуска перед `Kill`; защита системных процессов и процессов Defender/servicing |
| `Platform/WslService.cs` | Статус, перенос, экспорт `.tar`, остановка и обновление WSL2 | Только `ArgumentList`, строгая валидация имени дистрибутива, экспорт через `.tmp` с проверкой `TarReader` |
| `Network/DnsService.cs` | Пресеты DNS + откат + пинг | `ArgumentList` через `ProcessProbe`, контроль вторичных DNS и ошибок IPv6 |
| `Network/HostsService.cs` | Атомарная правка и сброс `hosts` | Лимит `MaxHostsFileBytes` в `Read` и `Apply`, чтение через `OpenLocalRead`, запрет IPv6 `%` zone ID, восстановление `ReadOnly` при сбое |
| `Network/PortInspector.cs` | Read-only снимок TCP/UDP портов | Без прав администратора; нормализация IPv4-mapped IPv6 `::ffff:127.0.0.1` |
| `Status/DuplicateFinder.cs` | Read-only поиск дубликатов (size → 4 KB → SHA-256) | Проверка предков на reparse points, пропуск `$Recycle.Bin` / `System Volume Information`, лимиты, отменяемый `IncrementalHash`, сверка `fs.Length` |
| `Status/SystemSecurityProbe.cs` | Read-only снимок Secure Boot, HVCI, Tamper, TRIM, `hiberfil.sys`, `Windows.old` | Nullable поля (`long? HiberfilBytes`, `bool? WindowsOldPresent`) без маскировки ошибок доступа под «отсутствует» |
| `Status/SelfCheck.cs` | Сводка самодиагностики | `CollectedUtc = DateTime.UtcNow`, безопасное чтение хвоста логов через `OpenLocalRead` |
| `Startup/StartupInventory.cs` | Инвентарь автозапуска и офлайн-проверка подписей | Ленивый фон + кэш в UI; SHA-256 `CryptCATAdminAcquireContext2` (с fallback), проверка атрибутов/reparse/cloud, `WTD_CACHE_ONLY_URL_RETRIEVAL` |
| `Safety/RestorePointService.cs` | Создание и просмотр точек восстановления | `-EncodedCommand` + `$env:WC_DESC`, async drain stdout/stderr, без `%TEMP%` файлов; удаление точек восстановления отключено навсегда |

---

## 6. Слой каталогов и локализация

Файлы: `catalog/*.json`, `catalog/i18n/en.json`, `catalog/SCHEMA.md`, `src/Wc.Core/Catalog/*`, `src/Wc.Core/Localization/*`.

- **Текущий состав:** `240` записей правил в **5** rule-каталогах (`privacy.json`: `61`, `cleaning.json`: `81`, `apps.json`: `32` + `40` `protectedPackages`, `apps-install.json`: `48`, `apps-oem.json`: `18`) + `i18n/en.json` (`174` перевода заголовков и `13` групп основных каталогов). Build-гейт `--validate-catalogs` выводит `6 file(s), 240 entries` (5 rule-файлов + `en.json`).
- **Инварианты:**
  - `defaultSelected: false` для всех `174` записей трёх основных каталогов (`privacy`/`cleaning`/`apps`); закрытые списки `apps-install`/`apps-oem` имеют собственную схему без предвыбора.
  - Строгая десериализация `CatalogJson.Strict` (`UnmappedMemberHandling = Disallow`, запрет комментариев и висячих запятых), включая `InstallCatalogStore` и `OemCatalogStore`.
  - В рантайме используются только **встроенные** в бинарник копии каталогов.
  - `CatalogValidator` проверяет все 5 rule-каталогов и `en.json`: глобальную уникальность ID (включая межфайловую с install/OEM), уникальность `WingetId` и `OemCatalog.Package`, `protectedPackages`, отсутствие `..` в задачах, запрет управляющих символов (`< 0x20`) и `:`, `SensitiveName`, покрытие `174` заголовков и `13` групп в `en.json` без кириллицы.
  - Внешняя база `_kudu_review/` (`.gitignore`) хранится только как справочник для исторического генератора `tools/gen-cleaning.ps1` (закрытого флагом `-AllowHistoricalRun`).

---

## 7. Архитектура UI (`src/Wc.App/`)

- **Тема и шрифты (`UiTheme.cs`):** дизайн-система **Obsidian Telemetry (Dark)** / **Daylight Precision (Light)**; 20 пар `ThemeColor` со строго уникальными hex-ключами (0 коллизий со статическими цветами, все 11 WCAG AA проверок проходят); единые радиусы (`RadiusChip=8`, `RadiusControl=10`, `RadiusCard=14`, `RadiusHero=16`, `RadiusWidget=18`), `EdgeHighlight` (`1px` рамка); шрифтовая фабрика `Segoe UI Variable Display/Text` и `Cascadia Mono` с fallback на `Segoe UI` / `Consolas`. Общие шрифты никогда не диспозятся.
- **DWM-подложка (`WindowBackdrop.cs`):** Windows 11 скругления углов (`build >= 22000`) и `Mica` (`build >= 22621`) для основных окон, безопасный fallback на Win10 (`19041+`) и `HighContrast`.
- **Графика и круговые шкалы (`WcIcons.cs`, `WcRingGauge.cs`):** векторные GDI+ иконки `WcIcons.cs` (все `GraphicsPath` освобождаются через `using`/хелперы); единый `WcRingGauge` (сегментированное 360°-кольцо с локальным мягким свечением и опциональным внутренним `Commit`, плюс скруглённая 240°-дуга и 260 мс ease-out интерполяция); старый `WcDiskGauge.cs` удалён; в owner-drawn контролах `g.Clear(...)` вызывается до `SmoothingMode.AntiAlias`; `FoldedCorner` отключён.
- **Навигация, `Ctrl+K` и виджет Pulse:** сгруппированный сайдбар (`МОНИТОР`, `ОЧИСТКА`, `СИСТЕМА`, `АУДИТ`), командная строка `WcCommandTrigger` + оверлей `CommandPaletteDialog.cs` (`Ctrl+K`), кнопки `Виджет` и `В трей` в шапке (бейдж `asInvoker` убран). В простом режиме открывается «Обслуживание», в расширенном — сразу «Система» (KPI-кольца: `ОЗУ` → `Вирт. память (Commit)` → `ЦП`); последний режим сохраняется в `OnFormClosing`. Виджет `SystemLoadWidget` показывает 3 карточки-кольца (`ОЗУ` → потребители памяти, `Commit` → `taskmgr.exe`, `ЦП` → «Система»), кнопки `—`/`□` (`Mini` ↔ `Compact`/`Expanded`) и `×` (закрытие; завершает OptiBox при скрытом главном окне и выключенном `MinimizeToTray`), поддерживает `ApplyTheme()` и остаётся работать в трее при закрытии главного окна.
- **Локализация:** все русские строки в UI обёрнуты в `Loc.Tr(...)` с парными переводами в `En*.cs` (включая `EnRedesign.cs`; проверяет `LocalizationTests`).
- **Асинхронность:** `async void` точки входа обёрнуты в `try/catch`; `OnUi` проверяет `IsHandleCreated` и гонки закрытия; `RefreshDnsAdapters()` и `RefreshHostsList()` в `MainForm.Tools.cs` выполняются в `Task.Run`; `BuildDuplicatesCard` и `StartupOverview` поддерживают отмену / ленивый фон; тёмные скроллбары `ApplyDarkScrollbars` и `EnableHeadersVisualStyles = false` применяются ко всем таблицам. Нижняя плашка перезагрузки на дашборде отображается только после реального изменения системы через OptiBox (`_sessionModifiedSystem` по `WcCapabilityPolicy.Categories`).

---

## 8. Сборка, проверки, CI и откаты

```powershell
# Безопасная офлайн-проверка (CI и рабочая машина)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipPublish

# Публикация тестируемого пакета (app\OptiBox.exe + dist\OptiBox-3.0.0-alpha18-deploy-TEST.zip)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# Портативный self-contained пакет + dev-подпись (для тестовой VM)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Portable -Sign

# Быстрый целевой набор тестов безопасности и каталогов
dotnet test .\tests\Wc.Tests\Wc.Tests.csproj -c Release --nologo --filter "CatalogValidatorTests|CatalogTextTests|LocalizationTests|SecurityHardeningTests|PortAndDuplicateTests|SystemSecurityProbeTests"
```

- **GitHub Actions CI (`.github/workflows/ci.yml`):** запускает `.\build.ps1 -SkipPublish` на `windows-latest` для `main` и `master` (`permissions: contents: read`), затем проверяет `dotnet list package --vulnerable --include-transitive --format json` с падением job при найденных уязвимостях. NuGet lock-файлы включены (`RestorePackagesWithLockFile`, сборка с `RestoreLockedMode=true`), `TreatWarningsAsErrors=true`. На elevated-раннерах 10 тестов с `[NonElevatedFact]` / Display-ограничением ожидаемо пропускаются (`$expectedNonElevatedSkips` в `build.ps1`) — для их фактического прогона нужен non-elevated терминал.
- Обычная сборка использует `packages.lock.json`. Публикация `deploy` и `portable` задаёт `NuGetLockFilePath=packages.publish.lock.json` отдельно для каждого проекта `Wc.App` и `Wc.Core`. Оба режима требуют `RestoreLockedMode=true`. NuGet добавляет в граф публикации цели `win-x64` и `Microsoft.NET.ILLink.Tasks` (10.0.16 при SDK 10.0.405). При изменении SDK или зависимостей пересмотреть оба графа. Все lock-файлы входят в `sourceSha256`.
- `Open-PackageInput` допускает параллельное чтение файлов. Только при кодах Windows 32 и 33 повторяет открытие до 40 раз с интервалом 250 мс. `New-DeploymentZip` записывает файлы потоком через `ZipArchive`. `Assert-Package` проверяет состав и каждый SHA-256 до замены результатов. Сценарий `tests/BuildPackaging.Tests.ps1` запускается из `build.ps1` вместе с офлайн-проверками. Он моделирует параллельное чтение, неверный хеш и два варианта блокировки файла.
- **Упаковка и подпись:** `setup.ps1` (pre-elevation проверка с `Format-QuotedArgs` и полным путём System32 `powershell.exe`) → `install.ps1` (Admin-only ACL, без модификации хранилища сертификатов и без удаления неизвестных файлов). Неподписанные/dev-артефакты всегда маркируются `-TEST.zip`.
- **Точки отката на GitHub:**
  - `pre-audit-remediation` (`9d63c85`) — состояние до волн исправлений A–D.
  - `v3.0.0-alpha18-audit-fix` (`1819ff8`) — состояние после волн A–D, добавления лицензии FluentCleaner и синхронизации CI с `origin/main`.
  - Вся история старого публичного снимка (`57315c8` → `529c341`) также сохранена внутри графа `main`.

---

## 9. Открытые проверки только для одноразовой Windows VM

- Проверка реальных подкаталогов CEF для Steam (`htmlcache`), Epic (`webcache*`), Battle.net (`BrowserCache`) и GOG (`webcache`) — сейчас консервативно стоят `risk: "medium"` и честные `evidence`.
- Прогон `install.ps1` / `setup.ps1` (включая пути с пробелами и `-Uninstall`) и проверка UAC-диалогов.
- Проверка `$env:WC_RUN_LIVE_TESTS = '1'` (`[LiveFact]` тесты: реестр, службы, задачи, flush DNS, откат старой сессии).
- Проверка принудительного извлечения составного USB-диска, экспорта WSL `.tar` с отменой и ручного создания точки восстановления.
- Визуальная приёмка при масштабировании 125%–200%, переключении RU/EN и тёмной/светлой тем.

---

## План v2 (W0–W16)

Архитектурные решения: `docs/adr/ADR-0001..0017`, правила clean-room: `docs/CLEANROOM.md`.

- **Виджет и процессы (W1–W2, v3 S2):** `Status/SystemLoadSampler.cs` (Win32 memory/CPU, без WMI; там же `ProcessService` с защитой образов, перепроверкой PID/имени/StartTime, сортировкой `ProcessSortOrder.PrivateBytes` и `CloseGracefully` через `IGracefulProcess` без `Kill` — только `CloseMainWindow` + `WaitForExit`), `src/Wc.App/SystemLoadWidget.cs` (три режима, Ctrl+Alt+O, позиция в `AppSettings.Widget`, bar/donut ОЗУ и полоса Commit, drill-down по клику на ОЗУ), `src/Wc.App/RamConsumersDialog.cs` (топ-50 по частной памяти, фоновое обновление только при `Visible`, мягкое закрытие с подтверждением), `Status/RamDisplayModel.cs` (двухсегментная композиция ОЗУ `Used+Free=100`, пороги RAM/Commit, пресеты `WidgetDisplayPresets`), `Status/ThresholdAlertTracker.cs` (гистерезис 10 с / re-arm / cooldown 10 мин → opt-in balloon в `MainForm`), `Status/ProcessSampler.cs` (CPU-дельты и подпись через `WinVerifyTrust` — несамостоятельная метка «Microsoft» по одному Subject не выставляется).
- **Статус этапа S11 (живая VM-приёмка НЕ выполнена на хосте владельца):** подготовлены офлайн-артефакты для одноразовой изолированной Windows VM: ранбук `docs/VM_ACCEPTANCE_V3.md` (`VM-1..VM-15`, снапшоты №1/№2 с/без .NET 10 Desktop Runtime, два тома `C:`/`D:`, правила хранения `TestResults/v3-vm/`), консольный синтетический установщик `tools/VmAcceptance/TestV3Installer/` (сценарий VM-13 с `/cleanup-test` и `/full-clean`, отдельный `csproj` вне `build.ps1`/`app`/`dist`) и проверочный скрипт `tools/VmAcceptance/Invoke-OptiBoxVmChecks.ps1` (UTF-8 BOM, гейт `-IAmOnDisposableVm`, по умолчанию только чтение и read-only CLI smoke через `ProcessStartInfo`; `-RunOfflineBuild` и `-RunLiveTests` — только внутри VM). В `InstallSnapshotCapture.FixedRoots()` добавлен `user-start` (`SpecialFolder.Programs`, `Kind="shortcuts"`), чтобы ярлыки per-user «Пуска» попадали в diff как новые файлы и не становились папками очистки (+2 теста на этапе S11). До фактического Pass всех `VM-1..VM-15` и итогового коммита плана §11.3 модули, записывающие в ОС, считаются проверенными только офлайн. `docs/TECHNICAL.md` раздел результатов VM должен заполняться только реальными числами и сборками VM, без приватных путей владельца.
- **Облачный след места и шаблон языковых пакетов (v3 S10):** `Systems/CloudFootprintService.cs` (`CloudFootprintAnalyzer`) — read-only анализатор `SyncRoot` из `HKCU\...\SyncRootManager` (только `REG_SZ`/`REG_EXPAND_SZ`, фильтр `IsValidSyncRootPath` вне Windows/корня тома/всего профиля/UNC/`..`, максимум 32) или ручного выбора с проверкой `ContainsCloudAttributes`. Ключевая особенность: для чтения облачных файлов в списке используется `AttributesToSkip = 0` (иначе `FILE_ATTRIBUTE_REPARSE_POINT = 0x400` скрыл бы все заглушки OneDrive), но **файловые потоки не открываются вообще** — читаются только `Attributes` и `Length` из индекса каталога NTFS, поэтому гидратация невозможна. `ClassifyCloudFile` по сырому `int`: `Offline` → `OfflineAttribute`; reparse+recall-биты (`0x00400000`/`0x00040000`) → `CloudPlaceholder`; reparse без recall → `LocalCloudFile` только внутри SyncRoot, иначе `UnknownReparse` (пропуск); остальные внутри SyncRoot → `LocalCloudFile`, снаружи → `Normal`. Папки-reparse не обходятся никогда, `MaxDepth=12`, `MaxCloudFiles=200000`, `ct` в цикле; `WalkModel` — чистый модельный обход для тестов. `CloudFootprintDialog` показывает `≈` оценку локально доступного объёма и логический объём «только в облаке» с топ-30 и передаёт одну выбранную строку в Проводник (`/select,`) с инструкцией «Освободить место» — без удаления из облака. `LanguagePacks` дополнен чистыми `BuildTranslationTemplate` (`code`/`displayName`/`version`/`map`, ID `zz`), `TryParsePackJson` (≤2 МБ, `Disallow` неизвестных полей, `SafePackId` и те же правила `Validate` с плейсхолдерами и кириллицей), `ValidatePackForInstall` (запрет замены `en`), `TryLoadPackFile` (не reparse, абсолютный путь, `OpenLocalRead`) и `CoverageOf` без изменения статического `Registry`. `MainForm.LanguageTools.cs` в Настройках экспортирует шаблон (`SafeFileOps`) и проверяет пакет с отчётом покрытия, **не переключая язык UI** (переключатель остаётся RU/EN). ADR-0027.
- **Карта диска и сводка сбоев (v3 S9):** `Status/TreemapLayout.cs` — чистый slice-and-dice в целых пикселях без `RectangleF` округления ширины (точная сумма площадей и нулевые пересечения, `maxDepthItems` с агрегацией остатка). `DiskUsageService.ReadTree` строит 2 уровня с виртуальными узлами `Остальные папки (M)` (`IsSyntheticAggregate=true`, без Path и без действий удаления/открытия) и флагом `Truncated` от `MeasureTracked`. `DiskMapDialog` (`DiskMapDialog.cs`) рисует только цвета/производные `UiTheme`, сканирует в `Task.Run` с отменой при закрытии и `seq`, очищает только через `CustomFolderCleanService` (`DeletionPathPolicy` отклоняет `Downloads`/`Documents`/Windows с выводом причины) и `CleanEngine` (`Recycle`). `Systems/ReliabilitySummaryService.cs` — `Get-WinEvent` Level 1,2 за 7 дней до 200 строк с усечением текста до 240 символов на стороне PS, раздельный `MinidumpFolderAccessible` и nullable счётчики дампов (никакого «0» при отсутствии доступа), чистый парсер и нейтральный `ReliabilityClassifier` (BugCheck, WHEA, Kernel-Power 41, диск) с группировкой повторов `GroupTopEvents`; UI `ReliabilitySummaryDialog` запускается кнопкой на странице «Диагностика» (read-only, никакой очистки логов/дампов). ADR-0026.
- **CLI-контракт, одноразовые токены и Agent Skill (v3 S8):** `Elevation/CapabilityContractCatalog.cs` описывает все 45 `WcCapability` (категории берутся напрямую из `WcCapabilityPolicy.Categories`; примеры `Op` синхронизированы с константами `BrokerOperationSets`, используемыми в switch `JobOsRepair`). В CLI единая таблица `VerbOptionKeys` делится между валидатором и `CliContract` (`src/Wc.App/Cli/`); добавлены `contract`, `journal list`, `repair status` и `drivers export --out <dir> --yes` (чистый guard до брокера, `needs_confirmation` без `--yes` с exit 2). Поле `status` добавлено к ответам (`ok`/`failed`/`partial`/`needs_confirmation`/`token_required`/`token_invalid`/`usage_error`), exit codes `0/1/2/3` не переопределены. `Settings/CliConfirmationService.cs`: `--request-token` выдаёт `requestHash` без запуска очистки; GUI в секции «Агентский доступ» показывает описание из тех же параметров и выдаёт 32-байтовый токен один раз (5 минут, одно использование, DPAPI-хранилище только SHA-256 токена через `SafeFileOps` под мьютексом `Local\OptiBox.AgentTokens`, любые ошибки хранилища — fail-closed). Реальная граница привилегий остаётся UAC и закрытый брокер. Официальный MIT-скилл в `skills/optibox-maintenance/` хранится только в репозитории; ручное копирование описано в README. ADR-0025.
- **Снимок установки и Win32-остатки (v3 S7):** `Applications/InstallSnapshotService.cs` (фиксированные корни Program Files x64/x86, AppData roaming/local только по подпапкам с минимальным шум-фильтром, общие ярлыки `.lnk`; набор `Dirs` обязателен — кандидаты на очистку только целые новые верхние папки `after.Dirs - before.Dirs` со схлопыванием вложенных; файлы в старых общих папках только read-only; лимит 400 000 и флаг `IsIncompleteSnapshot`; `Uninstall` read-only из HKLM64/32 и HKCU, `UninstallString` никогда не выполняется — только строгий `{GUID}` → `msiexec /x` или `control.exe appwiz.cpl`). Слежение дерева процессов — Toolhelp через `NativeProcess.SnapshotProcessTree` (SafeHandle), чистые `ProcessTreeMath.StepTrackedPids`/`ComputeDescendantSet` и 10-секундная стабилизация. Сохранение до 20 сессий в `%LOCALAPPDATA%\OptiBox\InstallSnapshots` через `SafeFileOps` (≤64 МБ, строгие 32-hex имена, повторное открытие из UI). Новая ветка `SanitizeRule` `user.clean.installleftover.` принимает только литеральные локальные пути вне `Windows` с `MinAgeDays=0` и повторно проверяется агентом; очистка — elevated `CleanAnalyze`→предпросмотр→`CleanExecute` строго `Mode="Recycle"` с `CustomRules` и `ScanSessionId`. Флаг `EnableInstallSnapshot` выключен по умолчанию; `LeftoverChangeGuard` защищает более новые пользовательские файлы от авто-выбора. ADR-0024.
- **Фокус-сессия (v3 S6):** `Systems/FocusSessionService.cs` (`FocusSessionManifest` + строгий `FocusSessionStore` через `SafeFileOps` с лимитом 256 КБ, `UnmappedMemberHandling.Disallow` и запретом повторного запуска интерпретаторов/аргументов; `FocusSessionPlanner` — только не-Microsoft незащищённые задачи, уже отключённые никогда не пере-включаются; `FocusRestorePlanner` — конфликт-чувствительный возврат питания: ручная смена на третий план уважается; `FocusAppRelauncher` — `.exe` без аргументов). Флаг `EnableFocusSession` (по умолчанию `false`, в `Diff` и в списке рискованных флагов импорта). `MainForm.FocusSession.cs` + `FocusSessionSetupDialog`: один пакет `SetPowerPlan`/`SetStartupTask`, манифест пишет только доменно успешные позиции и перечитанный план питания, мягкое закрытие через `ProcessService.CloseGracefully` (без `Kill`), пауза фоновых проверок OptiBox, crash-safe манифест до закрытия процессов, восстановление одной кнопкой/треем/при выходе с умолчанием «Да», при старте — только заметный баннер и balloon без авто-UAC. ADR-0023.
- **Доказательный чек и проверка HMAC сессий (v3 S5):** `JournalIntegrity` принимает опциональный `JournalIntegrityVerifyPayload(SessionIds)` (≤64 валидных GUID, строгая валидация до диска; `{}` работает как раньше) и возвращает опциональные `SessionResults`/`KeyState`. Агент проверяет HMAC машинным ключом через строгий `RevertJournal.TryLoadSession` (`JournalSessionVerifier`), не-elevated UI HMAC не вычисляет и никогда не подписывает отчёт. `Journal/ProofReportService.cs` (`PathRedactor`, `ProofReportBuilder` с лимитом полей 2048 и статусами `authenticated-hmac`/`not-authenticated`/`display-only-unverified`, экспорт `<stem>.proof.json` + `.proof.html` + `<stem>.sha256.txt` через `SafeFileOps`, HTML без JS и с CSP `default-src 'none'`, строгий `ProofReportVerifier` с лимитом 10 МБ, проверкой сиротских `SessionId` и constant-time SHA-256). Модель доверия: SHA-256 sidecar доказывает целостность файла только относительно доверенного/сверенного по независимому каналу хеша и не является подписью; подлинность записей гарантирует лишь HMAC сессии, проверенный агентом на исходной машине. CLI `journal verify --in <file> [--expect-sha256 <64hex>]` (exit 0/1/2), UI вкладки «Журнал» (`MainForm.ProofReport.cs`). ADR-0022.
- **Паспорт накопителей (v3 S4):** `Systems/StorageHealthService.cs` (штатный `Get-PhysicalDisk` + `Get-StorageReliabilityCounter` через `PowerShellProbe.RunJson`, изолированный перехват ошибки каждого диска, чистый парсер с санити-фильтрами `Wear` 0–100, `Temp` 0–120 и nullable счётчиками — никакого выдуманного `0%`, внешних DLL и драйверов нет), `StorageHealthSummary` (пороги износа 80/95 и температуры 70 °C, `SMART PredictFailure` как `Critical`), `Systems/StorageHealthHistoryStore.cs` (JSONL через `SafeFileOps`, 1 точка на диск за 20 ч, хвост 512 КБ, ротация 1 МБ ×2, `DiskKey` по серийнику или имени+размеру), UI `src/Wc.App/MainForm.StorageHealth.cs` (карточка в Центре Windows после диска + сводка SMART + тренд + `ms-settings:backup`). ADR-0021.
- **Дубликаты и Store-остатки (v3 S3):** `Systems/DiskAndCleanupServices.cs` (`DuplicateSelectionPlanner` — 4 стратегии keep-файла, `SelectedByDefault = false`, флаг `PreferredDirectoryFallback`; `LeftoverService` — чистый `IsDirectChildOfPackages` глубины ровно 1 от `%LOCALAPPDATA%\Packages` без сырых `..`/`.`/UNC и с `DeletionPathPolicy`, живая `TryVerifyStillOrphaned`/`FilterStillOrphaned` с reparse-проверкой папки и `Packages` и свежим `PackageManager.FindPackagesForUser("")` с fail-closed при недоступности списка, `BuildLeftoverRules` с уникальными `user.leftover.appx.N` и `MinAgeDays = 0`), `Systems/PathSelectionModel.cs` (чистая модель выбора с фильтром `DeletionPathPolicy`). UI: `src/Wc.App/DuplicateReviewDialog.cs` (чекбоксы групп сняты по умолчанию, маркеры `ОСТАВИТЬ →`/`В Корзину`, стратегия меняет только `KeepPath`, отмена/0 выбранных → никакого вызова `DuplicateCleaner.Recycle`) и универсальный `src/Wc.App/PathChecklistDialog.cs` («Выбрать все» только после явного подтверждения). Скрытое удаление `Paths.Skip(1)` удалено. Store-остатки очищаются прямым внутрипроцессным `CleanEngine` (`Analyze`→`Clean`, только `DeleteMode.Recycle` и `Exclusions`, без UAC и брокера: `SanitizeRules` принимает лишь шаблоны `user.clean.*` с `${var}` и `MinAgeDays >= 1`); перед `Analyze` и после OK диалога выполняется повторный `FilterStillOrphaned`, переносятся файлы внутри папки в Корзину (пустые оболочки папок могут остаться — это не сессия `RevertJournal`, откат через Корзину Windows). Успех в логе проверяется по фактическим полям `CleanReceipt` (`DeletedRecycled`, `Outcome == Failed`, `AuditWriteFailures`, `AuditSkippedCount`). `StorageAnalysisDialog` и карточка «Поиск дубликатов файлов» в Tools остаются read-only. ADR: `docs/adr/ADR-0020-duplicate-review-and-store-leftovers.md`.
- **Windows Update (W3):** `Systems/WindowsUpdateCenterService.cs` — WUA COM только Software-обновления, повторное разрешение `UpdateID + RevisionNumber`, EULA не принимается автоматически, активные часы/пауза через `HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings` (журнал + откат). `InstallWindowsUpdates` и `InstallDriverUpdates` исполняются внутри изолированного дочернего worker-процесса `OsUpdateWorker` (`--os-update-worker` с привязкой к elevated родителю, хэшу входа и секрету), чтобы агент гарантированно завершал дерево worker при cancel/дедлайне/обрыве pipe. Capabilities: `InstallWindowsUpdates` (IrreversibleMutation + RestorePointGate), `ConfigureWindowsUpdate` (ReversibleMutation). `RunOsRepair` понимает `WuRepair` (DISM RestoreHealth + SFC, `ProcessProbe` связан с дедлайном пакета через `CancellationToken`).
- **CLI и автоматизация (W4–W6):** `--cli` в `Program.cs` → `src/Wc.App/Cli/CliRunner.cs`; пресеты `safe` (low; в non-elevated очистке исключаются `RequiresAdmin`), `standard` (low+medium), `advanced` (все); `--rules` резолвит точные ID из каталога (явный admin-ID без `--elevate` отклоняется, неизвестные ID/параметры → код 2); `--what-if` ничего не меняет, destructive без `--yes` → код 2; exit code `0` и `ok:true` только при нуле неподтверждённых ошибок удаления/аудита. `EnableCli` выключает CLI (код 3). `Systems/ScheduledMaintenanceService.cs` создаёт задачу только в `\OptiBox\` на фиксированном диске с фиксированными аргументами; удаление проверяется повторным чтением (`Uninstall` и `install.ps1 -Uninstall`, задача удаляется до файлов). Профиль настроек: `Settings/ConfigProfile.cs` (schema=1, strict, лимит 128 КБ, полный diff включая все флаги и списки твиков, отдельное подтверждение новых рискованных флагов в UI). Флаги `FeatureFlags` — UX opt-in для кнопок UI (агент защищён закрытыми capability и валидацией payload, но не читает пользовательский `settings.json`). Между GUI/CLI действует mutex брокерных пакетов `Local\OptiBox.Broker` и mutex удаления `Local\OptiBox.Clean`.
- **Очистка (W7–W9):** новые системные цели — точный allowlist в `CatalogValidator` и `DeletionPathPolicy` (`SystemRootTargets`); `Windows.old` запрещён везде. Сервисные папки обновлений имеют `skipIfRunning` и `skipIfPendingReboot` (проверяются и в Analyze, и повторно в Clean); `PerfLogs` — `risk: medium` (не входит в `safe`). `UserCleanerImportService` принимает только `FileKey` с маской `*`/`*.*`, конвертирует `%VAR%` в `${VAR}`, риск всегда `high`; `ExcludeKey` проверяет `parts.Length >= 3`; `UserCleanerStore` ограничивает чтение по размеру до `Read`; агент повторно валидирует `CustomRules`. `SecureWipeService` — собственная узкая политика путей (запрет Windows/ProgramFiles/ProgramData/Boot/чужих профилей/корней и reparse-предков, `nLinks == 1`), запись на закреплённом хэндле `OpenWriteNoFollowPinned` (`FileShare.None`) и удаление по disposition хэндла; при отмене файл не усекается до нуля и сопровождается явным предупреждением о частичной перезаписи; временный файл свободного места удаляется в `finally`, `Ok` только при всех завершённых проходах.
- **Драйверы и приложения (W10–W11, W14):** `DriverCenterService` (CIM problem devices + парсер реального `pnputil /enum-drivers` с раздельной датой/версией из строки `date version` и явным ANSI CP), `DriverBackupGuard` — HMAC-подписанный манифест экспорта на производном машинном ключе. `RestoreDriverPackage` переносит только хэш-проверенные файлы во временный admin-only staging и вызывает `pnputil` по защищённому пути; `DeleteDriverPackage` требует манифест с конкретным `oemNN.inf`, сверку хэшей бэкапа и `RestorePointGate`. `apps-install.json` / `apps-oem.json` — собственные закрытые каталоги со строгими загрузчиками (уникальность `WingetId`/package и не-null `entries`); `PackageUpdates` не вызывает `ReleaseComObject` на WinRT-проекциях (lifetime у GC/CsWinRT) и сериализует тяжёлые операции через `SemaphoreSlim`; `ProvisioningService` — all-users/provisioned удаление только для OEM allowlist.
- **Система, сеть, оборудование (W12–W13, W15):** `DefaultAppsService` (AssocQueryString, без взлома UserChoice), `FolderRelocationService` и `WallpaperService` исполняются через elevated capabilities `RelocateUserFolder` / `SetDesktopWallpaper` и пишут в подписанный журнал агента через `LazySessionSink` (оба отклоняют over-the-shoulder с чужим профилем, где shell API менял бы профиль администратора); `moveFiles` переносит файлы с точным манифестом и `KnownFolderRevertStep` возвращает их до возврата пути. Частичные ошибки DNS/DoH сохраняют фактический `AfterJson` и помечаются `IsError=true` (не `Ok=true`); `DohService.Clear` удаляет только пресетные записи OptiBox и не трогает сторонние DoH-серверы. `ContextMenuService` передаёт `"%V"`/`"%1"`, `Program` распознаёт путь цели; `UserPathService` не превращает `Skip` в `Change`. `OptionalFeaturesService` (DISM, allowlist, capability `ManageOptionalFeatures` + restore point), `NetworkDiagnosticsService` (честный `RebootRequired` при частичном сбросе), `HardwareHealthService` (один PowerShell-вызов, nullable-датчики). `SetPowerPlan` — ReversibleMutation с журналом `powerplan` и `PowerPlanRevertStep`.
- **Локализация (W16):** `Localization/EnPlanV2.cs` — пары для новых строк; неизвестные строки по-прежнему падают в русский и попадают в `Loc.Missing`.

### Второй проход плана v2

- **Виджет:** `Status/PdhSampler.cs` (`PdhDiskSampler` через `PdhAddEnglishCounterW`, `NetworkRateSampler`), `Status/WidgetHotkeys.cs`-логика в `PdhSampler.cs`; `SystemLoadWidget` — история 60 с или 10 мин (`Queue<LoadHistoryPoint>` лимит 600, area-график 0–100% с линией 85% и пиком), скрытие в fullscreen (`GetForegroundWindow` + `GetWindowRect`, исключая shell-классы и процессы из `HideFullscreenWhitelist`), snap к краю, клавиатура, настраиваемая горячая клавиша. Plan v3 S1: чистый макет `src/Wc.App/WidgetLayout.cs` (логические координаты × `dpiScale`, раздельные прямоугольники подписей и площадей графиков, 5 строк топа), `AutoScaleMode.Dpi`/`OnDpiChanged`, `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` (мышь и хоткей не отбирают фокус; явный пункт меню «Переместить с клавиатуры (фокус)»), фоновый single-flight опрос топ-5 только при `Visible` и не скрытом fullscreen (`Interlocked` + инвалидация по `seq`).
- **Процессы:** `Status/ProcessSampler.cs` — CPU-дельты по `TotalProcessorTime` между снимками, путь (`MainModule`) и проверка подписи через `WinVerifyTrust` (офлайн-флаг кэша, без сетевого CRL-ожидания); PID+StartTime как ключ.
- **CLI:** `--elevate` (analyze+execute одним пакетом через брокера), `--permanent` только с `--elevate`.
- **Автоматизация:** `ScheduledMaintenanceDays` (1–7), `Logs/last-maintenance.json` (`ScheduledMaintenanceService.RecordRun/ReadLastRun`), уведомление о завершении и статус последнего запуска.
- **Очистка:** `UserCleanerStore.ListFiles/RemoveAll`, `ReloadCleanRulesFromStore` (горячее обновление списка), `DetectOS`; затирание свободного места в агенте (`SecureWipePayload.FreeSpaceRoot/MaxBytes`, `JobSecureWipeFreeSpace`, только `DriveType.Fixed`).
- **Драйверы/приложения:** `DriverCenterService.DriverStoreSize` (FileRepository), `FirmwareHandoffNote`; `PackageUpdates.RollbackCandidates/RollbackAsync`; `InstallCatalogStore` группы/заметки через `Loc.Tr`.
- **Система/сеть:** `FolderRelocationService.Relocate(..., moveFiles)`; capability `ReadOptionalFeatures` (ReadOnly); `WallpaperService` + `WallpaperRevertStep` (op type `wallpaper` в `ApplyEngine.CreateRevertStep`); `UacInfoService` (только чтение); 2 твика времени/даты; 3-й verb контекстного меню (`*\shell`); `NetworkDiagnosticsService.RenewDhcp`; `HardwareHealthSnapshot.DiskActivity`.
- **OEM/Sysprep:** `ProvisioningService.IsVirtualMachine/RunSysprepAudit/InstalledOemPackages`, проверка `SignatureKind=Store` в `RemoveAllUsers`; capability `RunSysprep` (Irreversible, только VM).
- **Локализация:** `Localization/LanguagePack.cs` (`LanguagePacks` — реестр версионируемых пакетов, `Validate`, built-in `en` из `EnStrings`), `Loc.TranslateFor/Translate` сначала смотрят в пакет, затем в `EnStrings`.

---

## Предыдущий этап. Исправления комплексного аудита (`C-1..C-4`, `M-1..M-10`, `L-1..L-14`) и Feature Pack (`F1–F17`)

- **Закрытые дефекты аудита (подробный список в [AGENTS.md](../AGENTS.md) §6):**
  - `C-1` — корректные свойства WUA COM (`GetUpdateResult`, `toInstall.Item(i).Title`, `installResult.RebootRequired`) в `WindowsUpdateCenterService.cs`.
  - `C-2` — защита от вложенных путей `IsNestedPath`, `SafeFileOps.EnsureSafeDirectory` и честные ошибки `MoveContents` в `UserEnvironmentServices.cs`.
  - `C-3` — устранение TOCTOU при `ExportDrivers` (admin-only staging → `pnputil` → HMAC-манифест → публикация `CopyFileNoFollow`).
  - `C-4` — PS 5.1 совместимый `Format-QuotedArgs` + `$psi.Arguments` в `tools/VmAcceptance/Invoke-OptiBoxVmChecks.ps1`.
  - `M-1..M-10` — TTL-кэш подписей + `Stopwatch` + строгий regex Microsoft (`ProcessSampler`), `try/catch` в `ComputeBatchDeadline`, атомарный `DispatchUnlessCancelled` и возврат `bool` из `SendFrame`, лимитированное чтение `ReadAllBytesNoFollowLimited`/`ReadAllTextNoFollowLimited` (`SafeFileOps` + 10 потребителей), корректная проверка частичных ошибок (`IsSuccessfulChange`/`!IsError`), честные сообщения `wipe-audit.jsonl`/`TimedOut`/`Cancelled`, `-MaxEvents 201` и `dumpAccessible` (`ReliabilitySummaryService`), `O(F*depth)` `ComputeDiff` + `MaxDirsPerSnapshot` (`InstallSnapshotService`), строгие CLI-проверки (`CliRunner`), чтение только `UserSyncRoots` (`CloudFootprintService`).
  - `L-1..L-14` — `EnsureSafeDirectory` в `WslService`/`Journal`/`JournalMac`/`WcPaths`/`MainForm`, изоляция `BeforeContent`/`AfterContent` в `HostsService`, `FixedTimeEquals` в `CliConfirmationService`, верхняя граница `TryReadLong` в `StorageHealthService`, обнуление ключей в `ScanPlanCrypto`, полный путь `System32\taskmgr.exe`, перенос `StorageVolume.ReadLocal()` в `Task.Run`, `Dispose` `_backgroundCheckGate`, `IsProtectedStartupTaskPath` и расширение LOLBIN-списка в `FocusSessionService`, предупреждение при сбое `Get-ScheduledTask` в `install.ps1`.
  - Регрессионные тесты: `tests/Wc.Tests/AuditFixClosureTests.cs` (`+10` кейсов); EN-пары: `Localization/EnPlanV3.cs` (`+16`).
- **Feature Pack `F1–F17` (аддитивное расширение без изменения существующей логики; `WcCapability` = `45`):**
  - `Systems/PrivacyPreviewAndHardeningServices.cs`: `F1` `PrivacyChangePreview`, `F12` `OsHardeningProbe`, `F16` `UnattendGenerator`, `F17` `FirewallAuditService`.
  - `Clean/BrowserHygieneAndShortcuts.cs`: `F2` `BrowserExtensionsService`, `F3` `BrowserDatabaseVacuumService` (`winsqlite3.dll`, только закрытые браузеры), `F4` `CleanExtensionFilter`, `F6` `BrokenShortcutFinder`.
  - `Systems/DiskInsightsAndBootServices.cs`: `F5` `DiskInsightService`, `F8` `BootPerformanceService` (Event 100), `F13` `CacheThresholdEvaluator` (`AppSettings.CacheAlertThresholdMb`/`LastCacheAlertUtc`), `F15` `OneDriveStatusService`.
  - `Status/AppSleepAndWindowServices.cs`: `F9` `AppSleepService`, `F10` `ShellExtensionService`, `F11` `ProcessTuningService` (EcoQoS/Priority), `F14` `WindowInspectorService`.
  - `Catalog/WingetBundleService.cs`: `F7` строгий экспорт/импорт бандла WinGet; `catalog/apps-install.json` расширен с `18` до `48` записей (VC++ 2015–2022, .NET 8/10 Desktop, WebView2 и др.).
  - UI `src/Wc.App/MainForm.FeaturePack.cs` (в `MainForm.SystemCenter.cs`) — 11 кнопок (`F2`, `F3`, `F5`, `F6`, `F7` экспорт, `F8`, `F10`, `F12`/`F17`, `F14`, `F15`, `F16`). В UI ожидают подключения `F1`, `F4`, `F9`, `F11`, `F13` и разбор файла `F7`. Кнопка WinGet экспортирует 48 позиций встроенного каталога в формате Packages 2.0. `ImportFromFile` возвращает идентификаторы без установки и фиксации версий. EN-пары: `Localization/EnFeaturePack.cs`.

## Повторный аудит 19 пунктов

[Матрица и замеры](REAUDIT_19.md) · [Регрессионные тесты](../tests/Wc.Tests/Audit19RegressionTests.cs) · [Приёмка на VM](VM_ACCEPTANCE_V3.md)

### Журнал и перенос пользовательских папок

- `UserEnvironmentServices` планирует перемещения до смены системного пути. В `Pending` сохраняются признак `MoveRequested`, пары путей и контрольные суммы `ContentHash`. Для одного плана действуют пределы 50 000 файлов и 48 МиБ с учётом вложенного JSON. Лимит защищённой сессии составляет 64 МиБ. Если план не помещается, уменьшить объём операции. Деления одного переноса на несколько журналов нет.
- При откате `ApplyEngine` сверяет файл по обоим путям. Изменённый файл, две копии или отсутствие обеих копий приводят к `Conflict`. После ручной сверки откат можно повторить. Старые неоднозначные записи `Pending` требуют проверки. Для старых `Applied` без плана доступен только возврат пути. До завершения переноса и отката избегать перехода на предыдущую сборку.
- `ActiveCatalogEntry` связывает изменение с правилом уже при первой записи `Pending`. Журнал сохраняет промежуточное и конечное состояния без отдельной перезаписи ради идентификатора правила.

### Базы браузеров и фоновые операции

- `BrowserHygieneAndShortcuts.cs` ограничивает VACUUM одной операцией в процессе. После подтверждения списка баз при закрытых браузерах SQLite создаёт уникальную копию `*.optibox-vacuum.bak` порциями по 128 страниц. При сбое после успешного резервирования копия остаётся для ручного восстановления. Автозамены базы нет. Для чтения ограниченных файлов `SafeFileOps` выделяет буфер по длине и проверяет полноту чтения.
- `InstallSnapshotService` передаёт один результат сравнения в сводку и диалог. Перед очисткой файлы проверяются заново. Завершение отслеживания освобождает ресурсы и удаляет свой черновик в `finally`. Аварийное завершение процесса может оставить черновик.
- `SystemLoadWidget` выполняет фоновый опрос без наложения запросов. Освобождение сборщика ждёт завершения опроса. Сетевые дельты считаются для каждого адаптера и направления отдельно.

### Профиль, CLI и обслуживание

- Для профиля v1 обязательны `schema`, `app` и непустой `settings`. При чтении и экспорте действует лимит 128 КиБ UTF-8. Отсутствующие необязательные настройки сохраняют локальные значения. Предпросмотр сравнивает содержимое списков. GUI и CLI используют один подготовленный профиль.
- `config import` без `--yes` возвращает предпросмотр допустимого профиля и код 2. После подтверждения проверять `status`, `settingsApplied`, `scheduleApplied` и `skippedTweaks`. Частичный результат даёт код 1. Твики применяются отдельно в GUI. Если после изменения задачи запись настроек не удалась, сверить задачу вручную.
- Расписание требует включённого CLI. `ScheduledMaintenanceService` различает наличие, отсутствие и ошибку чтения задачи, после удаления проверяет состояние повторно. `maintenance run` пишет `Logs/last-maintenance.json`, ручной `clean` — `Logs/last-maintenance.json.manual.json`. Источник описывает команду, установить по нему инициатора запуска нельзя. `truncated` означает неполный обход. Объёмы для Корзины и окончательного удаления учитываются раздельно.

### Проверка исходников (актуальный прогон)

Полный `.\build.ps1` собрал четыре проекта Release без ошибок и предупреждений (SDK `10.0.405`). Проверены каталоги на диске и в сборке (`6 file(s), 240 entries, errors 0, warnings 0`), пройдено `56/56` статических проверок и `4/4` проверки упаковки. В обычной сессии из `1232` тестов прошли **`1222`**, пропущено **`10`** `[LiveFact]`, провалов нет (TRX: `release-f0947bc0a74d465aac46afad866b84e2.trx`). Опубликован тестовый архив `dist\OptiBox-3.0.0-alpha18-deploy-TEST.zip` (SHA-256: `5E92F3942A232ED6F8802CA2C01D1682FF5AD789BA4A7B86FB4649362989B1AB`, manifest SHA-256: `ECCC9DC9721352707B8A2AF297A56B384575F51685543450B31E67011E0BA84F`). Живые сценарии из §9 и [дополнения §4.6](VM_ACCEPTANCE_V3.md) остаются открытыми.
