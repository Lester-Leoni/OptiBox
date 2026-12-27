# ADR-0025. План v3 S8: самоописывающийся CLI-контракт, одноразовые GUI-токены и OptiBox Agent Skill

- **Статус:** принято
- **Дата:** 2026-12-27
- **Шаг плана:** S8 (`IMPLEMENTATION_PLAN_V3.md`, раздел 10)
- **Базовый коммит:** `70ca27b` (Plan v3 S7)

## Контекст

AI-агенты, вызывающие OptiBox из консоли, раньше должны были «помнить» параметры команд наизусть. Это приводит к дрейфу между версией бинарника и знаниями модели, выдумыванию несуществующих флагов и риску того, что агент сам себе добавит `--yes` для опасного действия без явного согласия пользователя.

## Источники идей и лицензионная чистота (clean-room)

- **Источники идей:** официальный репозиторий Razer `https://github.com/razerofficial/synapse-cli-skills` (Apache-2.0) — самоописывающийся CLI-контракт, типизированные статусы, защищённое подтверждение записи и структура Agent Skill; спецификация Agent Skills `https://agentskills.io/specification` (формат `SKILL.md` с YAML frontmatter и `references/`).
- **Что НЕ копируем:** никакие тексты `SKILL.md` Razer, названия их продуктов/команд, описания полей, troubleshooting, лицензионные тексты Razer или логику их CLI. Все модели C#, `CapabilityContractCatalog`, `CliContract`, `CliConfirmationService` и все тексты `skills/optibox-maintenance/` написаны **полностью с нуля под лицензией MIT OptiBox** и описывают только фактический код OptiBox. Поле `allowed-tools` намеренно не ставится, чтобы не сужать разные агент-хосты.

## Решение

### 1. Каталог контрактов capability (`src/Wc.Core/Elevation/CapabilityContractCatalog.cs`)
- Модели `CapabilityContract(Name, Category, RequiredFeatureFlag, RiskSummary, RequiresExplicitConfirmation, SupportsWhatIfPreview, Fields, PayloadExample, RequiresElevation)` и `PayloadFieldContract(Name, Type, Required, ConstraintDescription)`.
- Все **45** `WcCapability` присутствуют ровно один раз. **`Category` вычисляется из `WcCapabilityPolicy.Categories[cap].ToString()`** — это исключает дрейф категорий между контрактом и реальной политикой брокера (автотест проверяет равенство для каждого из 45 элементов и отсутствие лишних/пропущенных имён).
- Поля и примеры JSON сверены с фактическими `BrokerJobs` и обработчиками `AgentHost` (план прямо требовал не угадывать):
  - `DriverSelection` — поля `Id` (Guid) и `Revision` (int), а payload драйверного обновления — корневой массив `DriverSelection[]`;
  - `ExportDrivers` в `JobDriverMaintenance` выбирается по `capability` и берёт папку из `p.Target` (ветка `p.Op` для export не разбирается, в контракте указано `"Op": "export"` как декларативное имя операции);
  - `EditHosts.Action` — реальные значения `HostsActionKind` (`Add`, `RemoveLine`, `RestoreDefault`) — список в constraint строится из `Enum.GetNames` динамически;
  - `ConfigureWindowsUpdate.Mode` — реальные `ActiveHours` и `Pause` (`WindowsUpdateCenterService.Configure`);
  - `SetServiceStartup.Startup` — реальные разрешённые в агенте значения `Automatic | Manual | Disabled`;
  - `RunOsRepair.Op` — вынесены в константы `BrokerOperationSets` (`SfcScan`, `DismScanHealth`, `DismRestoreHealth`, `ChkdskScan`, `WuRepair`), и `AgentHost.JobOsRepair` switch теперь использует **те же самые константы**, поэтому тест «пример Op входит в набор допустимых операций» проверяет реальный парсер, а не копию строк;
  - `SetDoh.PresetId` пример — проверенный `"cloudflare"` из `DohService.Presets`; `DeleteRestorePoint` явно описан как tombstone, возвращающий `Ok=false`.

### 2. Единый источник ключей и `CliContract` (`src/Wc.App/Cli/CliContract.cs`, `CliRunner.cs`)
- Разрешённые ключи опций вынесены из локального switch в `internal static readonly IReadOnlyDictionary<string, HashSet<string>> VerbOptionKeys` — и `ValidateVerbOptions`, и `CliContract.GetVerbs()` берут множество флагов из этой одной таблицы (тест проверяет совпадение множеств). Внешний `VerbOptionKeys` использует `OrdinalIgnoreCase` (регистр опций не влияет на поведение).
- Существующие поведение и exit codes (`0` ok, `1` error, `2` usage/confirmation, `3` disabled) **не изменены**; добавлено только поле `status` в JSON (`ok`, `failed`, `partial`, `needs_confirmation`, `token_required`, `token_invalid`, `usage_error`) и токенные опции в `clean`/`maintenance` (`request-token` флаг без значения; `confirm-token` потребляет значение в `ParseOptions` вместе с `limit` и `expect-sha256`).
- Новые команды (строго через `switch` и `ValidateVerbOptions`):
  - `--cli contract` — выводит `{ ok: true, status: "ok", schema: 1, optiboxVersion, requiresElevation: false, cli: [...], capabilities: [45] }`. Никаких побочных действий и никогда не запускает брокер/агент. `contract --out x` или позиционный аргумент → `usage_error` (exit 2).
  - `--cli journal list [--limit N]` — read-only метаданные сессий из display-ридера журнала (`sessionId`, `createdUtc`, `startedUtc`, `itemCount`, `canRevert` по наличию `BeforeJson`), лимит `1..100` (по умолчанию 20). Невалидный `N` (`abc`, `0`, `101`) → exit **2** до выполнения команды. `--in` и `--expect-sha256` на `list` отклоняются. Ничего не подписывается и не записывается в журнал. `journal verify` из S5 сохранён без изменений.
  - `--cli repair status` — read-only `OsRepairStatusService.Read()` (`dirty`, `dirtyError`/`dirtyDetail` из существующего поля `OsRepairStatus.Error` — позиционный record не менялся, `minidumpCount`, `minidumps` до 50, `recentErrorCount`, `disks`). Никаких SFC/DISM/CHKDSK. `--yes` на `repair status` отклоняется валидатором (`--yes` не нужен для чтения).
  - `--cli drivers export --out <dir> --yes` — чистая `ValidateDriversExportCommand` проверяет форму пути **до** брокера: обязательный `--out`, абсолютный путь (не UNC `\\`, не корень тома, `Path.IsPathFullyQualified`), не внутри `C:\Windows` через ставший публичным `DriverBackupGuard.IsOutsideWindows`. Невалидный `--in` отсекается таблицей `VerbOptionKeys` для `drivers`. Без `--yes` возвращает `{ ok: false, status: "needs_confirmation" }` и exit **2** — проверено сквозным тестом, что папка не создаётся, брокер не вызывается и ответ мгновенный (<5 с). С `--yes` вызывается `WcCapability.ExportDrivers` (`DriverMaintenancePayload("export", fullDir)`) через `BrokerJobRunner.RunJobs`, доменный результат — `batch.Ok && SimpleResultDto.Ok`.

### 3. Двухслойная модель подтверждения защищённой записи (честная граница: UAC + закрытый брокер)
Токены **не являются границей привилегий ОС** — границей остаются UAC и закрытый брокер агента. Токены решают задачу согласия человека против того, что AI-агент сам допишет `--yes` к команде:

- **Слой 1:** без `--yes` деструктивные CLI-команды по-прежнему отказывают (`status: "needs_confirmation"`, exit `2`).
- **Слой 2 — `CliConfirmationService` (`src/Wc.Core/Settings/CliConfirmationService.cs`):**
  - CLI `--cli clean --preset <p> [--rules ...] --request-token` (без `--yes` и без `--what-if`) выводит `{ ok: false, status: "token_required", requestHash, instruction }` и exit `2`, ничего не удаляя. `--request-token` вместе с `--yes` или `--what-if` — ошибка валидации (exit `2`). `--confirm-token` разрешён только вместе с `--yes`.
  - `requestHash` — SHA-256 от канонической текстовой строки (`ComputeCleanRequestHash`): учитываются `verb` (`clean` или `maintenance` — токены одной команды не подходят к другой), нормализованный пресет, отсортированный список уникальных ID `--rules`, флаги `elevate`, `permanent`, `whatIf` и позиционные аргументы. Флаги обвязки токена (`yes`/`request-token`/`confirm-token`) в хеш не входят — `--yes` лишь активирует предъявление токена при запуске. **Изменение любого параметра (`--rules`, `--preset`, `--permanent`, `--elevate`, `--what-if`) меняет `requestHash`** и инвалидирует токен. Единая функция используется и в CLI, и в GUI.
  - GUI: новая секция «Агентский доступ: одноразовые токены подтверждения (на 5 минут)» в карточке «Автоматизация и уведомления» (`MainForm.AgentTokens.cs`, подключена в `BuildAutomationCard`). Пользователь задаёт **те же параметры** (пресет, правила, elevate, permanent — `permanent` доступен только при включённом `elevate`), видит **полное человекочитаемое описание команды** (`DescribeCleanRequest`) и вычисленный `requestHash` (сверяется с хешем из JSON агента), подтверждает выдачу диалогом и нажимает кнопку «Выдать одноразовый токен на 5 минут».
  - Выдача токена: криптостойкие 32 байта (`RandomNumberGenerator.GetBytes(32)`) → base64. Токен в открытом виде показывается **один раз** в текстовом поле для копирования. На диске (`%LOCALAPPDATA%\OptiBox\agent-confirm-tokens.dat`) хранится список записей `{ TokenSha256, RequestHash, ExpiresUtc, Used = false }` (без открытых токенов!), зашифрованный **DPAPI `ProtectedData` (`CurrentUser`, с entropy)** и записанный через `SafeFileOps.WriteAllBytesNoFollow`. Тест проверяет отсутствие строки токена в байтах файла.
  - Атомарность и одноразовость: чтение и запись хранилища идут под именованным мьютексом `Local\OptiBox.AgentTokens` (обработка `AbandonedMutexException`, таймаут ожидания 10 с). `TryConsume` под мьютексом проверяет запись по SHA-256 токена, `Used == false`, `ExpiresUtc > nowUtc` и точное совпадение `RequestHash`, затем **помечает `Used = true` и сохраняет до возврата `true`** — повторное использование невозможно даже при падении вызывающего после возврата.
  - **Fail-closed:** любые ошибки IO, размера (>256 КБ или нулевой размер существующего файла), reparse-пути, DPAPI (`CryptographicException`), JSON или мьютекса в `TryConsume` перехватываются и возвращают `false` (`token-store-fail-closed:...`) — отказ никогда не превращается в пропуск операции. Если `--confirm-token` отклонён, CLI выводит `{ ok: false, status: "token_invalid", error }` и возвращает **`1` (`ExitError`) до сканирования/брокера/удаления**. При успехе поглощения токен засчитывается как `yes = true`.

### 4. Папка `skills/optibox-maintenance/` (в Git, не в `app/`/`dist/`)
- `SKILL.md` — YAML frontmatter только из разрешённых ключей спецификации (`name`, `description` на русском и английском для точного срабатывания, `license: MIT`, `compatibility`, `metadata` с `version: "1.0.0"`); `allowed-tools` не ставится. Тело на английском (инструкции моделям точнее на английском), краткие русские триггеры в `description` для пользователя. Все 7+ жёстких правил из плана:
  - только локальный shell на Windows (не облачная песочница агента);
  - `OPTIBOX_EXE` или явный путь пользователя — без угадывания `C:\` и без скачивания бинарников;
  - точный рецепт вызова через `ProcessStartInfo` (ловушка `WinExe` exit codes в PowerShell 5.1 — полный работающий сниппет приведён в `references/troubleshooting.md` и в `README`);
  - всегда начинать с `--cli status` и `--cli contract` и опираться на живой JSON;
  - обязательный `--what-if` и показ таблицы/сводки плана человеку перед любой очисткой;
  - никогда `--permanent`; никогда самостоятельно вставленный `--yes`; рекомендуемый путь `--request-token` → GUI согласие человека → `--yes --confirm-token <base64>`;
  - для `drivers export --out` — папку выбирает пользователь, `--yes` только после явного согласия;
  - дословная передача `detail`/`errors`/`warnings` при `status != "ok"` (включая `AuditSkipped`/`AuditWriteFailures`); никаких обходов через `reg delete`/`reg add`, `takeown`, `icacls`, остановку служб Windows; никаких GUI-установщиков, удаления точек восстановления или Sysprep.
- `references/commands.md` — таблица, первая колонка содержит ровно имена verb из `CliContract` (офлайн-тест парсит таблицу в backticks и проверяет двустороннее совпадение с `CliContract.GetVerbs()`); описание полей `ok`/`status` и фиксированных exit codes `0/1/2/3`.
- `references/troubleshooting.md` — точный сниппет `ProcessStartInfo` с `ExitCode` (не `$LASTEXITCODE`), `EnableCli = false` (проверенный фактический ответ `{"ok":false,"error":"CLI отключён в настройках (EnableCli)."}` и exit `3`), отмена UAC, блокировка `reg.exe` песочницей (не обходить), причины `token_invalid` и смысл `AuditSkipped`/`AuditWriteFailures`.
- `CHANGELOG.md` — версия `1.0.0` с датой `2026-12-27`.
- В поставку `app/`/`dist/` скилл **не копируется**, установщик не пишет в домашние папки конфигов агентов. Ручная инструкция копирования добавлена в `README.ru.md` и `README.md`.

## Безопасность и обратимость

- Новых `WcCapability` = **0** (45). Изменения в `CapabilityContractCatalog` — только описание; агент получает лишь переиспользованные константы `BrokerOperationSets` для существующих веток `switch` (никаких новых операций ремонта не добавлено).
- Запись файла токенов — только через `SafeFileOps`; токены DPAPI CurrentUser; `Used` атомарно под мьютексом; таймаут/ошибка хранилища всегда fail-closed.

## Проверка и критерии приёмки

- `tests/Wc.Tests/AgentCliContractTests.cs` — **15 тестовых кейсов** (минимум 14): ровно 45 имён без дублей, категории из `WcCapabilityPolicy`, валидность каждого `PayloadExample` JSON, сверка `Op`/`Action` примеров с константами/enum хендлеров, `CliContract` == `VerbOptionKeys` по множествам флагов, сквозной `CliRunner.Run(["--cli","contract"])` (JSON 45 capabilities и `VerbOptionKeys.Count` CLI verbs), `ValidateVerbOptions` по всем новым кейсам (`contract`, `journal list --limit` границы/мусор, `drivers export` форма и `--in`/`--out` запреты, `repair status` без `--yes`, токенные комбинации), чистый `ValidateDriversExportCommand` (`needs_confirmation` без `--yes`, отказы Windows/UNC/корень тома), сквозной `drivers export` без `--yes` (мгновенный возврат 2, `status=needs_confirmation`, папка не создана), `journal list` exit 0, хеши от каждого параметра (order-insensitive набор правил, но отличаются состав/preset/permanent/elevate/whatIf), токены (одноразовость, replay `token-already-used`, истечение 5 мин, mismatch хеша, невалидный токен, отсутствие plaintext токена в файле, corrupt DPAPI store и oversize store fail-closed), существование файлов скилла, белый список верхнеуровневых ключей frontmatter, двустороннее совпадение таблицы `commands.md` с `CliContract`, документирование реального кода `EnableCli` = 3 и EN-пары.
- Полный офлайн-гейт перед локальным коммитом S8: Release `0/0`, каталоги `6 файлов / 210 записей / 0/0`, статика `54/54`, `.trx` — **1110** всего (вне sandbox `1100`/`10`/`0`; в sandbox `1099` passed / `10` skip / `1` известный отказ `reg.exe`). Capability остаётся **45**.
