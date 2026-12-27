# AGENTS.md — OptiBox: Точка входа для следующего агента

> **Граница безопасности (повседневная рабочая машина):** НИКОГДА не запускай live-OS интеграционные тесты (`WC_RUN_LIVE_TESTS=1` / `WC_RUN_SYSTEM_TESTS=1`), `install.ps1` / `-Uninstall`, живые изменения VSS / реестра / служб / USB-извлечения на основной системе владельца. Для локальной проверки исходников используй `.\build.ps1 -SkipPublish`; сборку финального пакета для ручного тестирования (`app\OptiBox.exe` + `dist\OptiBox-*-TEST.zip`) выполняй только по явному запросу владельца; установку и live-OS тесты — только на одноразовой Windows VM.
> Удаление точек восстановления отключено навсегда. Установщик никогда не импортирует сертификаты, не трогает системное хранилище доверия и не удаляет неизвестные файлы.

Это **главная точка входа** для любого следующего агента.
- **Техническая архитектура и операции:** [docs/TECHNICAL.md](docs/TECHNICAL.md)
- **Пофайловая карта модулей и маршруты аудита:** [КАРТА_ПРОЕКТА.md](КАРТА_ПРОЕКТА.md)
- **Репозиторий и ветка:** `https://github.com/Lester-Leoni/OptiBox` · каноническая ветка **`main`**.
- **Внешняя база правил `_kudu_review/`:** в `.gitignore`, **НЕ редактировать и НЕ аудировать**.

---

## 1. Быстрый старт (протокол входа)

1. **Проверить состояние Git:**
   ```powershell
   git status; git log -n 5 --oneline --decorate
   ```
2. **Проверить сборку, каталоги, статику и офлайн-тесты:**
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipPublish
   ```
   Эталонные ожидания (на `3.0.0-alpha18` после волн A–D):
   - `Wc.Core`, `Wc.Agent`, `Wc.App`, `Wc.Tests` — `Release`, `0` ошибок, `0` предупреждений.
   - `OptiBox.exe --validate-catalogs catalog` и embedded — `6 file(s), 210 entries, errors 0, warnings 0` (5 rule-каталогов + `en.json`; основные три дают 174 записи).
   - `tests\ReleaseSafety.Static.ps1` — `[OK] 54 static release checks`.
   - `Wc.Tests` — `1125` пройдено, `10` пропущено (`[LiveFact]`), `0` провалено (`1135` всего; на хостах с запрещённым песочницей `reg.exe` локально в sandbox — `1124` пройдено / `1` упало / `10` пропущено, этот 1 тест проверяется вне песочницы).
3. **Перед любым изменением:**
   - Проверить затронутую подсистему в [docs/TECHNICAL.md](docs/TECHNICAL.md) и [КАРТА_ПРОЕКТА.md](КАРТА_ПРОЕКТА.md).
   - Убедиться, что сохранены инварианты из §4.
   - После правки прогнать целевой набор тестов (или полный `.\build.ps1 -SkipPublish`) и проверить UTF-8 BOM у `.ps1`-файлов.

---

## 2. Текущая структура репозитория

| Путь | В Git | Назначение |
|---|---|---|
| `AGENTS.md` | Да | **Точка входа для агентов** (протокол, команды, инварианты, статус) |
| `docs/TECHNICAL.md` | Да | **Техническая документация** (архитектура, брокер, журнал, очистка, модули, CI) |
| `КАРТА_ПРОЕКТА.md` | Да | Пофайловая карта и маршруты «тема → файлы» |
| `README.md`, `README.ru.md` | Да | Обзор и инструкции для владельца и разработчиков |
| `THIRD_PARTY_NOTICES.txt` | Да | Полные тексты MIT-лицензий (включая верифицированный `FluentCleaner`) |
| `VERSION.txt`, `Directory.Build.props` | Да | Единый источник версии (`3.0.0-alpha18`) |
| `build.ps1`, `setup.ps1`, `install.ps1` | Да | Пайплайн сборки/проверок/публикации, pre-elevation верификатор и ACL-установщик |
| `src/Wc.Core/` | Да | Ядро (`125` `.cs` файлов): каталоги, брокер, журнал, очистка, статус/виджет, утилиты, локализация |
| `src/Wc.Agent/` | Да | Dev/test-хост для `AgentHost` (`1` `.cs` файл) |
| `src/Wc.App/` | Да | WinForms UI (`48` `.cs` файлов: `45` в корне + `3` в `Cli/`, `asInvoker`, single-file `OptiBox.exe`, Clean Dark UI) |
| `catalog/` | Да | 5 rule-файлов (`210` записей правил: `61`+`81`+`32` основных, `apps-install.json` `18`, `apps-oem.json` `18`) + `40` `protectedPackages`, `SCHEMA.md`, `i18n/en.json` (`174` заголовка + `13` групп); gate — `6 files / 210 entries` |
| `tests/` | Да | `ReleaseSafety.Static.ps1` (`54` проверки) + `Wc.Tests/` (`70` `.cs` файлов, `1135` тестов) |
| `tools/` | Да | Исторические генераторы `gen-cleaning.ps1`, `gen-apps.ps1` (закрыты `-AllowHistoricalRun`) |
| `app/`, `dist/` | Ignored | Финальная сборка для ручного тестирования (`app\OptiBox.exe` + `dist\OptiBox-*-TEST.zip`) |
| `_kudu_review/` | Ignored | Внешняя MIT-база для `tools/gen-cleaning.ps1`. **Не трогать.** |

---

## 3. Стандартные команды

```powershell
# Безопасная офлайн-проверка (CI и рабочая машина)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipPublish

# Быстрый прогон ключевых юнит-тестов
dotnet test .\tests\Wc.Tests\Wc.Tests.csproj -c Release --nologo --filter "SecurityHardeningTests|CatalogValidatorTests|CatalogTextTests|LocalizationTests|PortAndDuplicateTests|SystemSecurityProbeTests"

# Сборка тестируемого пакета (создаёт app\OptiBox.exe + dist\OptiBox-3.0.0-alpha18-deploy-TEST.zip)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# Портативная сборка с dev-подписью (для тестовой VM)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Portable -Sign

# Live-OS тесты (ТОЛЬКО одноразовая Windows VM)
$env:WC_RUN_LIVE_TESTS = '1'; dotnet test .\tests\Wc.Tests\Wc.Tests.csproj -c Release --nologo
```

---

## 4. Ненарушаемые инварианты

1. **Привилегии (`Elevation/`):** `OptiBox.exe` всегда `asInvoker`. Elevated-режим (`--agent`) принимает только закрытый enum `WcCapability` (`45` операций, включая журналируемые `RelocateUserFolder` и `SetDesktopWallpaper`), Named Pipe с ACL + mutual PID + `ConstantTimeEquals` на `ParentSecret` и SHA-256 заданий. Legacy `--session` запрещён в production (`CallerBindingRequired()`).
2. **Единые точки записи и обратимость (`Primitives/`, `Changes/`, `Journal/`):** все записи ОС идут через `Primitives/` (кроме `Settings/MaintenanceReminder.cs` и удаления пустых оболочек ключей в `Customize/CustomizeService.cs`). Каждое `ChangeKind.Change` обязано иметь `IRevertStep`. Журнал — DPAPI + HMAC-SHA256 с конфликт-чувствительным откатом.
3. **Файловая безопасность (`Clean/`, `Platform/`):** никогда не использовать сырые `File.WriteAllText`/`AppendAllText` на постоянных файлах — только `SafeFileOps` (fail-closed `IsReparsePoint`, проверка предков до `CreateDirectory`). `ProcessProbe` с `ArgumentList` и единым таймаутом на stdout/stderr/exit вместо `ReadToEnd()` до `WaitForExit()`. В `UsbDriveService` защищён том и `PhysicalDiskNumber` ОС; `AllowAndEjectMedia()` вызывается только после размонтирования всех томов. В `FileLockInspector` kill разрешён только при подтверждённом `StartTimeUtc` и живом имени процесса.
4. **Каталоги (`catalog/` + `CatalogValidator.cs`):** все `174` записи трёх основных файлов имеют `defaultSelected: false` (закрытые списки `apps-install`/`apps-oem` по 18 записей без предвыбора входят в общий build-gate `6 файлов / 210 записей`); в рантайме читаются только встроенные копии; `apps.json` ↔ `AppxService.ProtectedPackages` синхронизированы `40/40`; все `174` заголовка и `13` групп покрыты `catalog/i18n/en.json`.
5. **UI, DPI и локализация (`src/Wc.App/`):** цвета/шрифты только из `UiTheme.cs` (общие шрифты не диспозить), `GraphicsPath` только через `using`/хелперы в `WcIcons.cs`, `g.Clear` перед `AntiAlias`, `UiTheme.AccentText` для контраста на `Accent`, `EnableHeadersVisualStyles = false` и `ApplyDarkScrollbars` на сетках/списках, `catch` на `async void` точках входа, все русские строки в `Loc.Tr(...)` с парами в `En*.cs`.
6. **Скрипты PowerShell 5.1:** все `.ps1` с кириллицей обязаны сохранять **UTF-8 с BOM**; `Start-Process -ArgumentList` в `setup.ps1` получает только предэкранированную строку и полный путь System32 `powershell.exe` (контролирует `ReleaseSafety.Static.ps1`).

---

## 5. Известные подводные камни и оставшиеся проверки на VM

- **Запущенный `app\OptiBox.exe` блокирует публикацию:** закрой его перед новым `.\build.ps1`.
- **`WinExe` exit codes в PS 5.1:** вызывай `OptiBox.exe --validate-catalogs` через `ProcessStartInfo` (как в `build.ps1`), а не через `&`.
- **Пункты, требующие одноразовой Windows VM:** см. раздел 9 в [docs/TECHNICAL.md](docs/TECHNICAL.md) (подкаталоги CEF игровых лаунчеров, `setup.ps1`/`install.ps1` на путях с пробелами, `WC_RUN_LIVE_TESTS=1`, составной USB-диск, экспорт WSL `.tar`, DPI 125–200%).

---

## 6. Точка входа для аудитора (актуальный срез)

- **Последний собранный дистрибутив (в `.gitignore`, локально на диске):**
  - `app\OptiBox.exe` (single-file `win-x64`, `TEST`, без публичной подписи)
  - `dist\OptiBox-3.0.0-alpha18-deploy-TEST.zip` (`SHA256: FF7B6261A826903FD8996ADC1C71815FD84AD99619EAA8016AC8BD2D4434B4A5`)
  - Старые каталоги `dist\previous-*` и устаревшие `.trx` удалены; оставлен только последний зелёный лог прогона `tests\Wc.Tests\TestResults\release-193050642eee4fc0ab54549c3ceddb42.trx`.
- **Что изменилось после боевого прогона (смотреть в `git show HEAD`):**
  - `src/Wc.App/MainForm.Home.cs`, `src/Wc.App/MainForm.QuickCleanup.cs`, `src/Wc.App/MainForm.cs` — чекбокс «Добавить кэш закрытых браузеров» перенесён на главную карточку **до** сканирования; чекбокс «Удалить навсегда (мимо корзины)» появляется **после** сканирования и синхронизируется с `PermanentDeleteByDefault` (защита от рекурсии `_syncingBrowserCaches` / `_syncingPermanentDefault`); добавлена компактная трассировка в `Logs\app.log` без полных путей.
  - `src/Wc.Core/Clean/SafeDeleter.cs` — ротация `deletion-audit.jsonl` увеличена с `3 × 2 МБ` до `8 × 4 МБ` (`32 МБ`).
  - `src/Wc.App/PackageUpdates.cs`, `src/Wc.App/MainForm.Updates.cs` — понятные расшифровки кодов WinGet (`0x80073D28`, `0x8A150030`, `0x80070005`, `0x80070652`, `0x80070643`), предупреждение при запуске без прав администратора, определение и перенос `Microsoft.DotNet.*.10` в конец очереди с пометкой «Закроет OptiBox» (Windows Restart Manager), жёлтый статус «Требуется действие в Windows Update (N)» вместо красного при ручном подтверждении драйверов, трассировка обновлений в `Logs\app.log`.
  - `src/Wc.Core/Localization/EnHome.cs` — английские пары для 9 новых строк.
  - `tests/Wc.Tests/WeeklyDashboardTests.cs` — тесты на новый чекбокс, `ConfirmQuickText(..., permanent: true)`, `IsOwnRuntimePackage`, `SortForUpgrade`, `FormatWinGetError`, `AllRequireManualWindowsUpdate` (с возвратом `Loc.Language` в `finally`).
- **Намеренно сохранённые границы (не баги, не ослаблять при аудите):**
  1. `"PathHash":"unavailable"` в `deletion-audit.jsonl` при обычной не-elevated очистке — ожидаемое поведение (`C:\ProgramData\OptiBox\journal.key` закрыт ACL для SYSTEM + Administrators).
  2. Пакетное обновление WinGet не переведено в elevated-брокер (закрытый enum `WcCapability` содержит `45` операций, см. §4.1).
- **Открытые пункты для аудита:**
  1. Поведение и вёрстка главной карточки «Обычная очистка» с чекбоксом `HomeBrowserCaches` на узких окнах и DPI 125–200%.
  2. Проверить рост хэндлов (`~1112 → 1225`) на длинной сессии с WinGet COM API.
  3. Проверить скорость и UI при повторной боевой очистке «мимо корзины» (в предыдущем прогоне: `Permanent` ≈ `469 файлов/с`, `Recycle` ≈ `77 файлов/с`).

---

## 7. План v2 (W0–W16): что добавлено

Полный план и ADR: `IMPLEMENTATION_PLAN_V2.md`, `docs/CLEANROOM.md`, `docs/adr/ADR-0001..0017`.
Правило: идеи берём из открытых проектов, код/тексты/списки не копируем (clean-room).

- **W0:** `AppSettings.FeatureFlags` (`EnableWidget`, `EnableCli` — вкл.; `EnableWindowsUpdateWrites`, `EnableSecureWipe`, `EnableOptionalFeatures` — выкл. до явного согласия), `AppSettings.Widget`, настройки расписания.
- **W1:** `Status/SystemLoadSampler.cs` + `src/Wc.App/SystemLoadWidget.cs` (OptiBox Pulse: Mini/Compact/Expanded, Ctrl+Alt+O, без WMI и без «ускорения RAM»).
- **W2:** `Status/ProcessService.cs` + карточка «Процессы» (защита системных имён, перепроверка PID/имени/StartTimeUtc).
- **W3:** `Systems/WindowsUpdateCenterService.cs`, capabilities `InstallWindowsUpdates`, `ConfigureWindowsUpdate`; `RunOsRepair` op `WuRepair` (DISM RestoreHealth + SFC).
- **W4:** `Settings/ConfigProfile.cs` (schema=1, strict JSON, без секретов, экспорт/предпросмотр/слияние).
- **W5:** `src/Wc.App/Cli/` (`--cli status|scan|clean|maintenance run|updates check|drivers inventory|config export/import`; `--what-if`, `--yes`; коды 0/1/2/3).
- **W6:** `Systems/ScheduledMaintenanceService.cs` (папка `\OptiBox\`, фиксированная команда `--cli maintenance run --preset safe|standard|advanced --yes`; удаление задачи при выключении и в `install.ps1 -Uninstall`).
- **W7:** `cleaning.json` +6 системных целей (`$WinREAgent`, `$SysReset`, `$Windows.~WS`, `$GetCurrent`, `ESD`, `PerfLogs`); `Windows.old` запрещён в `DeletionPathPolicy` и `CatalogValidator`.
- **W8:** `Clean/UserCleanerImportService.cs` + `UserCleanerStore` + `CustomRules` в `CleanAnalyze/CleanExecute` (повторная валидация в агенте).
- **W9:** `Clean/SecureWipeService.cs`, capability `SecureWipe`.
- **W10:** `Systems/DriverCenterService.cs`, capability `RestoreDriverPackage`.
- **W11:** `catalog/apps-install.json` + `InstallCatalogStore`, `PackageUpdates.InstallByIdAsync`.
- **W12:** `Systems/UserEnvironmentServices.cs` (`DefaultAppsService`, `FolderRelocationService`, `OptionalFeaturesService`), capability `ManageOptionalFeatures`.
- **W13:** `ContextMenuService`, `UserPathService`, capabilities `ApplyContextMenu`, `SetUserPath`; UAC не изменяется.
- **W14:** `catalog/apps-oem.json` + `OemCatalogStore`, `Applications/ProvisioningService.cs`, `RemoveBloatwarePayload.AllUsers`.
- **W15:** `Network/NetworkHealthServices.cs` (`DohService`, `NetworkDiagnosticsService`, `HardwareHealthService`), capabilities `SetDoh`, `ResetNetwork`.
- **W16:** `Localization/EnPlanV2.cs` (английские пары для новых строк; fallback RU).

Итог проверки: `Wc.Core`/`Wc.Agent`/`Wc.App`/`Wc.Tests` — 0 ошибок, 0 предупреждений; build-гейт каталогов — 6 файлов / 210 записей правил (174 в основных трёх), 0 ошибок; статические проверки — 54/54; тесты на момент Plan v2 — 943 всего (933 пройдено в обычной среде, 10 `[LiveFact]` пропущено). Live-операции (WU install, DISM, pnputil restore, Task Scheduler, DoH, SecureWipe, all-users AppX) проверять только на одноразовой Windows VM.

---

## 8. План v2 — второй проход (закрытие упрощений)

- **W1:** PDH-активность диска (`PdhDiskSampler`, `PdhAddEnglishCounterW`), скорость сети через `NetworkInterface`-статистику, история 60 с (ОЗУ/ЦП) в режиме Expanded, скрытие в полноэкранных приложениях (`Widget.HideFullscreen`), snap к краям (16 px), настраиваемая горячая клавиша (`WidgetHotkeys`, закрытый список), прозрачность/TopMost/клавиша в настройках, управление с клавиатуры (стрелки/Esc/Enter).
- **W2:** `Status/ProcessSampler.cs` — CPU-дельты между снимками (0,2 с), путь к образу и статус подписи (`X509Certificate.CreateFromSignedFile`); карточка «Процессы» показывает ЦП/подпись, путь — в журнале.
- **W4:** в профиль входят включённые твики (`EnabledTweaks`), предпросмотр показывает их изменение, импорт применяет твики через обычный журналируемый путь (`ApplyCustomizations`), тема и виджет применяются сразу.
- **W5:** `--cli clean --elevate` (одна UAC-сессия: analyze+execute через брокера) и `--permanent` (только с `--elevate`, с точкой восстановления).
- **W6:** расписание «каждые N дней» (1–7), пресет жёстко `safe`, файл последнего запуска `Logs/last-maintenance.json`, уведомление о завершении плановой очистки и статус в «Автоматизации»; `NotifyLowDisk`/`NotifyUpdates` учитываются.
- **W7:** правило шрифтов сознательно не добавлено (решение зафиксировано в ADR-0008).
- **W8:** менеджер импортированных правил (показать/удалить), горячая перезагрузка списка правил очистки без перезапуска, `DetectOS` (секции для старых ОС пропускаются).
- **W9:** затирание свободного места через агента: выбор фиксированного диска, 1–7 проходов, лимит 64 МБ–16 ГБ, отмена кнопкой ОТМЕНА, аудит в `Audit/wipe-audit.jsonl`.
- **W10:** размеры пакетов DriverStore (по `FileRepository`), кнопка «Прошивка — только OEM» с честной заметкой.
- **W11:** откат обновления WinGet (`RollbackCandidates` + `RollbackAsync`, только при единственной доступной предыдущей версии), запись установок в историю, EN-пары для групп/заметок каталога.
- **W12:** перенос папок с опциональным переносом файлов (ссылки/занятые остаются), `ReadOptionalFeatures` (ReadOnly capability) для чтения состояния компонентов через агента.
- **W13:** обои рабочего стола (`WallpaperService`, журнал + откат), 2 твика формата времени/даты, пункт меню для файлов (`*\shell`), удаление записи PATH через UI, кнопки «Регион и язык…»/«Дата и время…», UAC — только чтение.
- **W14:** Sysprep `/audit /reboot` — только VM (проверка по `SystemInformation` в агенте), флаг `EnableSysprep` (выкл.), двойное подтверждение; проверка `SignatureKind=Store` для all-users удаления; список установленных OEM-приложений.
- **W15:** снимок активности диска (CIM `Win32_PerfFormattedData_PerfDisk_PhysicalDisk`), обновление DHCP выбранного адаптера (`ipconfig /renew`).
- **W16:** `LanguagePacks` (версионируемые пакеты, валидация плейсхолдеров и кириллицы, fallback RU), +166 EN-пар для новых строк.

Итог: 943 теста (933 пройдено в обычной среде, 10 `[LiveFact]` пропущено; в sandbox с чёрным списком `reg.exe` локально `932` пройдено и ровно 1 отказ `Execute_TargetedBackup_CapturesAffectedKey`), 54/54 статических проверки, каталоги в build-гейте 6 файлов (5 rule + `en.json`) / 210 записей правил / 0 ошибок. После полного аудита добавлены: `DriverBackupGuard` (HMAC-манифесты бэкапов драйверов + staging), изолированный `OsUpdateWorker` для блокирующего WUA COM, pinned-handle `SecureWipe` со своей политикой путей, доменный `Ok` в брокере и детерминированный offline-путь проверки gate вместо скрытого живого `FlushDns`.

---

## 9. План v3 — поэтапное внедрение (`IMPLEMENTATION_PLAN_V3.md`)

- **Базовая точка:** локальный коммит `e3fc1ac` (снимок Plan v2 + ремедиации), затем коммит плана `bc5e120`. Перед каждым следующим этапом выполняется отдельный локальный `git commit` (без `push` и без обхода хуков).
- **S1 (выполнен):** чистый DPI-aware макет виджета `src/Wc.App/WidgetLayout.cs` (`WidgetLayout.Compute`/`PreferredSize`, раздельные `Label`/`Plot` истории, ровно 5 строк Top-5); `SystemLoadWidget` рисует через `Render(Graphics)` (тестовый рендер в `Bitmap` без показа окна), `g.Clear` до `AntiAlias`, `AutoScaleMode.Dpi` + `OnDpiChanged`; `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`, мышь/хоткей больше не вызывают `Activate()`/`Focus()` (явный пункт меню «Переместить с клавиатуры (фокус)» добавлен); топ процессов обновляется в фоне (single-flight `Interlocked` + `seq` инвалидация при `Hide`/смене режима/`Dispose`) и только при `Visible && Mode == "expanded" && !_hiddenForFullscreen`; `Screen.FromRectangle` без неявного создания хендла; `DeleteRestorePoint` помечен как постоянный tombstone (45 capability неизменны). EN-пары — `Localization/EnPlanV3.cs`. Тесты — `tests/Wc.Tests/PulseLayoutAndLifecycleTests.cs` (`+42` кейса).
- **S2 (выполнен):** честная двухсегментная ОЗУ (`Used + Available == 100%`, кэш внутри доступной только в подсказке) и Commit Charge (`null` → «н/д») в `Status/RamDisplayModel.cs`; `WidgetSettings` (`RamStyle` bar/donut, `ShowCommitBar`, `HistoryWindowSeconds` 60/600, `NotifyHighMemory` opt-in, пороги, `HideFullscreenWhitelist`) + diff/нормализация в `ConfigProfileService` и пресеты `WidgetDisplayPresets`; кольцо `donut` (в Mini 44×44 слева, в Compact/Expanded 96×96), полоса Commit с порогами, area-история на `Queue<LoadHistoryPoint>` (лимит 600 точек, порог 85% и метка пика); топ процессов по частной памяти (`ProcessSortOrder.PrivateBytes`); немодальный `src/Wc.App/RamConsumersDialog.cs` (топ-50, фоновый single-flight только при `Visible`) и `ProcessService.CloseGracefully` через `IGracefulProcess` без метода `Kill` (делегатный шов `CloseGracefullyCore` в тестах); гистерезис `Status/ThresholdAlertTracker.cs` (10 с sustain, re-arm ниже `min(threshold)-10`, cooldown 10 мин, сброс при выкл.) → `MainForm` `ShowBalloonTip`; белый список в `IsFullscreenAppActive`. EN-пары в `EnPlanV3.cs`. ADR — `docs/adr/ADR-0019-pulse-memory-composition-and-commit.md`, тесты — `tests/Wc.Tests/PulseMemoryAndAlertTests.cs` (+48 кейсов).
- **Итог проверки S2:** Release 0 ошибок / 0 предупреждений; каталоги `6 файлов / 210 записей / 0 ошибок` (диск и embedded); статика 54/54; тесты **991** всего (`981` ожидается вне sandbox / `10` skip / `0` fail; в sandbox `980` passed / `10` skip / ровно `1` отказ `Execute_TargetedBackup_CapturesAffectedKey` из-за блокировки `reg.exe`).
- **S3 (выполнен):** чистый `DuplicateSelectionPlanner` (`ShortestPath`/`NewestModified`/`PreferredDirectory`/`FirstEnumerated`, `KeepPath` всегда в `Candidates`, `Extras` без `KeepPath`, `SelectedByDefault = false`, флаг `PreferredDirectoryFallback` при fallback на кратчайший путь); новый `src/Wc.App/DuplicateReviewDialog.cs` (`CheckedListBox` групп снят по умолчанию, `ListBox` путей с маркерами `ОСТАВИТЬ →`/`В Корзину`, стратегии меняют только `KeepPath`, `AcceptButton` не назначен, возвращает `SelectedPathsToRecycle`); удаление «всех кроме `Skip(1)`» убрано из `MainForm.SystemCenter.cs` — выбранные пути идут в `DuplicateCleaner.Recycle` (`IsAllowedFile` + `CaptureIdentity` + `WindowsRecycler`), с логом неудач `Unsafe`/`Failed`/`NotFound`; отмена/пустой выбор ничего не вызывает. Остатки Store: `LeftoverService.IsDirectChildOfPackages` (чистая проверка глубины 1 от `Packages`, сырых `..`/`.`/UNC и `DeletionPathPolicy`), `TryVerifyStillOrphaned`/`FilterStillOrphaned` (reparse папки и `Packages`, свежий `PackageManager.FindPackagesForUser("")` с fail-closed при недоступности списка пакетов), универсальные `PathSelectionModel` (`src/Wc.Core/Systems/PathSelectionModel.cs`) и `src/Wc.App/PathChecklistDialog.cs` (0 выбрано по умолчанию, политика запрещает небезопасные пути, «Выбрать все» только с явным подтверждением). Синтетические правила `user.leftover.appx.N` (`MinAgeDays = 0`, уникальные ID) очищаются **прямым внутрипроцессным `CleanEngine` (`Analyze`→`Clean`, строго `DeleteMode.Recycle`, `Exclusions`)** без брокера, так как `SanitizeRules` принимает только `user.clean.*` + `${var}` и `MinAgeDays >= 1`. Повторная проверка `FilterStillOrphaned` идёт после OK диалога; успех считается по фактическим полям `CleanReceipt` (`DeletedRecycled`, `AuditWriteFailures`, `AuditSkippedCount`, `Outcome == Failed`) и честно сообщает частичный результат. Новых capability нет (45). ADR — `docs/adr/ADR-0020-duplicate-review-and-store-leftovers.md`, тесты — `tests/Wc.Tests/DuplicateAndLeftoverSelectionTests.cs` (+17 кейсов).
- **Итог проверки S3:** Release 0 ошибок / 0 предупреждений; каталоги `6 файлов / 210 записей / 0 ошибок` (диск и embedded); статика 54/54; тесты **1008** всего (`998` ожидается вне sandbox / `10` skip / `0` fail; в sandbox `997` passed / `10` skip / ровно `1` отказ `Execute_TargetedBackup_CapturesAffectedKey` из-за блокировки `reg.exe`).
- **S4 (выполнен):** паспорт здоровья SSD/NVMe (`src/Wc.Core/Systems/StorageHealthService.cs` — фиксированный PS-скрипт `Get-PhysicalDisk | Get-StorageReliabilityCounter` через `PowerShellProbe.RunJson` без внешних DLL/драйверов, ошибка каждого диска перехватывается отдельно; чистый `ParseStorageHealthJson` с инвариантными числами/строками, отсечением NaN/∞, санити-фильтрами `Wear` 0..100 и `Temp` 0<t≤120, честным `null`+`UnavailableNote` при отсутствии счётчиков с сохранением `HealthStatus`/`SizeBytes`); `StorageHealthSummary` (износ 80/95%, температура 70 °C мягкий Warning, `PredictFailure == true` перекрывает всё как `Critical` с требованием бэкапа); `StorageHealthHistoryStore` (JSONL в `WcPaths.LogDir()/storage-health-history.jsonl` через `SafeFileOps.AppendLineRotated` + `OpenLocalRead`, анти-спам 1 точка/диск/20 ч, хвост 512 КБ с пропуском битых строк, ротация 1 МБ ×2); карточка «Паспорт накопителей (SSD/NVMe)» в `src/Wc.App/MainForm.StorageHealth.cs` после карточки диска (общий статус + старый SMART PredictFailure, таблица с `н/д`, тренд истории, кнопка `ms-settings:backup`). ADR-0021, тесты `StorageHealthServiceTests.cs` (+33 кейса). Владелец разрешил идти по этапам подряд без подтверждений — локальные коммиты на каждый этап сохраняются.
- **Итог проверки S4:** Release 0/0; каталоги 6 файлов / 210 записей / 0/0; статика 54/54; тесты **1041** всего (вне sandbox `1031`/`10`/`0`; в sandbox `1030` passed / `10` skip / `1` известный отказ `reg.exe`).
- **S5 (выполнен):** `JournalIntegrity` обратимо совместимо расширен опциональными `SessionIds` (лимит 64 GUID, строгий отказ `ArgumentException` до диска) и ответными `SessionResults`/`KeyState` (`JournalIntegrityDto` сохраняет 5-аргументный конструктор и старый JSON); чистый `JournalSessionVerifier` проверяет настоящий HMAC через `RevertJournal.TryLoadSession` машинным ключом агента (ключ затирается `ZeroMemory`, секреты не выходят из агента). Новый `src/Wc.Core/Journal/ProofReportService.cs` (`PathRedactor` — `<USER>`/`<SID>` только на границах сегментов, поля ≤2048 символов, `ProofReportBuilder`, экспорт ровно 3 файлов `<stem>.proof.json` + `.proof.html` + `.sha256.txt` через `SafeFileOps`, SHA-256 считается от точных байт JSON и не хранится внутри себя, HTML с CSP `default-src 'none'`, `HtmlEncode` всех строк и подвалом о модели доверия HMAC vs SHA-256; зелёный бейдж только при `CheckedByAgent && MacAuthenticated`; строгий `ProofReportVerifier` с `JsonUnmappedMemberHandling.Disallow`, лимитом 10 МБ и constant-time сравнением хеша). CLI `--cli journal verify --in <file> [--expect-sha256 <64hex>]` (коды `0`/`1`/`2`, JSON `status: ok|failed`, `ParseOptions` дополнен `--expect-sha256` и `--limit`). Вкладка «Журнал»: кнопки экспорта чека сессии/сводки (до 20 сессий, при недоступном агенте вопрос с умолчанием «Нет» на экспорт без проверки) и проверки файла чека с цветовой индикацией (`MainForm.ProofReport.cs`). Новых capability нет (45). ADR-0022, тесты `ProofReportTests.cs` (+17 кейсов).
- **Итог проверки S5:** Release 0/0; каталоги 6 файлов / 210 записей / 0/0; статика 54/54; тесты **1058** всего (вне sandbox `1048`/`10`/`0`; в sandbox `1047` passed / `10` skip / `1` известный отказ `reg.exe`). Новые verb/флаги CLI: `journal verify --in ... [--expect-sha256 ...]`.
- **S6 (выполнен):** «Фокус-сессия» (`src/Wc.Core/Systems/FocusSessionService.cs`: `FocusSessionManifest` с валидацией `SchemaVersion`/`GUID`/≤10 задач/≤15 `.exe` и запретом интерпретаторов `cmd`/`powershell`/`pwsh`/`wscript`/`cscript`/`mshta`/`rundll32` и любых аргументов `CommandLineSafe`; `FocusSessionStore` через `SafeFileOps` в `%LOCALAPPDATA%\OptiBox\focus-session.json` с лимитом 256 КБ и строгим `UnmappedMemberHandling.Disallow`; `FocusSessionPlanner.BuildPlan` отдаёт уже отключённые задачи только в `AlreadyDisabled` и защищённые в `RejectedProtected`, лимит >10 — строгий `ArgumentException`; `FocusRestorePlanner.BuildPowerRestore` не переключает план, изменённый вручную в третий вариант; `FocusAppRelauncher` запускает `.exe` с пустым `ArgumentList`, `UseShellExecute=false`). Флаг `FeatureFlags.EnableFocusSession` по умолчанию `false` (Diff + риск-подтверждение импорта в `MainForm.SystemCenter`). UI: `FocusSessionSetupDialog` (оба чеклиста пустые по умолчанию) и `MainForm.FocusSession.cs` — один пакет брокера `SetPowerPlan`+`SetStartupTask` вместо множества UAC, `DisabledTaskPaths` заполняется **только по доменному `SimpleResultDto.Ok` позиции** (`BrokerJobSucceeded`), при неудаче джобы питания возврат питания берёт перечитанный текущий план; `CloseGracefully` без Kill после сохранения манифеста с общим бюджетом 60 с; пауза фоновых проверок через `_focusSessionActive` в `CheckBackgroundAsync`; синхронный `RestoreFocusSync` без дедлоков (и для `Task.Run`, и прямо в `OnFormClosing`); автовозврат по `PlannedEndUtc` одним разом без петли UAC; при краше/старте с `IsActive=true` — баннер + balloon + пункт трея без авто-UAC; при закрытии окна предложение восстановить с умолчанием «Да» (сворачивание в трей сессию не завершает); таймер диспозится. Новых capability нет (45). ADR-0023, тесты `FocusSessionTests.cs` (+21 кейс).
- **Итог проверки S6:** Release 0/0; каталоги 6/210/0/0; статика 54/54; тесты **1079** всего (вне sandbox `1069`/`10`/`0`; в sandbox `1068`/`10`/`1` известный `reg.exe`).
- **S7 (выполнен):** «Снимок установки» без kernel-драйвера (`src/Wc.Core/Applications/InstallSnapshotService.cs`: модели `InstallSnapshot` с обязательным `Dirs`, `InstallSnapshotDiff.ComputeDiff` чистый — `AddedRootFolders` только новые целые папки, схлопнутые до верхнего уровня с полным размером, файлы в старых общих папках отдельно read-only; `IsIncompleteSnapshot` по `Truncated`; `InstallSnapshotCapture` фиксированные корни `pf64`/`pf32`/`roaming`/`local`/`shortcuts` без пользовательского ввода путей, обход только подпапок AppData и наш маленький шум-фильтр `Temp`, `Microsoft\Windows`, `Microsoft\EdgeUpdate`, `.lnk`-only для ярлыков, лимит 400k, reparse/RemoteContent пропуск, HKLM64/32+HKCU Uninstall read-only; `InstallSnapshotStore` через `SafeFileOps` ≤64 МБ с черновиком до установки, `.meta.json` индексом, строгими именами 32-hex GUID и ротацией 20). `NativeProcess.SnapshotProcessTree` (Toolhelp `PROCESSENTRY32W` `SizeConst=260`, `SafeFileHandle`), `ProcessTreeMath` (BFS без рекурсии, циклы/100-процессная цепь, `StepTrackedPids` сохраняет детей умершего лаунчера и потолок 5000). Слежение `.exe` без аргументов / `.msi` через System32 `msiexec /i` с `ArgumentList`, `ProcessSampler.SignatureStatusForPath` перед запуском, 60 мин предел, шаг 2 с, пауза тишины 10 с, кнопка досрочной остановки с предупреждением. `UninstallLaunchPlanner` — `UninstallString` никогда не исполняется: строгий `{GUID}` → `msiexec /x`, иначе System32 `control.exe appwiz.cpl` (fallback `ms-settings:appsfeatures`). Службы/задачи — только выборочное отключение через журнальный брокер (`SetServiceStartup` Manual, `SetStartupTask` false). В `SanitizeRule` добавлена узкая ветка `user.clean.installleftover.*` для литерального локального пути с `MinAgeDays=0` и полным запретом дерева `Windows` (иначе агент не пропустил бы custom rules); локальная проверка `SanitizeRules` требует `rejected.Length==0`. Очистка через elevated брокер `CleanAnalyze` → `CleanPreviewDialog` + подтверждение → `CleanExecute` строго `Mode="Recycle"` с теми же `CustomRules`, `RuleIds` и `ScanSessionId`, проверка фактических полей `CleanExecuteResultDto`. `LeftoverChangeGuard` выявляет новые пользовательские файлы/mtime после `finished+2 мин` (папки по умолчанию не отмечены + warning с умолчанием «Нет»). Флаг `EnableInstallSnapshot` default false (`Diff` + риск-подтверждение импорта). UI: карточка в Центре Windows, сохранённые сессии открываются повторно, `InstallDiffDialog` 4 вкладки. ADR-0024, тесты `InstallSnapshotTests.cs` (+16 кейсов).
- **Итог проверки S7:** Release 0/0; каталоги 6/210/0/0; статика 54/54; тесты **1095** всего (вне sandbox `1085`/`10`/`0`; в sandbox `1084`/`10`/`1` известный `reg.exe`). Новых capability нет (45), `EnableFocusSession` и `EnableInstallSnapshot` оба по умолчанию `false`.
- **S8 (выполнен):** `--cli contract` (`src/Wc.Core/Elevation/CapabilityContractCatalog.cs` — все 45 `WcCapability` по одному разу, `Category` строится из `WcCapabilityPolicy.Categories`, поля/примеры сверены с `BrokerJobs`/`AgentHost`; константы `BrokerOperationSets` используются и в `JobOsRepair` switch, и в контракте — `Op` примеры не расходятся с хендлером). Единая таблица `CliRunner.VerbOptionKeys` для `ValidateVerbOptions` и `CliContract.GetVerbs()` (`src/Wc.App/Cli/CliContract.cs`). Новые verb: `contract` (без запуска агента), `journal list [--limit 1..100]` (display-метаданные, без подписи/записи), read-only `repair status` (без SFC/DISM/CHKDSK), `drivers export --out <dir> --yes` (чистый guard `ValidateDriversExportCommand`: не UNC, не корень тома, вне `Windows` через ставший public `DriverBackupGuard.IsOutsideWindows`; без `--yes` мгновенный `status=needs_confirmation` и exit 2 до брокера; `DriverMaintenancePayload("export", target)`). Типизированные `status` в новых и clean-ответах (`ok`/`failed`/`partial`/`needs_confirmation`/`token_required`/`token_invalid`/`usage_error`) при неизменных exit codes `0/1/2/3`. Одноразовые токены `src/Wc.Core/Settings/CliConfirmationService.cs` (`--request-token` без `--yes` выводит `requestHash`; `--yes --confirm-token <base64>` поглощает атомарно под mutex `Local\OptiBox.AgentTokens` до выполнения; токен 32 байта RNG показывается один раз, на диске только `TokenSha256`/`RequestHash`/`ExpiresUtc`/`Used` в DPAPI CurrentUser файле через `SafeFileOps`; хеш привязан к точным `--preset`/`--rules`/`--elevate`/`--permanent`/`--what-if`/verb — смена любого аргумента инвалидирует токен; срок 5 мин, повтор reject, ошибка хранилища IO/DPAPI/размера — fail-closed false). UI секция выдачи токенов в «Автоматизация и уведомления» (`MainForm.AgentTokens.cs`) с описанием команды из тех же параметров. Папка `skills/optibox-maintenance/` в Git (`SKILL.md` со строгим frontmatter, `references/commands.md`, `references/troubleshooting.md` с рецептом `ProcessStartInfo` и кодом `EnableCli` = 3, `CHANGELOG.md`) — в `app/`/`dist/` и установщик не добавляется. Новых capability нет (45). ADR-0025, тесты `AgentCliContractTests.cs` (+15 кейсов). Обновлены help-текст CLI и README EN/RU (таблица CLI, `ProcessStartInfo`, инструкция ручной установки скилла).
- **Итог проверки S8:** Release 0/0; каталоги 6/210/0/0; статика 54/54; тесты **1110** всего (вне sandbox `1100`/`10`/`0`; в sandbox `1099`/`10`/`1` известный `reg.exe`).
- **S9 (выполнен):** интерактивная «Карта диска» и сводка сбоев за 7 дней. `src/Wc.Core/Status/TreemapLayout.cs` — slice-and-dice на точной целочисленной пиксельной сетке (`RectangleF` из `System.Drawing.Primitives`, разбиение по ближайшей к половине массе байт с чередованием осей X/Y и целочисленным остатком у правого/нижнего соседа — нулевое пересечение и точная сумма площадей без float-дрейфа; лимит `maxDepthItems` с агрегированием переполнения в `__other_aggregate__` без потери площади; `Bytes<=0` и пустой bounds исключены). `DiskUsageService.ReadTree` (`DiskMapNode` с `Children` и `IsSyntheticAggregate`, топ-уровни с точным виртуальным узлом `Остальные папки (M)` с пустым Path — для него действия недоступны; `MeasureTracked` с честным флагом `Truncated` на лимите 250k, защиты от reparse/cloud recall и мгновенная отмена по ct). UI `src/Wc.App/DiskMapDialog.cs` (выбор только Fixed-дисков, «Вверх», двойной клик в папку, отмена при закрытии и `seq`, цвета только через Blend от `UiTheme`, текст от 64×28 и тултип мелких, «Открыть в Проводнике» и «Безопасная очистка…» через существующий `CustomFolderCleanService`+`CleanEngine` Recycle — на `Documents`/`Downloads`/`Windows` показывается отказ политики с причиной без открытия очистки; выбор файлов через `PathChecklistDialog` или предпросмотр при >2000). Сводка сбоев: `src/Wc.Core/Systems/ReliabilitySummaryService.cs` (фиксированный PS `Get-WinEvent` Level 1,2 за 7 дней `-MaxEvents 200`, сжатие текста до 240 символов в PS, честное различие `MinidumpFolderAccessible=false` → `RecentMinidumpCount=null` от нуля дампов, чистый парсер с Object/Array/битыми типами и `Truncated` >200; `ReliabilityClassifier` BugCheck/WHEA/Kernel-Power 41/диск с нейтральными гипотезами в `Loc.Tr`, hex-коды regex `0x...`, группировка повторов по `(ProviderName,Id,Category,Code)`). UI `src/Wc.App/ReliabilitySummaryDialog.cs` по кнопке «Анализ сбоев за 7 дней» на странице «Диагностика» — 3 KPI, топ-20 групп, кнопки к дампам и `eventvwr.exe` (только проверенные пути). ADR-0026, тесты `DiskTreemapAndReliabilityTests.cs` (+25 кейсов).
- **Итог проверки S9:** Release 0/0; каталоги 6/210/0/0; статика 54/54; тесты **1135** всего (вне sandbox `1125`/`10`/`0`; в sandbox `1124`/`10`/`1` известный `reg.exe`). Новых capability нет (45).
- **Следующий этап:** S10 (облачный след места без реколла и шаблон языкового пакета с валидатором).
