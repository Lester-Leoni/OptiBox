# OptiBox — Техническая документация (`3.0.0-alpha18`)

> **Актуальный репозиторий:** `https://github.com/Lester-Leoni/OptiBox` (ветка `main`)  
> **Точка входа для агента:** [AGENTS.md](../AGENTS.md) · **Пофайловая карта модулей:** [КАРТА_ПРОЕКТА.md](../КАРТА_ПРОЕКТА.md)

---

## 1. Общая архитектура и стек

- **Платформа:** Windows 10 (2004 / build `19041`+) и Windows 11, `win-x64`.
- **Рантайм:** .NET 10 (`global.json`: SDK `10.0.404`, `rollForward: latestPatch`).
  - `src/Wc.Core` (`94` `.cs` файла) — ядро логики и безопасности (`net10.0-windows10.0.19041.0`).
  - `src/Wc.Agent` (`1` `.cs` файл) — dev/test-хост для запуска `AgentHost` (`net10.0-windows10.0.19041.0`).
  - `src/Wc.App` (`27` `.cs` файлов) — WinForms UI (`OptiBox.exe`, `net10.0-windows10.0.26100.0`, `PerMonitorV2`, single-file EXE).
  - `tests/Wc.Tests` (`57` `.cs` файлов) — xUnit-набор (`827` тестов: `817` офлайн + `10` `[LiveFact]` opt-in).
- **Единый бинарник:** публикуется только `OptiBox.exe` (`app.manifest` → `asInvoker`). При необходимости повышенных прав UI запускает собственный образ с флагом `--agent` через UAC (`Broker` → `AgentHost`).

```mermaid
flowchart LR
    UI["OptiBox.exe (UI, asInvoker)"] -->|"Named Pipe + ParentSecret + SHA-256"| Agent["OptiBox.exe --agent (Elevated)"]
    Agent --> Policy["WcCapabilityPolicy (27 ops)"]
    Policy --> Prim["Primitives (Registry / Service / Task / AppX)"]
    Policy --> Clean["CleanEngine + SafeDeleter + WindowsRecycler"]
    Policy --> Tools["DNS / Hosts / USB Eject / WSL Update / DISM"]
    Prim --> Journal["RevertJournal (DPAPI + HMAC-SHA256)"]
    Clean --> Audit["Write-Ahead Audit (deletion-audit.jsonl)"]
    Catalog["Embedded catalog/*.json (168 entries)"] --> UI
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
5. **Закрытый контракт `WcCapability` (`27` операций):**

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

- **Текущий состав:** `168` записей (`privacy.json`: `61`, `cleaning.json`: `75`, `apps.json`: `32` + `40` `protectedPackages`), `13` групп (`7` очистки + `6` приватности), `168` переводов заголовков и `13` переводов групп в `en.json`.
- **Инварианты:**
  - `defaultSelected: false` для всех `168` записей.
  - Строгая десериализация `CatalogJson.Strict` (`UnmappedMemberHandling = Disallow`, запрет комментариев и висячих запятых).
  - В рантайме используются только **встроенные** в бинарник копии каталогов.
  - `CatalogValidator` проверяет: глобальную уникальность ID (включая межфайловую), `protectedPackages` и отсутствие коллизий с `AppxService.ProtectedPackages`, отсутствие `..` в задачах, запрет управляющих символов (`< 0x20`) и `:`, расширенный `SensitiveName`, покрытие всех `168` заголовков и `13` групп в `en.json` без кириллицы.
  - Внешняя база `_kudu_review/` (`.gitignore`) хранится только как справочник для исторического генератора `tools/gen-cleaning.ps1` (закрытого флагом `-AllowHistoricalRun`).

---

## 7. Архитектура UI (`src/Wc.App/`)

- **Тема и шрифты:** все цвета и кэшированные шрифты берутся только из `UiTheme.cs`; общие шрифты никогда не диспозятся.
- **Графика:** векторные GDI+ иконки `WcIcons.cs` (все `GraphicsPath` освобождаются через `FillRounded`/`DrawRounded`); в owner-drawn контролах `g.Clear(...)` вызывается до `SmoothingMode.AntiAlias`; галочки используют `UiTheme.AccentText`.
- **Локализация:** все русские строки в UI обёрнуты в `Loc.Tr(...)` с парными переводами в `En*.cs` (проверяет `LocalizationTests`).
- **Асинхронность:** `async void` точки входа обёрнуты в `try/catch`; `OnUi` проверяет `IsHandleCreated` и гонки закрытия; `BuildDuplicatesCard` и `StartupOverview` поддерживают отмену / ленивый фон; тёмные скроллбары `ApplyDarkScrollbars` и `EnableHeadersVisualStyles = false` применяются ко всем таблицам.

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

- **GitHub Actions CI (`.github/workflows/ci.yml`):** запускает `.\build.ps1 -SkipPublish` на `windows-latest` для `main` и `master` (`permissions: contents: read`). На elevated-раннерах 10 тестов с `[NonElevatedFact]` / Display-ограничением ожидаемо пропускаются (`$expectedNonElevatedSkips` в `build.ps1`).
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
