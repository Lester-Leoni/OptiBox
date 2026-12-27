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
   - `OptiBox.exe --validate-catalogs catalog` и embedded — `4 file(s), 168 entries, errors 0, warnings 0`.
   - `tests\ReleaseSafety.Static.ps1` — `[OK] 54 static release checks`.
   - `Wc.Tests` — `830` пройдено, `10` пропущено (`[LiveFact]`), `0` провалено (`840` всего).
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
| `src/Wc.Core/` | Да | Ядро (`94` `.cs` файла): каталоги, брокер, журнал, очистка, утилиты, локализация |
| `src/Wc.Agent/` | Да | Dev/test-хост для `AgentHost` (`1` `.cs` файл) |
| `src/Wc.App/` | Да | WinForms UI (`27` `.cs` файлов, `asInvoker`, single-file `OptiBox.exe`, Clean Dark UI) |
| `catalog/` | Да | `privacy.json` (`61`), `cleaning.json` (`75`), `apps.json` (`32` + `40` `protectedPackages`), `SCHEMA.md`, `i18n/en.json` (`168` заголовков + `13` групп) |
| `tests/` | Да | `ReleaseSafety.Static.ps1` (`54` проверки) + `Wc.Tests/` (`57` `.cs` файлов, `840` тестов) |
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

1. **Привилегии (`Elevation/`):** `OptiBox.exe` всегда `asInvoker`. Elevated-режим (`--agent`) принимает только закрытый enum `WcCapability` (`27` операций), Named Pipe с ACL + mutual PID + `ConstantTimeEquals` на `ParentSecret` и SHA-256 заданий. Legacy `--session` запрещён в production (`CallerBindingRequired()`).
2. **Единые точки записи и обратимость (`Primitives/`, `Changes/`, `Journal/`):** все записи ОС идут через `Primitives/` (кроме `Settings/MaintenanceReminder.cs` и удаления пустых оболочек ключей в `Customize/CustomizeService.cs`). Каждое `ChangeKind.Change` обязано иметь `IRevertStep`. Журнал — DPAPI + HMAC-SHA256 с конфликт-чувствительным откатом.
3. **Файловая безопасность (`Clean/`, `Platform/`):** никогда не использовать сырые `File.WriteAllText`/`AppendAllText` на постоянных файлах — только `SafeFileOps` (fail-closed `IsReparsePoint`, проверка предков до `CreateDirectory`). `ProcessProbe` с `ArgumentList` и единым таймаутом на stdout/stderr/exit вместо `ReadToEnd()` до `WaitForExit()`. В `UsbDriveService` защищён том и `PhysicalDiskNumber` ОС; `AllowAndEjectMedia()` вызывается только после размонтирования всех томов. В `FileLockInspector` kill разрешён только при подтверждённом `StartTimeUtc` и живом имени процесса.
4. **Каталоги (`catalog/` + `CatalogValidator.cs`):** все `168` записей имеют `defaultSelected: false`; в рантайме читаются только встроенные копии; `apps.json` ↔ `AppxService.ProtectedPackages` синхронизированы `40/40`; все `168` заголовков и `13` групп покрыты `catalog/i18n/en.json`.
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
  2. Пакетное обновление WinGet не переведено в elevated-брокер, чтобы не расширять закрытый enum `WcCapability` (`27` операций, см. §4.1).
- **Открытые пункты для аудита:**
  1. Поведение и вёрстка главной карточки «Обычная очистка» с чекбоксом `HomeBrowserCaches` на узких окнах и DPI 125–200%.
  2. Проверить рост хэндлов (`~1112 → 1225`) на длинной сессии с WinGet COM API.
  3. Проверить скорость и UI при повторной боевой очистке «мимо корзины» (в предыдущем прогоне: `Permanent` ≈ `469 файлов/с`, `Recycle` ≈ `77 файлов/с`).
