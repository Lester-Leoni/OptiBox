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
   - `Wc.Tests` — `817` пройдено, `10` пропущено (`[LiveFact]`), `0` провалено.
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
| `tests/` | Да | `ReleaseSafety.Static.ps1` (`54` проверки) + `Wc.Tests/` (`57` `.cs` файлов, `827` тестов) |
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
