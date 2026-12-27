# Комплексный аудит OptiBox (актуальное рабочее дерево)

- **Дата:** 2026-12-27
- **Каталог:** `D:\Desktop\WinControl`, ветка `main`, `HEAD = be47c80` (опережает `origin/main` на 1 коммит).
- **Версия:** `3.0.0-alpha18` (`VERSION.txt`).
- **Важно о предмете аудита:** рабочее дерево содержит **незакоммиченные** изменения — `47` изменённых отслеживаемых файлов (`+1 944 / -347` строк по `git diff --stat`) и `51` новый проектный untracked-файл (без `.workbuddy-ai`). Это волна «План v2» (W0–W16, второй проход) и незавершённая интеграция исправлений предыдущего аудита. Аудит относится к **фактическим файлам на диске**, а не к `origin/main` и не к зелёному прогону в `AGENTS.md`.
- **Существующий `AUDIT_REPORT.md`:** не перезаписывался; это отчёт более раннего прохода по другому срезу. Его выводы перепроверены на текущем коде (см. §4).
- **Границы безопасности:** live-OS тесты (`WC_RUN_LIVE_TESTS` / `WC_RUN_SYSTEM_TESTS`), установщик, изменение реестра/служб/VSS/USB и публикация пакета **не выполнялись**. Из живых команд ОС выполнялся только read-only `pnputil.exe /enum-drivers`. Файлы исходников агентом не изменялись; сборка штатно создала/обновила только `bin`/`obj`/`TestResults`.

---

## 1. Резюме

OptiBox сохраняет **сильную базовую архитектуру безопасности**: WinForms UI работает под `asInvoker` (`src/Wc.App/app.manifest:8`), повышение прав идёт через короткоживущий `--agent` по Named Pipe с ACL, проверкой PID клиента/сервера, секретом сравнения в константное время, SHA-256 заданий и проверкой родительского образа. Закрытый enum содержит **43** привилегированные возможности; все 43 присутствуют и в `WcCapabilityPolicy.Categories`, и в диспетчере `AgentHost.ExecuteJob`. Каталоги вшиваются в бинарник и проходят строгую валидацию; удаление мусора двухфазное, по закреплённым хэндлам и идентичности файла; журнал защищён DPAPI + HMAC-SHA256; production-отказ при нечитаемом/подменённом ключе и записи `journal.index` теперь работает fail-closed. В `src/` не найдено сырых `File.WriteAllText` / `File.AppendAllText` (проверено поиском по `.cs`), все `.ps1` с кириллицей сохраняют UTF-8 BOM.

**Новый «План v2», добавленный большим пластом без коммита и live-проверки, заметно проседает относительно качества старого ядра.** В нём найдены:

- опасные расширения привилегированных возможностей, принимающих произвольные пути от вызывающего (`RestoreDriverPackage` и `SecureWipe`) с слабой проверкой reparse/backup/идентичности файла;
- две заявленные пользовательские функции — **перенос папок профиля и смена обоев** — которые гарантированно падают до мутации из-за записи в non-elevated журнал без открытой сессии;
- системное расхождение контракта `Ok` в брокере: доменный отказ (`SimpleResultDto(false)`, неудачное удаление файлов) не переводится в ошибку задания, а `JobSetDns` возвращает `Ok=true` даже при частичной ошибке IPv6;
- таймауты/дедлайны, которые не проникают внутрь блокирующих COM-вызовов WUA и ряда циклов, с реальным риском «осиротевшего» elevated-агента;
- ложная диагностика dirty-bit ОС, потеря одиночных элементов PowerShell JSON, пустые версии драйверов на реальном выводе `pnputil`, побочные эффекты CLI и нагрузка `O(N)` записей в trace-лог при очистке.

### Сводка по критичности

| Приоритет | Количество | Характер риска |
|---|---:|---|
| **P0 — Критические** | **0** | Удалённых RCE, прямого повышения прав произвольным локальным процессом через открытый pipe или обхода HMAC-подписи журнала не найдено. |
| **P1 — Высокие** | **5** | Два пути confused-deputy/деструктивного выхода за пределы цели через broker payload; 2 полностью неработающие функции с мнимым журналированием; ложный `Ok=true` на уровне брокера/DNS; осиротевший elevated-агент и несовместимые бюджеты таймаутов. |
| **P2 — Средние** | **14** | CLI/планировщик и честность кодов возврата, отмена/мусор до 16 ГиБ при затирании, ложный dirty-bit и потеря JSON-элементов, парсер драйверов, просадки производительности, COM/handle-утечки, зависания/реентерабельность UI, неполный diff профиля, подменяемая метка «Microsoft» у процесса, частичный DoH-откат, правила очистки при активном обновлении, неполный catalog-gate, ошибки удаления задачи, release-гигиена. |
| **P3 — Низкие** | **6** | Хрупкость парсера/загрузчика INI, пункты контекстного меню без аргумента, частичная потеря результатов отката и `O(N²)` перезапись журнала, несогласованная обратимость питания/сети, анализаторы/lock-файлы/preflight runtime, локализация. |

**Общая оценка готовности:** базовое ядро и старые контуры приватности/очистки — в хорошем состоянии; **незакоммиченный слой «План v2» в текущем виде не готов к релизу и требует закрытия P1 и ключевых P2 до публикации пакета**. Отдельно: текущая Git-ветка и CI на `origin/main` вообще не проверяют этот слой, потому что он не закоммичен.

### Оценка по запрошенным направлениям

| Направление | Оценка | Ключевые основания |
|---|---|---|
| Архитектура | Хорошо в ядре, перегружена на периферии | Разделение `Wc.Core` / `Wc.Agent` / `Wc.App`, закрытые capabilities; минус — `MainForm` как god-object (16 partial-файлов, 10 766 строк), `AgentHost` как статический класс на 1 771 строку со смешением диспетчеризации, джобов и static-полей состояния. |
| Качество кода | Среднее+ | `Nullable enable`, 0 предупреждений сборки, сильные примитивы; но много пустых/комментарных `catch` (в `src/` около 30 пустых и ~90 комментарных), дублирование DTO/проверок, часть сервисов проверяется только по allowlist, а не end-to-end. |
| Безопасность | Хорошо в транспорте, уязвимо в новых джобах | Транспорт pipe и журнал сильные; новые `RestoreDriverPackage` и `SecureWipe` принимают чрезмерно широкие caller-controlled пути; флаги `EnableSecureWipe`/`EnableWindowsUpdateWrites`/etc. проверяются только в UI. |
| Производительность | Удовлетворительно | Хорошие `FileScanner` без reparse-обхода, batch Recycle по 200, кэш `SkipIfRunning`; минус — trace+pipe прогресс на каждый файл (до 250k), повторные открытия хэндлов, новый STA-поток на каждый chunk, `O(N×D)` обход `FileRepository`, `O(N²)` перезапись JSON сессии журнала. |
| Обработка ошибок | Неравномерная | Сильный fail-closed журнал/бэкап/каталоги; но потеря доменного `Ok` в брокере, частичные мутации со статусом `Refused` без отката, тихие `catch` в удалении задач и бесплатном затирании. |
| Зависимости | Хорошо | Известных уязвимых NuGet-пакетов **0**; версии заданы явно; есть мелкие обновления, нет `packages.lock.json`, подавлен `NU1701` у InProcCom, `TreatWarningsAsErrors=false`. |
| Тестовое покрытие | Широкое по unit, узкое в новых джобах и live-контурах | 887 тестов, но часть новых тестов проверяет только форму DTO/allowlist; целый ряд сервисов имеет 0 прямых упоминаний в тестах; CI на `windows-latest` пропускает дополнительно до 10 `[NonElevatedFact]`; новых live-тестов для elevated-джобов нет. |

---

## 2. Что фактически выполнено и результат офлайн-проверки

### 2.1. `build.ps1 -SkipPublish`

Команда: `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -SkipPublish` (через PowerShell, без live-флагов).

| Этап | Фактический результат |
|---|---|
| SDK | `10.0.405` (пин `global.json`: `10.0.404`, `rollForward: latestPatch` — допустимо) |
| `Wc.Core`, `Wc.Agent`, `Wc.App`, `Wc.Tests` (`Release`) | Сборка успешна, **0 ошибок, 0 предупреждений** |
| `--validate-catalogs catalog` | `4 file(s), 174 entries, errors 0, warnings 0` |
| `--validate-catalogs` (embedded) | `4 file(s), 174 entries, errors 0, warnings 0` |
| `tests/ReleaseSafety.Static.ps1` | `[OK] 54 static release checks` |
| `Wc.Tests` | **876 пройдено, 10 пропущено, 1 провалено, всего 887**, длительность ~4 мин 35 с |
| Итог скрипта | Ошибка `Tests failed` на шаге `build.ps1:139` |

TRX этого прогона: `tests/Wc.Tests/TestResults/release-7756c4eaeebe4a1f8381e01f776ed3e2.trx`.

**Причина единственного падения:** `Wc.Tests.ApplyEngineTests.Execute_TargetedBackup_CapturesAffectedKey` → `SafetyGateException` в `ApplyEngine.RequireCompleteBackup` (`ApplyEngine.cs:376-383`). Среда выполнения вывела прямое сообщение:

> `PROGRAM BLOCKED BY SECURITY POLICY ... - reg.exe (C:\WINDOWS\system32\reg.exe)`

Песочница запрещает запуск `reg.exe`; обход не предпринимался. Это **не подтверждённая регрессия кода экспорта**, но `build.ps1 -SkipPublish` в подобном окружении красный. Побочный положительный вывод: когда `reg.exe` не смог отработать, `RequireCompleteBackup` корректно остановил применение **до** мутаций — fail-closed gate сработал. Тест нужно повторить на машине/VM, где `reg.exe` разрешён.

10 пропущенных тестов — ровно ожидаемый список `[LiveFact]` из `build.ps1:145-159`; неожиданных пропусков нет.

### 2.2. Зависимости NuGet

Выполнен `dotnet list package --vulnerable --include-transitive` и `--outdated` для всех проектов (источник `https://api.nuget.org/v3/index.json`):

- **Уязвимые пакеты:** 0 во всех трёх проектах (`Wc.Core`, `Wc.App`, `Wc.Tests`).
- **Доступные обновления:**
  - `System.Security.Cryptography.ProtectedData`: `11.0.0` → `11.0.1` (обновление patch);
  - `Microsoft.WindowsPackageManager.InProcCom`: `1.29.380` → `1.30.320` (`ComInterop` тоже `1.29.380` — обновлять строго парой одной версии);
  - `Microsoft.NET.Test.Sdk`: `18.12.0` → `18.13.0`; `xunit.runner.visualstudio`: `4.0.1` → `4.0.2` (пакет `xunit` остаётся `2.9.3`, сочетание работает — тесты исполняются).

### 2.3. Безопасные эмпирические проверки

1. **Чистая семантика PowerShell (без изменений системы):** выражение `$s -match 'dirty|грязн'` вернуло `True` и для `"Volume - C: is Dirty"`, и для `"Volume - C: is NOT Dirty"`. А `@($one) | ConvertTo-Json` для одного элемента вывело JSON-объект `{...}`, а не массив `[...]`.
2. **Read-only запрос реального `pnputil.exe /enum-drivers`:** на машине 55 OEM-пакетов, блоки разделены пустыми строками, но строка версии реально имеет вид `04/08/2024 6.0.0.89` (дата + пробел + версия). Точная симуляция алгоритма `ParseEnumDrivers` на этом выводе дала 55 строк с `Version = null` и `Date = "04/08/2024 6.0.0.89"` у всех пакетов. Сырые байты stdout — ANSI CP1251 (кириллические последовательности невалидны как UTF-8: 6 100 высоких байтов → 6 100 `U+FFFD` при UTF-8 декодировании).

---

## 3. Сильные стороны и подтверждённые инварианты

- **Изоляция привилегий:** `asInvoker` + `uiAccess=false` (`app.manifest:8`); `--agent` решается до инициализации WinForms на MTA-потоке (`Program.cs:63-70`); CLI и `--validate-catalogs` тоже отделены от WinForms.
- **Аутентификация pipe:** ACL пользователя + SYSTEM + Administrators (`PipeBrokerProtocol.cs:43-67`), сервер сверяет `GetNamedPipeClientProcessId` с PID порождённого child (`Broker.cs:456-461`), агент сверяет PID сервера с `parentPid` и реальный kernel parent PID с `parentPid` + совпадение пути и SHA-256 образа (`AgentHost.cs:151-174, 445-495`). `ParentSecret` сравнивается через `CryptographicOperations.FixedTimeEquals` (`AgentHost.cs:477-485`), хэш заданий фиксирован в UAC-командной строке (`AgentHost.cs:238-242`). Legacy `--session` в shipped `OptiBox` закрыт даже без прав администратора (`AgentHost.cs:36-41, 156-160`).
- **Закрытый диспетчер:** все 43 значения `WcCapability` имеют классификацию и ветку исполнения; неизвестные строки отклоняются (`Broker.cs:125-133, 558`). При `Keyless` и `Tampered` блокируются все категории, кроме `ReadOnly` и `JournalRepair` (`Broker.cs:128-133`, `AgentHost.cs:292-317`), это покрыто тестом `Agent_KeylessJournal_RefusesDestructiveJobAtBatchEntry`.
- **Журнал:** `Prune` работает по `ReadListing(strict: true)` и чистит индекс только для реально удалённых строго проверенных ID (`Journal.cs:440-456`); запись `journal.index` с `flushToDisk: true` и броском ошибки в production до мутаций (`Journal.cs:108-136`); сессии пишутся через `WriteAllBytesNoFollow` с `Flush(true)` + `WriteThrough` на временном файле (`SafeFileOps.cs:82-119, 214-224`); подпись HMAC поверх DPAPI и проверка `AfterJson` в `RevertSession` сохранены.
- **Файловое удаление:** `SafeDeleter` проверяет reparse/offline/hardlink (`nNumberOfLinks == 1`), итоговый путь дескриптора (`FinalPathOf`), volume/file ID и время создания перед удалением по хэндлу (`SafeDeleter.cs:86-120, 123-153`); write-ahead `intent` в аудите записывается с `flushToDisk: true` и без него permanent-удаление не выполняется (`SafeDeleter.cs:131-133, 406-431`). Производный ключ аудита закэширован, а не пересчитывается на каждую строку (`SafeDeleter.cs:384-392`).
- **Безопасность PowerShell и установщика:** все `.ps1` с кириллицей имеют UTF-8 BOM (проверено); 54 статические проверки проходят; установщик не импортирует сертификаты, проверяет владельцев/ACL/хэши/подписи, удаляет только файлы из receipt и не трогает точки восстановления; Win32-удаление по отображаемому имени WinGet больше не вызывается (`MainForm.Apps.cs:712-719`).

---

## 4. Статус проблем предыдущего аудита (`AUD-01`…`AUD-17`)

Результаты прежнего отчёта нельзя копировать в новый без проверки: часть исправлена качественно, но 5 пунктов закрыты только частично, причём по `AUD-06` исправление ядра потерялось в адаптере агента.

| ID прежнего аудита | Статус на текущем дереве | Подтверждение / остаток |
|---|---|---|
| AUD-01 (`Prune` принимал неподписанные сессии) | **Закрыто** | `Journal.cs:448` использует `strict: true`; тест `Prune_IgnoresUnsignedPlantedSessions_...` проходит. |
| AUD-02 (тихий сбой `journal.index`) | **Закрыто** | Production бросает исключение до мутаций (`Journal.cs:127-134`), тест проходит. Мелкий остаток: `Persist(next)` выполняется до `AppendIndex` (`Journal.cs:100-101`), поэтому после отказа индекса на диске остаётся пустой orphan-файл сессии. |
| AUD-03 (ключ аудита на каждую строку) | **Закрыто в основном** | `Lazy`-кэш на `SafeDeleter` (`SafeDeleter.cs:384-392`), тест проходит. Нюанс: кэш живёт дольше одного пакета при повторном использовании `CleanEngine` и не сбрасывается в `ResetEngineForTests` (P3). |
| AUD-04 (таймаут и осиротевший elevated-агент) | **Частично открыто (P1, H-05)** | В `Clean` и цикл `RemoveBloatware` добавлен `DeadlineExceeded()`, родитель шлёт cancel. Но блокирующие WUA COM `Install`/`Download`, `ProcessProbe` и ряд джобов дедлайн игнорируют; бюджеты не покрывают сумму внутренних таймаутов. |
| AUD-05 (потеря результатов пакета) | **Частично открыто (P1, H-04; P3, L-03)** | `FailureFromResults` сохраняет `AllResults` (`Broker.cs:333-351`). Однако `ResultItem.Ok` ставится без учёта доменного результата, поэтому большинство доменных сбоев вообще не считаются ошибкой задания; `SafetyGateException` прерывает цикл с неполным списком. |
| AUD-06 (DNS IPv6 / частичный успех) | **Частично открыто (P1, H-04)** | `DnsService.ApplyCore` и `DnsRevertStep` теперь проверяют IPv4+IPv6 и ставят `IsError=true` — тест проходит. Но `JobSetDns` игнорирует `change.IsError` и отдаёт `SimpleResultDto.Ok=true` (`AgentHost.cs:1149`). |
| AUD-07 (`Keyless` не блокировал irreversible джобы) | **Закрыто** | `WcCapabilityPolicy` блокирует всё кроме ReadOnly/JournalRepair при `Keyless` и `Tampered`, регрессионный тест проходит. |
| AUD-08 (Win32-удаление по display name) | **Закрыто** | `TryUninstallAsync` удалён из пути UI; не-MSI desktop программы направляются в `ms-settings:appsfeatures` (`MainForm.Apps.cs:669-725`). |
| AUD-09 (`Flush()` без сброса на диск) | **Закрыто в основном** | `WriteAllBytesNoFollow` всегда делает `Flush(true)` + `WriteThrough`; индекс и `intent` аудита передают `flushToDisk: true`. |
| AUD-10 (WinGet InProc COM/handles) | **Частично открыто (P2, M-06)** | Появился `SharedManager` и `ReleaseCom`, но часть объектов не освобождается, а время жизни `CatalogPackage` после `ReleaseCom(connect)` сомнительно; стресс-теста handles нет. |
| AUD-11 (legacy `--session` в non-elevated production) | **Закрыто** | Для EntryAssembly `OptiBox` `LegacySessionFileModeAllowed=false` (`AgentHost.cs:39-41, 156`), тест проходит. |
| AUD-12 (синхронные операции на UI-потоке) | **Закрыто по исходным точкам; новые появились** | `CheckJournalIntegrity` идёт через `StartConfirmedOperation`, проверка блокировок — через `RunInspectAsync`. Новые синхронные вызовы в новых страницах см. M-07. |
| AUD-13 (fire-and-forget без наблюдения ошибок) | **Закрыто по исходным точкам** | Добавлены `RefreshUsbDrivesSafelyAsync`/`RefreshWslSafelyAsync`, обработка faulted в `RefreshJournalListAsync`. |
| AUD-14 (контексты каталогов автозапуска) | **Закрыто** | Предыдущий `catInfo` освобождается до смены, текущий — в `finally` (`StartupInventory.cs:285-301`). |
| AUD-15 (`WaitForExit(3000)` игнорировался) | **Закрыто** | Результат проверяется и возвращается честный статус (`FileLockInspector.cs:168-171`). |
| AUD-16 (COM WUA не освобождались) | **Частично открыто (P2, M-06)** | Освобождаются top-level объекты `session/searcher/result/updates/installer`, но не все per-item и коллекции вложенных вызовов; тестов handles нет. |
| AUD-17 (сырой `Deserialize<T>(...)!` в UI) | **Закрыто по основному пути** | Введён `BrokerResponse.Parse/ParseAt` с защитой от `JsonException`/`NotSupportedException` и тестами (`BrokerResponse.cs`, `AuditRegressionTests.cs:175-195`). |

---

## 5. Проблемы P1 — высокой критичности

### H-01. Elevated `RestoreDriverPackage` принимает произвольный каталог (и junction), а gate бэкапа перед удалением проверяет лишь наличие любого `.inf`

- **Категория:** безопасность / confused deputy, целостность драйверов.
- **Риск:** **Высокий (P1)**. Предусловие эксплуатации: возможность передать свой payload в брокер (например, код того же пользователя внедрился в non-elevated процесс `OptiBox.exe` — его нетрудно открыть через `OpenProcess` с medium IL — и вызвал `BrokerJobRunner`; либо будущий альтернативный вызывающий брокера). Прямое подключение чужого процесса к pipe заблокировано ACL/PID/secret, поэтому это **не сетевой RCE и не безусловный LPE из пустого места**, но это обход смысла закрытых server-side allowlists, ради которых агент не доверяет UI.
- **Где:**
  - `src/Wc.Core/Elevation/AgentHost.cs:1242-1255` — `RestoreDriverPackage`;
  - `src/Wc.Core/Elevation/AgentHost.cs:1258-1268` — `DeleteDriverPackage`;
  - `src/Wc.Core/Elevation/Broker.cs:170` — свободный `DriverMaintenancePayload(string Op, string? Target = null, string? InfName = null)`.
- **Суть:**
  1. В `RestoreDriverPackage` проверяется только `Path.IsPathFullyQualified`, `Directory.Exists` и наличие хотя бы одного `*.inf`, плюс строковый запрет префикса `C:\Windows`. **Не вызываются** ни `SafeFileOps.IsReparsePoint`, ни проверка предков через `EnsureSafeDirectory` (в отличие от `ExportDrivers` строкой 1236). Папка в профиле пользователя может быть junction на другой каталог или измениться между проверкой и запуском `pnputil`.
  2. Выполняется `pnputil /add-driver <backup>\*.inf /install` от имени администратора. Флаг `/install` сразу ставит драйверы на подходящие устройства, а не только staging в DriverStore. Проверки происхождения пакета из ранее сделанного OptiBox export, манифеста, хэшей и цифровой подписи INF/CAT нет. Для локального злоумышленника с подготовленным пакетом подписанного уязвимого драйвера (BYOVD-сценарий, если подпись принимается ОС) это готовый elevated-примитив установки драйвера.
  3. В `DeleteDriverPackage` «проверка бэкапа» (`Directory.EnumerateFiles(p.Target, "*.inf").Any()`) выполняется для **любой** папки с **любым** `.inf`. Она не доказывает, что конкретный `oemNN.inf` экспортирован или что в каталоге лежит его резервная копия. Затем сразу вызывается `/delete-driver oemNN.inf /uninstall /force`, без gate точки восстановления. Ошибка удаления/неполный бэкап оставляет устройство без работающего драйвера.

**Рекомендация по исправлению:**
1. Не принимать произвольный путь для restore/delete в broker payload. Ввести управляемое приложением хранилище бэкапов драйверов (например, под `%ProgramData%\OptiBox\DriverBackups\<guid>` с admin-only ACL и защищённым от пользовательской записи каталогом) и передавать в payload только `Guid backupId`.
2. При экспорте писать подписанный/HMAC или admin-protected `manifest.json`: список `{ PublishedName, OriginalName, RelativeInfPath, Sha256, DriverVersion }`. Перед restore/delete проверять по манифесту наличие **именно** удаляемого пакета и сверять SHA-256 `.inf`/сопутствующих файлов (при restore — полный комплект INF+SYS+CAT, не один INF).
3. Проверять `SafeFileOps.EnsureSafeDirectory` и `IsReparsePoint` на каждом предке до вызова `pnputil`, затем проверять окончательный путь открытого каталога/файлов; не передавать маску `*.inf` из пользовательского каталога — передавать конкретные проверенные пути `.inf` пакета (`ArgumentList`, по одному вызову или явный закрытый список файлов).
4. Restore по умолчанию делать staging (`/add-driver` без `/install`) и лишь по отдельному явному согласию `/install`; перед `DeleteDriverPackage` пропускать через `RestorePointGate.Check` (fail-closed `SafetyGateException`).
5. Добавить тесты: payload с junction-папкой, чужой папкой с посторонним `dummy.inf`, неполным набором файлов экспорта и несовпадающим хэшем отклоняется до запуска `pnputil`.

---

### H-02. Elevated `SecureWipe` допускает запись/удаление чужих и системно-защищённых файлов вне `C:\Windows` и уязвим к TOCTOU между проверкой и открытием

- **Категория:** безопасность / необратимая порча данных повышенными правами.
- **Риск:** **Высокий (P1)**. Предусловие то же, что в H-01: caller-controlled payload в брокере. Легитимный пользователь через UI тоже может выбрать файл, на который у него нет прав записи, но агент администратора всё равно перезапишет — при этом политика, призванная ограничивать цели, не защищает эти каталоги.
- **Где:**
  - `src/Wc.Core/Elevation/AgentHost.cs:1601-1615`;
  - `src/Wc.Core/Clean/SecureWipeService.cs:18-39, 55-93`;
  - `src/Wc.Core/Clean/DeletionPathPolicy.cs:94-137, 162-175`;
  - `src/Wc.Core/Clean/SecureWipeService.cs:70` — сырой `new FileStream(path, FileMode.Open, FileAccess.Write, ...)`.
- **Суть:**
  - `IsAllowedTarget` вызывает `DeletionPathPolicy.IsAllowedFile`, который проектировался как защита корней правил очистки. Он отвергает только **сам корень** `Program Files`/`ProgramData`/профиля (`protectedRoot` сравнивается на равенство, строки 119–126), но разрешает **всех потомков**, например `C:\ProgramData\<Service>\config.ini`, `C:\Program Files\<App>\app.exe`, файлы других пользователей (`C:\Users\Other\...`), файлы `C:\Boot\...`. Список `SensitiveFinalSegments` блокирует лишь несколько точных имён (Desktop, Downloads, Login Data и т.п.). `C:\bootmgr` или `C:\Windows\SoftwareDistribution\Download\...` (whitelist Windows internal targets) также проходят проверку.
  - Проверка пути строкой и `IsReparsePoint(path)` выполняется **до** открытия `new FileStream`. Этот конструктор идёт по симлинкам/reparse, не передаёт `FILE_FLAG_OPEN_REPARSE_POINT`, не проверяет `nNumberOfLinks` и итоговый путь по хэндлу. Подмена родительского каталога junction после проверки (атакующему не нужно создавать symlink файла — junction на каталог достаточно) или подмена файла в разделяемом каталоге позволяет перенаправить затирание на другой путь. После закрытия `File.Delete(path)` снова работает по строковому пути.

**Рекомендация по исправлению:**
1. Не переиспользовать `DeletionPathPolicy` как политику secure wipe. Сделать отдельную узкую `SecureWipeTargetPolicy`: запрет Windows, `ProgramFiles`, `ProgramFiles(x86)`, `ProgramData`, `C:\Boot`, `bootmgr`, `System Volume Information`, `$Recycle.Bin`, профилей других SID и чужих корневых папок; запрет системным защищённым файлам по атрибутам/ACL владельца.
2. Открывать файл **один раз** по образцу `SafeDeleter.OpenPinned` (`CreateFileW` с `FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_WRITE_THROUGH`, без `ShareDelete`, доступ `GENERIC_WRITE` или `DELETE` по этапу), затем на самом хэндле проверять `GetFileInformationByHandle`/`Ex`: не каталог, не reparse, `nNumberOfLinks == 1`, `FinalPathOf(handle)` совпадает с ожидаемым и проходит политику. Все проходы записи делать в этот открытый хэндл (`SetLength`/`Position=0`/`Write`), а удаление — `SetFileInformationByHandle(FileDispositionInfoEx)` по тому же хэндлу, без повторного `File.Delete(path)`.
3. Привязать выбранные в UI файлы к проверенной сессии выбора (например, список `{Path, Volume, FileId, CreationTime, Sha256?}` в подписанном плане), а не доверять голому массиву строк на execute.
4. Флаг `EnableSecureWipe` трактовать в документации честно: либо он только UX-переключатель (тогда убрать формулировку защитной границы), либо агент должен получать отдельное явное согласие на конкретный пакет.
5. Тесты: junction-подмена родителя, hardlink (`nLinks > 1`), файл в `ProgramData`/`Program Files`/другом профиле и путь в whitelist `Windows\Temp` вне явного согласия отклоняются.

---

### H-03. Перенос пользовательской папки и смена обоев из UI гарантированно падают в журнале до выполнения операции

- **Категория:** функциональность / обработка ошибок / ложное обещание журнала.
- **Риск:** **Высокий (P1)** для релиза функций — заявленные кнопки не выполняют свою функцию ни в одном стандартном сценарии. Тесты это не ловят, потому что вызывают только валидаторы и `ApplyEngine.CreateRevertStep`, а не реальный `Relocate`/`Set` из контекста UI.
- **Где:**
  - `src/Wc.App/MainForm.cs:191` — `_engine = new ApplyEngine()` в non-elevated UI;
  - `src/Wc.App/MainForm.PlanV2Cards.cs:327-335` — `FolderRelocationService.Relocate(_engine.Journal, ...)`;
  - `src/Wc.App/MainForm.PlanV2Cards.cs:452-463` — `WallpaperService.Set(_engine.Journal, ...)`;
  - `src/Wc.Core/Journal/Journal.cs:97-104` (`StartSession`), `229-237` (`RequireCurrent`, проверка `CanSign`), `194-207` (`RecordPending`);
  - `src/Wc.Core/Systems/UserEnvironmentServices.cs:187-233, 438-456`.
- **Суть:** ни `Relocate`, ни `WallpaperService.Set` не вызывают `journal.StartSession()`, и во всём `src/Wc.App` нет вызовов `_engine.Journal.StartSession()`. Поэтому `RecordPending` → `RequireCurrent()` бросает `InvalidOperationException("No active journal session...")` **до** `SHSetKnownFolderPath` / `SystemParametersInfo`. Даже если открыть сессию вручную, в non-elevated UI журнал находится в режиме display (`Mac.CanSign == false`), а `_allowUnsignedFixture == false` для реального пути журнала, поэтому `Persist` откажет («подписанный журнал недоступен»). Исключение перехватывается локальным `catch` и выводится только строкой в лог «Центра Windows».
- **Дополнительные дефекты внутри `Relocate`, которые проявятся сразу после починки сессии:**
  - если `SHSetKnownFolderPath` вернул `hr == 0`, но read-back пути не совпал (строки 198–204), функция возвращает `ChangeKind.Refused` с **`Revert = null`** после уже состоявшегося изменения и `journal.Complete(entryId, null, "Failed")` (без `AfterJson`, который требует `ApplyEngine.RevertSessionCore`);
  - `moveFiles` использует `Directory.Move(entry, dest)` для верхнеуровневых папок (строка 218): между разными томами `Directory.Move` не переносит каталог, а `File.Move` файлы переносит — папка окажется разорванной между старым и новым диском; один общий `KnownFolderRevertStep` путь вернёт, файлы — нет (диалог предупреждает об этом текстом, но сама модель `IRevertStep` несимметрична).

**Рекомендация по исправлению:**
1. Для изменений обоев (и при необходимости переноса HKCU-пути папки) **не повышать права**, но журналировать их через привилегированный брокерский `LazySessionSink` либо через отдельный корректно открываемый writer-сессионный API журнала, в котором явно вызывается `StartSession` один раз на пакет. Самый простой и согласованный путь — закрытые capability (или расширение существующей customize-подсистемы) с `LazySessionSink`, который уже делает `EnsureStartupSession()` (`AgentHost.cs:1103-1104, 1134-1144`).
2. В `Relocate` проверять ошибки до завершения: при неуспешной post-проверке сразу пытаться вернуть `before` через компенсационный шаг, сохранять реальный `AfterJson` при частичном изменении, не отдавать `Refused` без пути восстановления.
3. Для `moveFiles` отказаться от наивного `Directory.Move` между томами: либо оставить встроенную функцию Windows («Переместить» в свойствах папки через проводник/Settings), либо реализовать явный per-entry протокол copy → verify hash/size → delete с журналом списка перенесённых путей и обратным переносом в revert. При неизменном варианте с предупреждением хотя бы проверять диск/том и не смешивать половину папок на разных томах без явного отчёта.
4. Тесты: end-to-end `Job...` с temp-journal production-MAC (`ForKeyProduction`) вызывает `StartSession`, выполняет мутацию, создаёт `Applied` запись с `AfterJson` и корректно откатывает через `ApplyEngine.RevertSession` (для shell API — через интерфейс-адаптер с фейком).

---

### H-04. Брокер считает задание успешным (`ResultItem.Ok = true`) при доменном отказе; `JobSetDns` дополнительно затирает `IsError` частичной ошибки

- **Категория:** надёжность, контракт API брокера, честность кодов возврата.
- **Риск:** **Высокий (P1)**. Автоматизация, CLI и пакетные вызывающие получают успех на неудачно выполненной операции. Это также частично сводит на нет исправление `AUD-05` (`FailureFromResults` реагирует на `results[i].Ok == false`, которого при доменном сбое нет).
- **Где:**
  - `src/Wc.Core/Elevation/AgentHost.cs:350-364` — `results.Add(new ResultItem(!timedOutInJob, result, ...))`, `allOk` сбрасывается только при исключении или `_jobTimedOut`;
  - `src/Wc.Core/Elevation/AgentHost.cs:1146-1150` — `JobSetDns` вычисляет `ok` без `!change.IsError`;
  - `src/Wc.Core/Elevation/AgentHost.cs:1030-1038` (`FlushDns`), `1084-1097` (`DISM`), `1335-1337` (`SetPowerPlan`), `1589-1591` (`InstallWindowsUpdates`) — все возвращают JSON DTO с `Ok=false`, не выбрасывая исключение;
  - `src/Wc.Core/Elevation/Broker.cs:336-351, 577-593`;
  - `src/Wc.Core/Network/DnsService.cs:142-143, 155-156` — частичная установка DNS возвращает `ChangeKind.Change` с `isError: true`;
  - `src/Wc.App/Cli/CliRunner.cs:278-295` — `batch.Ok` используется как итоговый `ok` и код возврата CLI;
  - `tests/Wc.Tests/AuditRegressionTests.cs:113-141` — тест AUD-06 проверяет `DnsService.ApplyCore` (`change.IsError == true`), но не `JobSetDns` поверх него.
- **Сценарии:**
  1. `ipconfig /flushdns` вернул ненулевой код → `SimpleResultDto(false, ...)` сериализован в `result`, но `ResultItem.Ok == true`, `file.Ok == true` и `BrokerResult.Ok == true`.
  2. `CleanExecute` удалил 10 из 10 000 файлов, 9 990 — `Failed` → метод `JobCleanExecute` вернул JSON `CleanExecuteResultDto(Failed: 9990)` без исключения → агент записывает задание `Ok=true` и `allOk=true`.
  3. `netsh` поставил IPv4, но IPv6 не применился → `DnsService` вернул `Kind=Change, IsError=true`, `JobSetDns` посчитал `ok = Kind is Change or Skip` → `SimpleResultDto(Ok: true, Detail: "DNS применён частично...")` и `BrokerResult.Ok == true`.

**Рекомендация по исправлению:**
1. Ввести внутренний результат исполнения джобы, например `AgentJobResult(string Json, bool DomainOk, string? Error, bool Cancelled = false)` (или конвенцию проверки `SimpleResultDto` через `JsonDocument` на границе агента без слепого перекодирования всех строк), и строить `ResultItem.Ok` из `DomainOk && !_jobTimedOut`. `allOk` обновлять на **каждом** `DomainOk == false`, не останавливая остальные задания пакета (кроме `SafetyGateException`).
2. Сохранять `ResultJson` (receipt) даже при `DomainOk == false`, чтобы UI получал и детализацию, и правильный флаг неуспеха (`FailureFromResults` в `Broker.cs` уже умеет возвращать `ResultJson`/`AllResults`, но сейчас делает `last` из последнего непустого — лучше брать `results[i].ResultJson ?? results[i].Error` самого упавшего задания, иначе при падении среднего задания `ResultJson` может указывать на успешное задание соседа!). Это отдельный дефект в `Broker.cs:343`: `var last = all.LastOrDefault(json => !string.IsNullOrWhiteSpace(json));` — берёт последний успешный JSON, а не результат сбойного задания.
3. В `JobSetDns` использовать `change.Kind is Change or Skip && !change.IsError` (для `Skip` `IsError` false). Аналогично в `JobSetDoh` убрать `NotApplicable` из успеха или явно документировать отдельное поле (`AgentHost.cs:1693`).
4. Тесты на уровне `AgentHost.ExecuteJob`/`Run` с джобами-фейками и `JobSetDns` на частичном IPv6: ожидать `BrokerResult.Ok == false`, корректный `ResultJson` именно сбойного задания, заполненный `AllResults` и `dto.Ok == false` для DNS.

---

### H-05. Дедлайны не действуют внутри блокирующих WUA COM и ряда джобов; бюджеты меньше суммы внутренних таймаутов; агент остаётся работать после таймаута UI

- **Категория:** надёжность длительных операций, отмена, осиротевший elevated-процесс.
- **Риск:** **Высокий (P1)**. После возврата UI ошибки таймаута кнопка `_busy` снимается и пользователь может запустить новую пакетную операцию параллельно со старым elevated-агентом, который продолжает ставить обновления, чинить ОС или перезаписывать свободное место. Оба процесса могут одновременно писать журнал/индекс, гонять DISM/WinGet или удалять одни и те же папки.
- **Где:**
  - блокирующие COM без таймаута и внутренней отмены: `src/Wc.Core/Systems/WindowsUpdateCenterService.cs:134` (`installer.Install()` синхронно на одну пачку до 50 обновлений), `src/Wc.Core/Updates/DriverUpdates.cs:125, 137` (`downloader.Download()` / `installer.Install()` на каждый драйвер из 20, в агент передаётся только `CancelRequestedByUser`, без `DeadlineExceeded` — `AgentHost.cs:555-557`);
  - несовместимые бюджеты: `AgentHost.cs:614-615` добавляет `RunOsRepair` **20 мин**, но `WuRepair` внутри ждёт DISM до `900_000` мс (15 мин) + SFC до `600_000` мс (10 мин) = **25 мин** плюс очистку кэша (`AgentHost.cs:1281-1305`). `SecureWipe` получает фиксированные +10 мин (`AgentHost.cs:629-630`) при лимите до 16 ГиБ × до 7 проходов с `WriteThrough`;
  - джобы без `DeadlineExceeded` в делегате отмены: `JobCleanAnalyze` (`AgentHost.cs:1406-1407` передаёт только `CancelRequestedByUser`), `JobSecureWipeFreeSpace` (`AgentHost.cs:1646-1647`), `JobSecureWipe` для файлов (`AgentHost.cs:1614-1615`);
  - родитель: `ComputeParentTimeoutMs` = `agentDeadline + 2 мин` (`Broker.cs:362-369`); при таймауте `liveSession.RequestCancel()` и всего `child.WaitForExit(5000)`, затем возврат `Fail` (`Broker.cs:536-544`); в `finally` попытка `child.Kill(entireProcessTree: true)` (`Broker.cs:600-604`) для elevated-процесса из non-elevated UI вернёт `AccessDenied` и проглотится.

**Рекомендация по исправлению:**
1. Сделать **единый `BatchContext`/`CancellationToken`** агента, объединяющий `_batchDeadlineUtc`, `_pipeCancelRequested` и `cancel.flag`. Передавать его в `ProcessProbe.RunWithExit` (перегрузка с `CancellationToken`, отмена через `Register(() => proc.Kill(entireProcessTree: true))` с bounded ожиданием потоков чтения stdout/stderr, как уже сделано в `WslService.cs`), в `CleanEngine.Analyze`, все джобы ремонта и затирания.
2. Для WUA использовать асинхронные интерфейсы (`IUpdateInstallerAsync` / `IUpdateDownloaderAsync` через COM или отдельный процесс-воркер с job object) с `BeginInstall` + периодическим опросом `IsCompleted`/progress, таймаутом на шаг и `Abort()` при cancel/timeout. Если оставлять синхронный COM — выполнять его в отдельном ограниченном дочернем worker-процессе, который job object убивает при завершении/таймауте агента (иначе внутри зависшего unmanaged вызова агент никогда не увидит токен).
3. Привести бюджеты в соответствие инварианту: **сумма внутренних максимальных таймаутов каждой джобы строго меньше её бюджета в `ComputeBatchDeadline`, а весь пакет — меньше `ComputeParentTimeoutMs` с запасом**. Для `WuRepair` либо увеличить бюджет выше 26–28 мин с учётом кэша, либо сократить и связать внутренние таймауты общим `TimeSpan` бюджета. Для `SecureWipe` считать бюджет по фактическим `MaxBytes × Passes` и скоростному floor с жёстким лимитом.
4. На стороне UI/ядра держать машинный named mutex/реестр активных broker-сессий по PID child: пока предыдущий агент жив (`!HasExited`), не запускать новый elevated batch, а сообщать «Предыдущий агент ещё останавливается (PID …)». В `timedOut` ветке `BrokerJobRunner` закрыть pipe только после ожидания остановки или явно передавать сигнал «родитель умер» — агент при потере pipe должен сам завершать активную джобу и выходить (сейчас фоновый `pipeReadTask` просто молча выходит на EOF в `catch`, но не ставит `_pipeCancelRequested = true` при неожиданном закрытии канала! См. `AgentHost.cs:203-218`: `if (line is null) break;` и `catch {}` не ставят cancel-флаг — если UI закрылся/умер, агент вообще не узнает об этом и продолжает пакет до конца).
5. Последний пункт критичен и прост в исправлении: в reader-цикле pipe ставить `_pipeCancelRequested = true` при `line is null` или обрыве канала (кроме штатного после отправки `result`). Добавить интеграционный тест «родитель закрыл pipe на середине медленного задания → агент завершает цикл и выходит за N секунд».

---

## 6. Проблемы P2 — средней критичности

### M-01. CLI: `--rules` молча игнорируется при очистке, неизвестные флаги принимаются, `safe` включает admin-правила, а exit code `0` и `ok:true` выдаются даже при ошибках

- **Где:** `src/Wc.App/Cli/CliRunner.cs:128-139, 158-213, 227-265, 380-401`; `src/Wc.App/Cli/Presets.cs:15-21`; `src/Wc.Core/Systems/ScheduledMaintenanceService.cs:70-71`.
- **Детали:**
  1. Парсер общий для всех глаголов и принимает `--rules` (`CliRunner.cs:395-398`). `CmdScan` применяет его как фильтр **внутри уже выбранного пресета** (строки 133–139): если правило не входит в `safe`, пользователь получает «Ни одно правило не выбрано». В `CmdClean` (строка 169) и `CmdCleanElevated` (строка 227) `opts.Get("rules")` **не читается вообще**. Пользователь, привыкший к синтаксису `scan --rules` и запустивший `clean --preset safe --rules clean.x --yes`, очистит весь `safe` вместо одной цели. Хуже того, любая опечатка в имени флага (`--yse` с валидным `--yes` рядом) молча сохраняется в словарь и игнорируется.
  2. `CliPresets.SelectRules` выбирает `"safe"` только по `Risk == "low"` и игнорирует `RequiresAdmin`. В каталоге **48** low-risk правил, из них **3** имеют `requiresAdmin: true`: `clean.system.windows-temp`, `clean.system.system-temp` и новое `clean.system.perflogs`. Плановая задача создаётся с `RunLevel = 0` (least privilege, строка 71) и запускает `maintenance run --preset safe --yes` **без админ-прав** — то есть гарантированно трогает 3 системных каталога без достаточных прав. Кроме того, `PerfLogs` (журналы производительности/трейсов диагностики, `catalog/cleaning.json:2747-2754`) получил риск `low` и попадает в безопасный автоматический пресет.
  3. `CmdClean` независимо от `receipt` формирует `ok = true` и возвращает `ExitOk` (`CliRunner.cs:204, 213`). Если все удаления упали из-за прав/блокировок или `SkippedLocked`, процесс вернёт `0`. Плановая задача фиксирует `RecordRun` и уведомляет пользователя об успехе.

**Исправление:**
- Завести per-verb таблицу допустимых опций; неизвестную или неподдерживаемую для данного глагола опцию отклонять с exit code `2`.
- Определить честную семантику `--rules`: либо не принимать на `clean` (отказ exit 2), либо разрешать точные ID из полного каталога независимо от `--preset` (проверяя существование каждого ID и печатая эффективный список в `--what-if`/подтверждении). В `scan` тоже искать по точным ID в полном allowlist, а не пересекать с пресетом.
- Для non-elevated режима фильтровать `!r.RequiresAdmin` (и показывать в JSON `excludedAdminRules`); повысить `PerfLogs` минимум до `medium` или исключить из `safe`.
- Вычислять `ok` и exit code из `receipt`: ненулевой `ExitError` (1), если `Failed > 0` или все попытки завершились неуспешно, `ok` — false; отдельно передавать `partial: true` и счётчики `skippedLocked`/`skippedRunning`.
- Тесты без реального удаления: выделить чистый метод `BuildCleanPlan(preset, explicitIds, elevated)` и проверить выбор правил, фильтр `RequiresAdmin`, отказ на неизвестные флаги и маппинг `CleanReceipt` в exit code.

### M-02. Отмена и завершение `SecureWipe` повреждают файл/статус, а при ошибке свободного места остаётся временный файл до 16 ГиБ

- **Где:** `src/Wc.Core/Clean/SecureWipeService.cs:70-101, 107-152`; `src/Wc.Core/Elevation/AgentHost.cs:1644-1659`.
- **Детали:**
  1. В `WipeFiles` при срабатывании `cancelled` внутри цикла проходов (строка 74) цикл выходит по `break`, но затем **всё равно выполняется** `fs.SetLength(0); fs.Flush(true)` (строки 86–87). Файл усекается до нуля (содержимое уже безвозвратно потеряно), остаётся на диске пустой оболочкой, и вызывающий получает `Ok=false` с текстом «файл не удалён» (`Строка 89`). Для пользователя это худший из исходов: не отмена с сохранением исходного файла, и не завершённое удаление, а безмолвно обнулённый файл с сообщением, будто он уцелел. (Даже частично перезаписанный файл уже потерял данные — поэтому UI должен честно сообщать «файл уже частично перезаписан и безвозвратно испорчен», а truncate до нуля делать только при явно завершённом режиме или не делать вовсе.)
  2. В `WipeFreeSpace` при отмене на первом или дополнительном проходе (`break` в строках 124 или 138) метод доходит до строк 146–147 и возвращает `(written, Ok: true, "Свободное место перезаписано ... (N проходов)")`, хотя ни один/часть проходов не завершены. В `JobSecureWipeFreeSpace` (строка 1648) при этом `receipt.Wiped = 1` (`ok && written > 0`), и одновременно `Cancelled = true` — противоречивый чек.
  3. В `WipeFreeSpace` переменная `file` объявлена внутри `try` (строка 117), а `catch` (строки 149–152) возвращает `false` без удаления временного файла. При ошибке записи/IO посреди создания (например, отказ носителя, ошибка драйвера, снятие питания диска) в корне фиксированного диска остаётся `optibox-wipe-*.tmp` размером до **16 ГиБ** (при лимите `maxBytes`). Если исключение случилось после `catch` отмены? Нет — при `cancelled` файл удаляется, но лишь если удалось дойти до строки 146.

**Исправление:**
- В `WipeFiles` проверять флаг `completedPasses == passes` перед `SetLength(0)` и `File.Delete`; при отмене закрывать хэндл без truncate, возвращать отдельный статус/флаг «повреждён частичной перезаписью» в тексте (`cancelledMidOverwrite: true`) и никогда не сообщать просто «не удалён» как будто данные целы. Документировать в диалоге до старта, что отмена в затирании не восстанавливает уже перезаписанные данные.
- В `WipeFreeSpace` вести счётчик `completedPasses` (завершён и flush); вернуть `Ok = completedPasses == passes` и `Ok`-текст с фактическим числом полных проходов; обернуть работу с временным файлом в `try/finally`, где `finally` гарантированно пытается удалить `.tmp` при любом выходе или ошибке (и фиксирует факт неудачи удаления в detail).
- Передавать в `WipeFreeSpace` отдельные причины остановки (user cancel vs deadline) и выставлять `_jobTimedOut` при дедлайне.

### M-03. Диагностика ОС ложно показывает dirty-bit и пропускает одиночные диски/minidump/ошибки событий

- **Где:** `src/Wc.Core/Systems/WindowsHealthServices.cs:13-24, 181-220` (`OsRepairStatusService.Read`); `src/Wc.App/MainForm.SystemCenter.cs:483-486`.
- **Суть:**
  - Скрипт жёстко выполняет `fsutil.exe dirty query C:` вместо системного диска `Environment.SystemDrive` (`$env:SystemDrive`). На Windows, установленной не на `C:`, проверяется чужой том.
  - `$ErrorActionPreference='SilentlyContinue'` в `PowerShellProbe` + игнорирование кода возврата `fsutil`: если `fsutil` требует права администратора или завершился ошибкой, `$d` пуст, выражение `($d -match 'dirty|грязн')` возвращает `$false`, и UI показывает `Dirty-bit: Нет` — ложное подтверждение здоровой файловой системы.
  - Даже при успешном выводе regex совпадает с подстрокой `dirty`/`грязн` внутри отрицательной фразы `Volume - C: is NOT Dirty` / русского `...не грязный` — эмпирически проверено, возвращается `True`. На английской/русской Windows результат почти всегда «Да».
  - **Уточнение по проверке (исправление самой гипотезы):** массив **внутри свойства** объекта при `ConvertTo-Json` сериализуется как JSON-массив и при одном элементе (проверено отдельным опытом; разворачивается только массив верхнего уровня при передаче через pipeline). Поэтому потери одиночного minidump из-за `JsonValueKind.Array` в реальном формате не происходило — эта часть исходного вывода снимается. Тем не менее защитная поддержка `Object` добавлена в парсер и покрыта тестом; основные подтверждённые дефекты именно в пункте выше (`C:`, `SilentlyContinue` и regex `NOT Dirty`).

**Исправление:**
- Передавать в PowerShell путь через переменную окружения (`WC_SYSTEM_DRIVE` из `Environment.SystemDrive`) или использовать `$env:SystemDrive` внутри скрипта.
- Проверять `$LASTEXITCODE` `fsutil.exe` и выводить tri-state: `true` только при явном положительном совпадении без отрицания (`^Volume - .+: is Dirty$` / строковая проверка без `NOT`), `false` только при явном отрицании, иначе `null` + диагностика ошибки. В C# сериализовать три состояния явной строкой или nullable bool.
- Для JSON строить массивы принудительно: `ConvertTo-Json -InputObject @($disks) -Compress` (параметр `-InputObject` не разворачивает массив через pipeline) и в C# дополнительно принимать и `Array`, и `Object` (как уже сделано в соседних методах).
- Вынести чистый разбор `OsRepairStatus` из JSON в internal-метод и написать тесты на 0, 1, 2 элемента, строки «is Dirty» / «is NOT Dirty» / «не грязный» и ошибку `fsutil`.

### M-04. Парсер `pnputil /enum-drivers` на реальном Windows выводе оставляет `Version = null` и смешивает версию с датой; `ProcessProbe` не фиксирует кодировку stdout

- **Где:**
  - `src/Wc.Core/Systems/DriverCenterService.cs:38-46, 99-164` (особенно 146–153);
  - тест с синтетическим форматом: `tests/Wc.Tests/PlanV2Tests.cs:337` (`W10_DriverStoreParser_HandlesEnglishAndRussianOutput`);
  - `src/Wc.Core/Platform/ProcessProbe.cs:37-44` (`StandardOutputEncoding` не задан).

- **Суть:** тест подаёт раздельные строки `Driver Version: 1.2.3.4` и `Дата: 01/02/2025`. Реальный Windows `pnputil` выводит одну строку вида `Driver Version:     04/08/2024 6.0.0.89` (в нашем read-only снимке RU-системы: 55 реальных `oemNN.inf`, в каждой из них эта строка). Парсер сначала проверяет `VersionRegex && !value.Contains(' ')` — не проходит из-за пробела; затем кладёт **всё** значение в `date` по `DateRegex` (длина 21 ≤ 24 проходит). На реальном снимке все 55 результатов получили `Version = null` и `Date = "04/08/2024 6.0.0.89"`. UI в `MainForm.SystemCenter.cs:440` печатает пустую версию и длинную «дату» с версией.
- **Кодировка (условный риск):** сырой stdout `pnputil` на этой системе закодирован в ANSI CP1251 (не UTF-8 и не CP866). `ProcessProbe` оставляет `ProcessStartInfo.StandardOutputEncoding = null`, поэтому используется системный default .NET (`Console.OutputEncoding`/encoding 0 в зависимости от наличия консоли). Если он отличается от ANSI кодовой страницы, кириллические `Provider`/`ClassName` и `OriginalName` превратятся в `U+FFFD` или mojibake, хотя `PublishedName` ASCII уцелеет. На реальных машинах с OEM/ANSI расхождением это даст битые названия классов и поставщиков.

**Исправление:**
1. Парсить строку `Driver Version` по значению с разделением хвостовой версии: регулярное выражение `^(?<date>\d{1,4}[-/.]\d{1,2}[-/.]\d{1,4})\s+(?<ver>\d+(?:\.\d+){1,3})\s*$` (с поддержкой даты, включающей разделители `/`, `.`, `-`); если совпало — заполнять **оба** поля `version` и `date` (дату сохранять отдельно от `version`, иначе проверка `date is null` на следующей строке). Дату/версию определять также по локализованному ключу до `:` (`драйвер`/`driver` + `верси`/`version`) — это надёжнее порядка строк, потому что сейчас поле `version` вообще не связано с ключом строки.
2. Не полагаться на эвристику порядка `provider`/`className` — там сейчас значения `Provider` и `Class` разбираются просто как «первое и второе значение без особой формы» (строки 156–157), поэтому нестандартный блок без класса сместит поля. Включить словарь ключевых маркеров EN/RU плюс fallback по форме значения.
3. В `ProcessProbe` добавить опцию `Encoding? stdoutEncoding` и для `pnputil` явно задавать кодировку, под которую реально пишет native-утилиту эта локаль (проверить через Win32 `GetACP()`/`GetOEMCP()` и зафиксировать на стендовых системах: в снятом снимке это CP1251 с неразрывными пробелами `U+00A0` перед `:` в ключах). Альтернатива без угадывания кодировки — получать инвентарь DriverStore через PowerShell CIM/`Get-WindowsDriver -Online` с `ConvertTo-Json` в UTF-8 (для `pnputil` оставить CLI только для операций записи), либо сопоставлять ключи по `GUID класса` и порядковым позициям полей с проверкой на фикстурах. Сохранить golden-фикстуру реального вывода `pnputil` с этой машины (55 OEM-блоков, CP1251) как embedded test resource и проверять `Count == 55`, непустой `Version` формата `x.y.z.w` и отсутствие пробела в `Date`.

### M-05. Производительность массовой очистки и списка DriverStore: per-file trace+pipe storm, тройной прогрев хэндлов, STA-поток на каждый чанк и `O(P×D)` обход `FileRepository`

- **Где:**
  - `src/Wc.Core/Elevation/AgentHost.cs:1535-1540` — `progress: (done, total) => { Trace(...); ReportStep(...); }`;
  - `src/Wc.Core/Clean/CleanEngine.cs:345-355` — `progress?.Invoke(...)` вызывается **на каждый файл**;
  - `src/Wc.Core/Platform/SafeFileOps.cs:128-164` — `AppendLineRotated` открывает, проверяет ACL/хардлинки/длину, закрывает и ротирует файл;
  - `src/Wc.Core/Clean/SafeDeleter.cs:166-181, 192-224` и `src/Wc.Core/Clean/DeleteProbe.cs` — повторные `CreateFileW`;
  - `src/Wc.Core/Clean/WindowsRecycler.cs:35-48` — новый `Thread` (STA) + `Join()` на каждый вызов chunk;
  - `src/Wc.Core/Systems/DriverCenterService.cs:45, 50-88` — `DriverStoreSize` на каждый пакет.

- **Оценка узких мест:**
  1. Лимит сканирования — до **250 000** файлов. На каждый файл в `JobCleanExecute` вызывается `Trace("clean progress: ...")` (open → проверка длины/ротации 2 МБ → write → close на диске) **и** `ReportStep` → сериализация JSON progress-кадра и запись в Named Pipe под общим `SemaphoreSlim`. Родитель читает и десериализует сотни/тысячи кадров в секунду, конкурируя за pipe с обработкой `result` и конкурируя с открытием файлов. Это создаёт существенный постоянный overhead, сравнимый по стоимости с самим удалением мелких файлов.
  2. Recycle-путь в `CleanEngine` перед shell-операцией для каждого файла делает `VerifyForRecycle` (`DeleteProbe.Probe` = `CreateFileW`+закрытие, затем ещё `OpenPinned` внутри `Inspect`), потом в `DeleteBatchRecycled` открывает `OpenPinned` **в третий раз** для каждого элемента чанка. На 100 000 файлов — около **300 000** открытий/закрытий файловых хэндлов только на pre-check. Затем каждые 200 файлов (`SafeDeleter.cs:192`) с MTA-потока пулов создаётся и блокируется новый STA-поток (`WindowsRecycler.cs:43-46`) и создаётся новый COM `IFileOperation`. На 100 000 файлов — 500 новых потоков и 500 COM-операций.
  3. `DriverCenterService.ListStore` для каждого из `P` пакетов вызывает `DriverStoreSize(p.OriginalName)`, который заново перечисляет **все** каталоги `FileRepository` (`Directory.EnumerateDirectories(repo)`, строка 61). При 55 пакетах и ~500 папках в DriverStore это ~27 500 лишних проверок имён директорий + повторные рекурсивные обходы совпадающих префиксов (строка 64 `StartsWith(stem + ".")` также может матчить несколько версий одного INF сразу, что завышает размер одного пакета суммой похожих каталогов!).

**Исправление:**
- В `JobCleanExecute` троттлить и `Trace`, и `ReportStep`: вызывать их только если прошло ≥250–500 мс с прошлой публикации **или** обработан последний файл, безопасно через локальные переменные последнего `Stopwatch`/`long nextPublishTicks`. Убрать per-file `Trace` совсем (писать в trace одну строку на правило/старт/финиш).
- В `CleanEngine` не делать двойной `VerifyForRecycle` перед пачкой, если `DeleteBatchRecycled` сам пинит хэндлы и проверяет `CheckPinned`: перенести проверку блокировок/изменений в один проход на открытом хэндле внутри чанка. Сохранять список открытых хэндлов в chunk (сейчас `handles` и `ready` работают именно так) без предварительного параллельного открытия того же пути.
- Один переиспользуемый STA-worker поток на весь `DeleteBatchRecycled` пакет (очередь chunks через `BlockingCollection` + `Join` в конце) вместо потока на 200 файлов, с периодическим drain/release RCW на том же STA-потоке.
- В `ListStore` построить **один раз** индекс `FileRepository`: `Dictionary<infStemLower, List<(dirName, size)>>` за один проход по подпапкам, и для пакета выбирать точное совпадение маски версии INF (либо сохранять несколько компонентов отдельно) вместо повторного сканирования всех папок.

### M-06. Остаточные утечки COM/WinRT ссылок и сомнительное управление временем жизни в WinGet, WUA, драйверах и планировщике

- **Где:**
  - `src/Wc.Core/Updates/DriverUpdates.cs:29-35, 72, 85-91, 242-285` — в `ReadOffers` на каждой итерации создаются `dynamic update = updates.Item(index)` и обращения `update.Identity` (2 раза на строку) без освобождения этих COM RCW; `Candidate.Update` сохраняется в массив `all`/`current`, но в `Scan` используется только `x.Offer` (строка 35), после чего `Update` COM-ссылки бросаются на сборщик; в `Install` в `ToDictionary` (`строка 72`) тоже отбрасываются `Candidate` без release их `Update`.
  - `src/Wc.Core/Systems/WindowsUpdateCenterService.cs:41-50` (в `SearchPending` `u` и `kbIds` не освобождаются), `:91-125` (`toInstall` создаётся внутри `try` и не попадает в список `finally` строки 169; `found` после `toInstall.Add(found)` не release), `:144-148` (`r` в цикле результатов не release).
  - `src/Wc.Core/Systems/ScheduledMaintenanceService.cs:34-38, 55-85, 99-107, 149-155` — dynamic COM объекты Task Scheduler (`svc`, `root`, `folder`, `task`, `def`, `trigger`, `action`) вообще не проходят через `Marshal.ReleaseComObject`.
  - `src/Wc.App/PackageUpdates.cs:20-34, 36-62` — возвращается массив `CatalogPackage` из `Installed()`, но `catalog` и `connect` отпускаются в `finally` **до** того, как вызывающий использует свойства этих `CatalogPackage` (`Search`, `RollbackCandidates`); кроме того, сам объект composite catalog, возвращённый `manager.CreateCompositePackageCatalog(options)`, нигде не сохраняется в локальную переменную и не release. Вызов `Marshal.ReleaseComObject` на WinRT-projected объектах — не универсальная замена GC (CsWinRT владеет собственным кэшем interface pointers).

- **Риск:** рост handles/памяти и возможные ошибки обращения к RCW после освобождения части графа в длительной сессии UI (особенно фоновые проверки каждые 1–24 ч + ручные обновления драйверов/WinGet). В `AGENTS.md` §6 уже отмечен нерешённый рост handles (`~1112 → 1225`).

**Исправление:**
1. Разделить стратегию WinRT (CsWinRT) и классического COM: для классического COM (`WUA` через `Type.GetTypeFromCLSID`/`dynamic`, `Schedule.Service`) хранить каждый COM объект в переменную и вызывать `Marshal.FinalReleaseComObject` (или аккуратный учёт ссылок `ReleaseComObject` в цикле, если делили объект) в `finally`, включая `u`, `update`, `u.Identity` (сохранять `Identity` в переменную), `found`, `toInstall`, `entries.Item(i)` и элементы Task Scheduler.
2. В `DriverUpdates.ReadOffers` создавать только DTO `DriverOffer` (для сканирования) и не возвращать сырой `Candidate.Update` наружу на этапе `Scan`; при `Install` повторно брать `updates.Item(i)` только для конкретного выбранного кандидата на время его установки и сразу release.
3. В `PackageUpdates.Installed` возвращать не «голые» `CatalogPackage` после release каталога, а либо держать/переиспользовать сам живой catalog внутри одного высокоуровневого scope операции (search/upgrade/rollback) с release в конце scope, либо материализовать чистые неизменяемые данные до release; не вызывать `ReleaseComObject` на WinRT projection wrappers без проверки типа (`Marshal.IsComObject` слишком широкий критерий — WinRT RCW часто считаются COM object). Добавить `SemaphoreSlim(1,1)` вокруг общих операций с `SharedManager`.
4. Стресс-тест на стенде/VM (можно пометить `[Trait]` и запускать вручную): 50–100 циклов `PackageUpdates.Search`, `DriverUpdates.Scan` (mock `ReadOffers` либо real read-only на стенде) и `ScheduledMaintenanceService.IsInstalled` с фиксацией `Process.HandleCount`, `GC.GetTotalMemory` после `GC.Collect` + `WaitForPendingFinalizers`. Допустим порог стабильного плато, а не монотонного роста.

### M-07. Блокировки UI-потока на `powercfg` при входе на страницу, отсутствие защиты от параллельных фоновых проверок и бессмертный `_backgroundTimer`

- **Где:**
  - `src/Wc.App/MainForm.cs:423` — вход на страницу «Центр Windows» вызывает `RefreshSystemCenter`;
  - `src/Wc.App/MainForm.SystemCenter.cs:782-792` — `RefreshPowerPlans` вызывает `PowerPlanService.List()` **на UI-потоке**;
  - `src/Wc.Core/Systems/WindowsHealthServices.cs:246-250` — `powercfg.exe /list` с таймаутом до **15 с** через `ProcessProbe.RunWithExit`;
  - `src/Wc.App/MainForm.SystemCenter.cs:538` — `RefreshPowerPlans()` также вызывается внутри `OnUi` после применения схемы питания (то есть снова на UI-потоке);
  - `src/Wc.App/MainForm.SystemCenter.cs:660, 821-889` — `CheckBackgroundAsync` вызывается из кнопки `force: true`, из таймера каждые 15 мин и из `StartBackgroundChecks` через `_ = CheckBackgroundAsync(...)` без поля «проверка уже идёт»;
  - **Уточнение по проверке:** `_backgroundTimer` уже останавливается и освобождается в `MainForm.OnFormClosed` (`MainForm.cs`, проверено чтением метода; первоначальный grep не учёл оператор `?.`). Эта часть исходного пункта снимается. Подтверждённый остаток — отсутствие защиты от наложения параллельных проверок и проверки `IsDisposed` внутри `BackgroundTimerTick` (оба исправлены при устранении).

- **Эффект:** при зависании/медленном отклике `powercfg` окно замирает на весь таймаут при простом переключении вкладки. Повторный клик «Проверить сейчас» или тик таймера во время текущей проверки запускает параллельный прогон `WindowsUpdateService.Read` и `PackageUpdates.Search` поверх одного `PackageUpdates.Manager` — это и удвоение COM-нагрузки/дескрипторов, и гонки. Если форма пересоздаётся или уничтожается при включённом фоновом режиме, таймер продолжает удерживать `MainForm` в памяти и выполнять фоновые проверки/записи `settings.json`.

**Исправление:**
- `RefreshPowerPlans` сделать асинхронным (`async Task`, `await Task.Run(PowerPlanService.List)`), с `CancellationToken` и защитой от out-of-order результата по монотонному `seq` (как сделано в `_journalLoadSeq`); не вызывать синхронный вариант внутри `OnUi`.
- В `CheckBackgroundAsync` добавить неблокирующий `SemaphoreSlim(1,1)` (`Wait(0)` → при занятости вернуться сразу, а для ручной кнопки показать «Проверка уже выполняется»).
- Останавливать и освобождать `_backgroundTimer` в `OnFormClosed`/`Dispose(bool)`, добавить проверку `if (IsDisposed || Disposing) return;` первой строкой в `BackgroundTimerTick`.
- `HardwareHealthService.Read` (`NetworkHealthServices.cs:253-331`) запускает 4 отдельных `powershell.exe` последовательно с таймаутами по 15 с (до 60 с суммарно). Объединить их в **один** скрипт PowerShell, возвращающий единый JSON-объект `{smart, temp, disks, activity}` — в 4 раза меньше стоимости запуска процесса и одна точка таймаута.

### M-08. Импорт профиля может скрыть включение рискованных флагов из предпросмотра; флаги риска проверяются только в UI

- **Где:** `src/Wc.Core/Settings/ConfigProfile.cs:175-180, 190-223, 226-256`; `src/Wc.App/MainForm.SystemCenter.cs:684-727`; `src/Wc.Core/Settings/AppSettings.cs:130-149`.
- **Суть:**
  1. `Merge` безусловно переносит `FeatureFlags` (включая `EnableSysprep`, `EnableWindowsUpdateWrites`, `EnableSecureWipe`, `EnableOptionalFeatures`) и `PermanentDeleteByDefault`. При этом `Diff` показывает только 4 флага из 5/6: `EnableSysprep` и `EnableWidget` (в diff есть только `Widget.Enabled`, отдельного флага `FeatureFlags.EnableWidget` нет) не показаны отдельно (`ConfigProfile.cs:252-255` проверяет WU writes, SecureWipe, OptionalFeatures, CLI — пропущен `EnableSysprep`). `ScheduledMaintenanceHour` и изменения `FeatureFlags.EnableSysprep` пользователю в списке не показываются.
  2. Для твиков `Diff` выводит только счётчики `currentTweaks.Length → profileTweaks.Length` (строка 179): если в профиле включён твик A вместо включённого твика B при том же общем числе, diff покажет бесполезное `"Твики персонализации (включено): 6 → 6"`, хотя в реестр будет записано выключение B и включение A.
  3. UI подтверждения обрезает список `.Take(20)` без указания, сколько пунктов скрыто (`MainForm.SystemCenter.cs:686`).
  4. Флаги `EnableWindowsUpdateWrites`, `EnableSecureWipe`, `EnableOptionalFeatures`, `EnableSysprep` проверяются только в обработчиках кнопок `MainForm`. В `src/Wc.Core/Elevation` (агенте) упоминаний этих флагов **нет**. Как UX-переключатель это работает, но как защитная политика от недоверенного вызывающего — нет. (CLI `config import` вообще пишет `ScheduledMaintenanceEnabled` в `settings.json`, но не создаёт и не удаляет задачу планировщика, `CliRunner.cs:363-365` — состояние настройки расходится с реальной задачей.)

**Исправление:**
- `ConfigProfileService` должна либо **не переносить** деструктивные/VM-флаги (`EnableSysprep`, `EnableWindowsUpdateWrites`, `EnableSecureWipe`, `EnableOptionalFeatures`) и `PermanentDeleteByDefault` в импортируемый профиль (оставляя текущие значения машины), либо требовать отдельного чекбокса «Разрешить включение рискованных функций» для каждого такого флага, включённого импортом. Это же требование проверять в `CliRunner.CmdConfig`.
- Переписать `Diff` на явный список полей без пропусков + списки `+добавленные`/`-удалённые` ID твиков (вместо счётчиков); при `Take(20)` явно дописывать `«…и ещё N изменений (полный список в файле/экспорте)»` и показывать все пункты в прокручиваемом диалоге.
- В документации явно прописать, что `FeatureFlags` — только UX opt-in (не server-side security boundary), либо сделать серверную проверку через подписанный владельцем manifest согласия, привязанный к конкретному `operationId`/payload hash.

### M-09. Метка «Microsoft» в списке процессов подделывается самоподписным сертификатом без проверки цепочки

- **Где:** `src/Wc.Core/Status/ProcessSampler.cs:74-95` (`SignatureOf`); использование в UI `src/Wc.App/MainForm.PlanV2.cs:44-46, 92-95`.
- **Суть:** метод извлекает сертификат через `X509Certificate.CreateFromSignedFile(path)` (API лишь извлекает PKCS#7 сертификат из PE, не проверяя доверие цепочки и валидность Authenticode подписи файла) и если `cert.Subject` содержит подстроку `"Microsoft"` — показывает пользователю статус **`Microsoft`**. Самозаверенный сертификат `CN=Microsoft Windows ...` (создаётся пользователем без админ-прав в собственном хранилище) встроенный в исполняемый файл даст ложную метку `Microsoft` в колонке подписи, хотя рядом с настоящими системными процессами она выглядит как подтверждение подлинности вендора.
- **Риск:** пользователь принимает решение «не убивать/это системный процесс Microsoft» по поддельной метке в диспетчере процессов OptiBox. (`X509Certificate.CreateFromSignedFile` при этом ещё и обходит код-стайл запрет `SYSLIB0057` через `#pragma`, что не даёт никаких гарантий проверки.)

**Исправление:**
- Если нужна метка доверенного вендора — проверять Authenticode через `WinVerifyTrust` (`WINTRUST_ACTION_GENERIC_VERIFY_V2`, как уже реализовано в `StartupInventory.VerifyAuthenticodeOffline`) и затем проверять, что signer chain выстроена к доверенному корню и Subject/Issuer соответствует ожидаемому, либо проверять наличие Microsoft в цепочке EKU/Code Signing через `X509Chain` с `RevocationMode.NoCheck` и trusted root проверкой. Дешёвая честная альтернатива: не выводить слово «Microsoft» вообще, а показывать «Цифровая подпись есть (не проверена)» / «Не подписано» (при этом в `CreateFromSignedFile` проверять ещё и код целостности хэша через `WinVerifyTrust` — иначе подпись могла быть повреждена).

### M-10. Частичные изменения DoH помечаются как `Refused` с пустым `AfterJson` и исключаются из отката; `Clear` может удалить чужие записи и остаться на половине

- **Где:** `src/Wc.Core/Network/NetworkHealthServices.cs:91-100` (`Apply` при `!ok`), `:114-125` (`Clear`), `:116` (фильтр удаления по `SafeTemplate`), `:150` (`DohRevertStep`); `src/Wc.Core/Apply/ApplyEngine.cs:415-427` (`Refused` пропускается в revert, `AfterJson == null` даёт ошибку); `src/Wc.Core/Elevation/AgentHost.cs:1690-1694`.

- **Суть:**
  - В `Apply` при неполной настройке (например, один из двух серверов применился, второй нет) вызывается `journal.Complete(entryId, null, "Refused")` и возвращается `ChangeKind.Refused` с `Revert = null`, хотя `live` уже может отличаться от `before`. В откате такая запись пропускается (`e.Status == "Refused"` в `ApplyEngine.cs:417`) — уже изменённые DoH-адреса остаются изменёнными, и журнал не даёт их вернуть.
  - В `Clear` скрипт удаляет только записи, чей `Template` проходит строгий regex `SafeTemplate` (`https://[A-Za-z0-9.\-]+(/[A-Za-z0-9._~\-/]*)?$` — запрещает `:`, порт, query `?` и т.п.). Если у пользователя уже был настроен внешний DoH-сервер с портом или нестандартным шаблоном, `Clear` его **не трогает**, но проверяет `if (live.Count > 0)` по **всем** записям, включая внешний сервер → всегда `Refused`. При этом удаляемые записи из пресетов были реально удалены, а журнал помечен `Refused` без отката. Заодно UI-диалог кнопки «Сбросить DoH» честно говорит «Удалить все DoH-записи, созданные OptiBox?», но `Clear` пытается удалить и чужие записи (только если их template проходит regex) — то есть рискует задеть ручные настройки пользователя, не ограничиваясь своими.
  - `JobSetDoh` считает `NotApplicable` успешным `SimpleResultDto(ok: true)` (`AgentHost.cs:1693`), поэтому на Windows 10 операция «DoH не поддерживается» формально успешна.

**Исправление:**
- Хранить список адресов, которыми владеет OptiBox (или отслеживать управляемые пресетные адреса) и удалять/откатывать только их, если функция явно не называется «удалить ВСЕ DoH-настройки Windows».
- При `!ok` проверять фактический diff `live` против `before`: если состояние изменилось — сохранять фактический `afterJson = live`, статус `"Applied"` (или отдельный `Partial`), возвращать `Change` с `IsError=true` и `DohRevertStep` (как уже сделано правильно в `DnsService.ApplyCore`, строки 137–156). Если `live == before` — только тогда `Refused` с `null`.
- Валидацию адресов/шаблонов для PowerShell в revert делать строгой (экранирование одинарной кавычки `'` → `''`, ограничение IP-формата `ServerAddress` через `IPAddress.TryParse`), чтобы лишние символы из OS-списков не попадали в `-EncodedCommand` скрипт (сейчас `DohRevertStep.Safe` проверяет только отсутствие `'` и `"` у template, но `Server` интерполируется в скрипт вообще без проверки IP, строка 146 — `Server` приходит из `ReadCurrent` ОС, но лучше закрыть `IPAddress.TryParse` явно).

### M-11. Новые системные правила очистки сервисных папок Windows не защищены от активного обновления Windows и `PendingReboot`; `PerfLogs` классифицирован как `low`

- **Где:** `catalog/cleaning.json:2632` (`$WinREAgent`), `:2655` область `$SysReset`, `:2678` (`$Windows.~WS`), `:2701` (`$GetCurrent`), `:2724` область `ESD`, `:2747-2755` (`PerfLogs`); `src/Wc.Core/Clean/CleanEngine.cs` (`RunningBlockers` и `SkipIfRunning` проверяются, но `PendingReboot` для этих корней не проверяется — поиск `PendingReboot` в `src/Wc.Core/Clean` даёт 0 совпадений).

- **Суть:** пять правил сервисного обновления/сброса (`$WinREAgent`, `$Windows.~WS`, `$GetCurrent` и др.) имеют только `minAgeDays: 1`, `risk: medium`, без `skipIfRunning`. Текст `verification.evidence` сам говорит: «удаление безопасно **при отсутствии незавершённого обновления**» — но это условие в коде и полях правила никак не проверяется. Обновление Windows или мастер установки могут идти дольше суток (фоновая загрузка, многостадийное обновление с ожиданием перезагрузки, отложенная перезагрузка): файлы в staging-папках становятся старше 1 суток и попадают в выборку. Пользователь видит «мусор» и в режиме корзины (где точки восстановления нет — `RestorePointGate` вызывается в `AgentHost` только для `Permanent`, `AgentHost.cs:1525-1527`) может удалить staging файлы незавершённого обновления. А `PerfLogs` с риском `low` попадает ещё и в автоматический `safe` пресет (см. M-01).

**Исправление:**
- Добавить для этих 4–5 правил `skipIfRunning` (например, `"setup.exe"`, `"setuphost.exe"`, `"TiWorker.exe"`, `"TrustedInstaller.exe"`, `"wusa.exe"` — только существующие валидные имена по правилу `SkipIfRunningMustBeAProcessImageName`).
- Ввести в `CleanRule`/каталог опциональное свойство `skipIfPendingReboot: true` (или специальную серверную проверку категории системного сервисинга): при истинном `PendingReboot.Read().IsPending` пропускать правило с честным `SkippedRule.Reason` (по образцу `SkipIfRunning`).
- Перевести `PerfLogs` на `risk: medium` (или удалить из `cleaning` и оставить read-only метрику/переход к cleanmgr) — удаление журналов PerfCounter/WPR никогда не должно входить в автоматический «безопасный» пресет.

### M-12. Новые каталоги `apps-install.json` и `apps-oem.json` не входят в release-gate `--validate-catalogs`, хотя документация и `AGENTS.md` смешивают их в одно описание

- **Где:** `src/Wc.Core/Catalog/CatalogValidator.cs:166-205` (`ValidateDirectory` / `ValidateEmbedded` читают только Cleaning, Privacy, Apps + i18n); `src/Wc.Core/Wc.Core.csproj:25-34` (все 5 JSON каталогов вшиваются в ресурсы); `src/Wc.Core/Catalog/PlanV2Catalogs.cs:31, 81` (отдельные `InstallCatalogStore.LoadEmbedded()` и `OemCatalogStore.LoadEmbedded()`); `build.ps1:128-130`.
- **Суть:** сборочный гейт печатает `4 file(s), 174 entries` и проверяет только 3 основных rule-каталога (`61 + 81 + 32 = 174`) и `en.json` overlay. Новые `apps-install.json` (`18` записей) и `apps-oem.json` (`18` записей) проверяются только своими `LoadEmbedded`/`Parse` внутри модульных тестов, но **не** проходят в `CatalogValidator` cross-file проверки (уникальность `Id` между всеми каталогами, запрет конфликта с `protectedPackages` на уровне общего валидатора, проверка переводов групп/названий). Например, `OemCatalogStore` сам проверяет `AppxService.IsProtected` — это хорошо, но `InstallCatalogStore` не проверяет уникальность `WingetId` (один и тот же пакет может быть добавлен дважды под разными внутренними `install.*` ID) и не проверяется `CatalogValidator` в headless gate. В `AGENTS.md` и `docs/TECHNICAL.md` состав описывается так, будто все файлы в одном числе 174.

**Исправление:**
- Включить вызов `InstallCatalogStore.Parse` и `OemCatalogStore.Parse` (и чтение файлов из `catalog/` в `ValidateDirectory`, и embedded копий в `ValidateEmbedded`) в `CatalogValidator` с перекрёстной проверкой: уникальность всех внутренних `Id` по всем пяти каталогам, уникальность `WingetId` в install-каталоге, `OemCatalog.Package` вне `AppxService.ProtectedPackages` и вне существующего allowlist/коллизий (если нужен запрет дублей).
- Чётко печатать состав в `Summary`: текущие `4 file(s)` — это **3 rule-каталога + 1 i18n overlay**, а `174` — только записи трёх основных каталогов (`61 + 81 + 32`), без 36 записей install/OEM. После подключения двух новых каталогов это будет 6 проверяемых JSON-файлов и 210 записей правил (`174 + 18 + 18`), либо можно явно выводить отдельные счётчики `core entries` и `install/oem entries`, чтобы числа не смешивались в документации. Синхронизировать описание в `AGENTS.md` и `docs/TECHNICAL.md`.

### M-13. Плановая очистка и её удаление сообщают успех при сбое; команда задачи привязана к потенциально исчезающему пути; параллельный запуск CLI и UI не синхронизирован

- **Где:**
  - `src/Wc.Core/Systems/ScheduledMaintenanceService.cs:95-114` (`Uninstall` глотает внутренние ошибки `DeleteTask`/`DeleteFolder` и всё равно возвращает `Ok: true`), `:46-93` (`Install` синхронно на UI в местах вызова);
  - `install.ps1:291-293` — `Unregister-ScheduledTask ... -ErrorAction SilentlyContinue` внутри `try { } catch { }` и немедленное «OptiBox uninstalled» без удаления пустой папки `\OptiBox\` в планировщике;
  - `src/Wc.App/MainForm.SystemCenter.cs:697-705, 761-769` — `ScheduledMaintenanceService.Install/Uninstall` выполняются синхронно прямо в UI click handler (COM регистрация задачи, отсутствие ожидания фоновой очереди);
  - `src/Wc.App/Program.cs:56-75` — `--cli` работает до `TryBecomeSingleInstance()`, в `CleanEngine` нет межпроцессного mutex;
  - `src/Wc.App/MainForm.cs:188` — `_agentPath = Environment.ProcessPath` используется и как путь плановой задачи (при запуске с USB-флешки/портативного каталога задача сохраняет путь, который после извлечения носителя исчезнет).

- **Риск и сценарии:**
  - Если служба Task Scheduler занята/недоступна или ACL папки `\OptiBox\` не даёт удалить задачу текущему процессу, `Uninstall` показывает «задача удалена», хотя задача осталась активной и продолжит запускаться. Аналогично деинсталлятор `install.ps1` пишет успех и оставляет работающую задачу.
  - При параллельном ручном запуске `--cli clean --yes` и работающем UI очистке (CLI намеренно обходит single-instance mutex) два процесса сканируют и удаляют одни и те же файлы, а главное — параллельно ротируют один `deletion-audit.jsonl` через `SafeFileOps.AppendLineRotated` с `FileShare.ReadWrite` (`SafeFileOps.ShareAll`, строки 20, 182, 200) и `File.Move(src, dst, overwrite: true)` без блокировки ротации: гонка при ротации приводит к пропуску записей/ошибкам `File.Move` (часть проглатывается в `TryAppendAudit` как `AuditWriteFailures`, но в recycle-пути аудит фактически молча не пишется — для permanent срабатывает fail-closed `AuditUnavailable` и **отказывает удаление** под нагрузкой!).

**Исправление:**
- В `ScheduledMaintenanceService.Uninstall` различать «задачи/папки нет» (HRESULT `0x80070002` / `0x80070003`) и реальную ошибку; если `DeleteTask` бросил и задача после этого всё ещё существует (`IsInstalled()`/проверка `GetTask`) — возвращать `Ok: false` с реальным detail. В `install.ps1` вызывать `Unregister-ScheduledTask` с проверкой результата и писать предупреждение (или `throw` до удаления файлов — лучше удалять задачу **до** удаления файлов установки, чтобы при сбое удаления задачи установка оставалась консистентной, а не теряла файлы с живым расписанием). Сообщать оставшуюся папку `\OptiBox\`, не удалять чужие задачи внутри неё.
- Оборачивать `Install`/`Uninstall` задачи в `RunSysUi(async () => await Task.Run(...))` с индикацией занятости кнопки.
- Ввести машинный межпроцессный mutex очистки (`Global\OptiBox.Clean` или `Local\OptiBox.Clean` с проверкой прав) для GUI, CLI и elevated clean (`CleanExecute`), либо хотя бы для audit-ротации открывать файл с `FileShare.None` + ограниченным retry и сериализовать ротацию одним named mutex. Для планировщика задачи проверять, что `exePath` лежит в постоянной папке (не съёмном томе, не в `Temp`), иначе явно предупреждать пользователя.

### M-14. Release-гигиена: весь объём работ не закоммичен, документация рассинхронизирована с тестами и путями файлов, CI пропускает non-elevated контур

- **Где и факты:**
  - `git status`: 47 изменённых tracked-файлов и 51 untracked проектных файлов (каталоги, 17 ADR, сервисы, UI, тесты), всё не попало ни в один коммит и не проверено GitHub Actions на `main`.
  - `AGENTS.md:28, 143, 165` и `docs/TECHNICAL.md` утверждают «886 тестов (876 пройдено, 10 пропущено)». Фактический прогон обнаружил **887** тестов: **876 пройдено + 10 пропущено + 1 провалено**. Статический гейт `tests/ReleaseSafety.Static.ps1:94-98` проверяет документацию regex только на древние числа `777/789/799` и `34/49`, поэтому пропуск тестового числа на 1 не ловит.
  - `docs/TECHNICAL.md` в разделе W1–W2 ссылается на файл `Status/ProcessService.cs` — такого файла нет; `ProcessService` и `ProcessRow` объявлены в конце `src/Wc.Core/Status/SystemLoadSampler.cs:185-301`, а CPU-замер в `Status/ProcessSampler.cs`.
  - `build.ps1:157-177` допускает пропуск **10 дополнительных** тестов `[NonElevatedFact]` (реальные pipe handshake/broker/agent multi-job/tamper tests и `JournalIntegrity` Display) при запущенном от администратора процессе тестов. Стандартный раннер GitHub Actions `windows-latest` по умолчанию работает под elevated Administrator. Следовательно, **на CI ни один из 10 live-тестов не запускается, и ещё 10 важнейших тестов реального pipe-брокера и отказа от forged/tampered jobs пропускаются**. Эти проверки выполняются только если разработчик вручную прогнал тесты из non-elevated терминала на своей машине — и именно сейчас полный офлайн-прогон красный из-за `reg.exe` в песочнице.

**Исправление:**
- После закрытия P1 разбить незакоммиченный массив на логические коммиты (remediation прошлого аудита отдельно, W1–W4, W5–W9, W10–W16 отдельно) и прогнать CI в не-elevated контексте хотя бы на одном джобе (`runas` standard user на VM/self-hosted раннере, либо явный отдельный job, где `NativeProcess.IsElevated()` возвращает false). На `windows-latest` проверить реальный Principal и зафиксировать в логе число skipped с точным списком имён (уже частично сделано в `build.ps1`, но разрешено скрытие важного контура).
- Обновить `AGENTS.md`/`docs/TECHNICAL.md` после финального зелёного прогона: фактическое число тестов (887 или новое после добавления регрессий), реальный путь `ProcessService` (`SystemLoadSampler.cs`) и точное описание состава каталогов. Усилить `ReleaseSafety.Static.ps1` (или unit-тест документации) чтением актуального количества `[LiveFact]`/тестов из TRX либо явного метаданных-файла, а не хардкод старых чисел.

---

## 7. Проблемы P3 — невысокой критичности / технический долг

### L-01. Парсер импорта INI падает на 2-частном `ExcludeKey`, а `UserCleanerStore.LoadRules` читает файл целиком до проверки лимита на UI-потоке при старте

- **Где:** `src/Wc.Core/Clean/UserCleanerImportService.cs:223-231` (`ParseExclude`), `:353-376` (`LoadRules`); `src/Wc.App/MainForm.cs:189` (`LoadRules()` синхронно в конструкторе `MainForm`).
- **Суть:** `ParseExclude` проверяет `if (parts.Length < 2) return null;`, но читает `parts[2]` (`строка 228`). Строка вида `ExcludeKey1=FILE|C:\foo` даёт `parts.Length == 2` и бросает `IndexOutOfRangeException` вместо записи в `Rejected`. В UI клик обёрнут в `RunSysUi`, так что окно не падает, но пользователь получает необработанное сообщение индекса вместо понятной диагностики. В `LoadRules` сначала выполняется `reader.ReadToEnd()` (строка 366) и только потом `text.Length > MaxBytes` — плюс сравнивается число UTF-16 **символов**, а лимит задан в байтах (`MaxBytes = 256 КБ`). В каталоге `%LOCALAPPDATA%\OptiBox\UserCleaners` может быть до 50 файлов `*.ini`; заранее положенный туда большой файл (не через `Save`, а копированием в папку) прочитается полностью при старте приложения до фильтрации.

**Исправление:** проверять `parts.Length < 3` (и непустой `parts[1]`/`parts[2]` безопасно через `.ElementAtOrDefault`); в `LoadRules` перед открытием проверять `new FileInfo(file).Length > MaxBytes * 2` (грубый верхний предел по байтам), а затем читать поток максимум `MaxBytes + 1` байт через ограниченный буфер и проверять реальное число прочитанных байт/валидность UTF-8. Загрузку правил в конструкторе `MainForm` выполнять лениво или в фоне с последующим `ReloadCleanRulesFromStore`. Добавить fuzz/property-тест: парсер никогда не бросает исключение на любых строках `Key=Value` длиной до 64 КБ.

### L-02. Пункты контекстного меню запускают OptiBox без пути выбранного объекта, HKCU-изменения идут через UAC, мелкие неточности `PATH`/UI

- **Где:** `src/Wc.Core/Systems/UserEnvironmentServices.cs:354-362, 367-383, 534-557`; `src/Wc.App/MainForm.PlanV2Cards.cs:384-398`; `src/Wc.App/Program.cs:84`.
- **Суть:**
  - `Command` каждого verb равен просто `"C:\...\OptiBox.exe"` без `%1` / `%V` (строки 357, 359, 361). Даже если добавить `%V`, `Program.Main` не читает путь файла/папки из аргументов (кроме `--lang` и `--agent`/CLI). Пункт «Открыть в OptiBox» просто поднимает окно программы, игнорируя выбранный файл/папку. Все 3 пункта также имеют одну локализованную подпись и одно ключевое имя `OptiBox` в разных ветках (`Directory`, `Background`, `*`) — пользователь, включивший «пункт контекстного меню», не видит в combo, чем три строки отличаются (`MainForm.PlanV2Cards.cs:385` делает `KeyPath.Replace(@"HKCU://Software//Classes//", "")` с прямыми слешами вместо обратных, поэтому замена вообще не срабатывает — косметика, но именно из-за неё полный `HKCU:\...` виден в UI, а ID папок не различить).
  - Изменение `HKCU:\Software\Classes\...` и `HKCU:\Environment\Path` не требует прав администратора, но завернуто в elevated `WcCapability` (`ApplyContextMenu`, `SetUserPath`) и показывает лишний UAC. При запуске UAC с чужой учётной записью администратора хочется убедиться, что HKCU правильно перенаправлен через `UserContext.TargetSid` (в RegistryService механизм есть), но `ContextMenuService` дополнительно зависит от `Environment.ProcessPath` в elevated агенте — это тот же путь exe, ок.
  - `UserPathService.Write` (строка 555) возвращает новый `Change(ChangeKind.Change, ...)`, даже если внутренний `RegistryService.Write` вернул `ChangeKind.Skip` (значение уже совпадало), создавая ложный вид изменения.

**Исправление:** либо добавить `"%V"`/`"%1"` в command и поддержать аргумент открытия объекта в `Program.Main` (проверяя валидный путь), либо переименовать пункт честно в «Запустить OptiBox из контекстного меню» (но тогда функциональная ценность сомнительна — лучше поддержать путь или убрать verb с файлов). Перенести HKCU-only переключатели в non-elevated журналируемый контур после исправления подхода из H-03, чтобы не тревожить UAC ради HKCU. В `UserPathService` возвращать `change.Kind` исходного `RegistryService` и `change.IsError`, а не создавать новый `ChangeKind.Change`. Исправить `.Replace` на нормальный `Path`/`Substring` отображения ветки (`Directory`, `Background`, `*`) и различать подписи пунктов.

### L-03. Сбой записи `SetStatus` посреди отката теряет список уже полученных исходов; журнал перезаписывает весь JSON сессии на каждое событие

- **Где:** `src/Wc.Core/Apply/ApplyEngine.cs:412-451` (особенно `449` `_journal.SetStatus(...)`); `src/Wc.Core/Elevation/AgentHost.cs:378-383` (общий `catch` добавляет `ResultItem(false, null, ex.Message)` без частичного списка); `src/Wc.Core/Journal/Journal.cs:192-247` (`RecordPending`/`Complete`/`TagCatalogEntry` перезаписывают `Persist(session)`), `:309-328` (`SetStatus` читает и перезаписывает весь файл).

- **Суть:** при откате из N записей после успешного отката первых k записей `SetStatus` может бросить `IOException` (диск переполнен, AV заблокировал замену). Исключение вылетает наружу из `RevertSessionCore` — локальный `items` теряется, агент отдаёт только общую строку ошибки, и пользователь не знает, какие k объектов уже восстановлены, хотя изменения в ОС произошли. Отдельный perf-эффект: каждая запись в журнал `RecordPending`/`Complete`/`SetStatus` заново сериализует весь список `Entries` сессии, шифрует DPAPI, подписывает HMAC, пишет временный файл и делает `Flush(true)` + `Move(overwrite)`. Для пакета на N реестровых значений — `2N` полных перезаписей и `O(N²)` сериализаций (например, 200 изменений — ~40 000 сериализованных вхождений элементов и 400 fsync на диск).

**Исправление:** в `RevertSessionCore` оборачивать `_journal.SetStatus` в локальный `try/catch`: если запись в журнал не удалась, не прерывать и не выбрасывать уже собранный `items`, а добавлять явную пометку в результат (`JournalNote`/исключение оборачивать в отдельный `RevertItem` с `Failed` по записи, сохраняя фактическое состояние уже выполненных шагов). Для масштаба журнала перейти к append-only событийной модели (append-записи `Pending`/`Complete`/`Status` с `AppendLineNoFollow(..., flushToDisk:true)` в сессионный `.jsonl` с одним HMAC-chained индексом или периодическим snapshot раз в K записей/при закрытии сессии) — тогда запись `Pending` будет `O(1)` по размеру сессии вместо `O(N)`.

### L-04. Схема питания и сброс сети объявлены необратимыми и идут мимо журнала, хотя план питания тривиально обратим; широкая проверка активного плана

- **Где:** `src/Wc.Core/Elevation/Broker.cs:109` (`SetPowerPlan` = `IrreversibleMutation`); `src/Wc.Core/Elevation/AgentHost.cs:1327-1337` (`JobSetPowerPlan`), `:1703-1711` (`JobResetNetwork`); `src/Wc.Core/Network/NetworkHealthServices.cs:223-234` (`ResetStack`); `src/Wc.Core/Systems/WindowsHealthServices.cs:256` (`line.Contains('*')`).

- **Суть:** предыдущий активный GUID плана питания заранее известен (`PowerPlanService.List().First(p => p.Active).Guid`) и возврат выполняется той же командой `powercfg /setactive <before>` — это классическая обратимая мутация, но она классифицирована `IrreversibleMutation` и не пишется в журнал, а потому требует UAC и не попадает в «Откатить последнюю сессию». `ResetStack` выполняет `netsh winsock reset` и `netsh int ip reset` последовательно без записи прежних DNS/параметров и без `RestorePointGate`; если второй вызов падает, первый уже сбросил Winsock, а наружу возвращается `(Ok=false, RebootRequired=false)` — признак перезагрузки сбрасывается в `false`, хотя сброс Winsock частично выполнен и перезагрузка всё равно может потребоваться (возвращаемый флаг `reboot` там равен `ok`, строка 233). В `PowerPlanService.List` активность определяется также по `line.Contains('*')` (буквально любая звёздочка в любой части строки) — надёжнее только `line.TrimStart().StartsWith('*')`.

**Исправление:** перевести `SetPowerPlan` в журналируемую обратимую настройку (или записывать before-GUID и делать проверяемый revert), снизив категорию в `WcCapabilityPolicy` и проверив на VM возможность смены активной схемы без elevation; в `ResetStack` возвращать `RebootRequired: winsockOk || ipOk` (или `true` при попытке сброса Winsock) и фиксировать частичный результат по каждой команде (`winsockExit`, `ipExit` в detail), не связывая флаг перезагрузки с общим успехом. Сузить regex/проверку активного плана до начального `*`.

### L-05. Сборка и зависимости: `TreatWarningsAsErrors=false`, отсутствуют lock-файлы NuGet, подавлен `NU1701`, нет preflight `.NET 10 Desktop Runtime` в установщике

- **Где:** `src/Wc.Core/Wc.Core.csproj:9` (`TreatWarningsAsErrors=false`), `Directory.Build.props` (не включает `TreatWarningsAsErrors`/`EnableNETAnalyzers`), `src/Wc.App/Wc.App.csproj:30-31` (`NoWarn="NU1701"` у `InProcCom`), отсутствие `packages.lock.json`, `build.ps1:233-235` (`deploy` по умолчанию `--self-contained false`), `install.ps1` (0 упоминаний проверки .NET runtime).

- **Суть:**
  - Сборка сейчас чистая (0 warnings), но ничто не мешает следующему PR внести предупреждения компилятора/анализаторов — они не сломают сборку и `build.ps1` не проверяет строку «Предупреждений: 0» (проверяется только exit code и тесты). Roslyn analyzers и code-style анализ не включены явно (`AnalysisLevel`, `EnforceCodeStyleInBuild`).
  - Зависимости не зафиксированы lock-файлами с хэшами; CI восстанавливает плавающие транзитивные версии в пределах диапазонов пакетов, нет `RestoreLockedMode` и Dependabot/renovate обновлений. `NU1701` подавлен точечно без комментария причины — полезно задокументировать, почему InProcCom native/COM пакет безопасно подключается к `net10.0-windows10.0.26100.0`.
  - Дефолтный подписанный публичный пакет (`deploy` без `-Portable`) требует предустановленного **.NET 10 Desktop Runtime (x64)** — это честно написано в `README.md:54` и `README.ru.md:54`, но `install.ps1` этот prerequisite не проверяет. Пользователь без .NET 10 установит ярлык, который не запускается.

**Исправление:**
- Включить `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` (хотя бы для Release CI или во всех проектах после чистки существующих предупреждений — сейчас их 0) и `<EnableNETAnalyzers>true</EnableNETAnalyzers>` в `Directory.Build.props` (исключая шумные UI правила через `.editorconfig` осознанно).
- Включить `RestorePackagesWithLockFile` + `packages.lock.json` (закоммитить lock-файлы), проверять `dotnet restore --locked-mode` в CI, добавить еженедельный CI-job с `dotnet list package --vulnerable --include-transitive` (сеть доступна на GitHub runner). Обновить patch-версии из §2.2 и WinGet обеими пакетами `1.30.320` после VM-проверки обновлений.
- В `install.ps1` (и `setup.ps1` до UAC) для framework-dependent пакета проверять наличие подходящего shared framework `Microsoft.WindowsDesktop.App` версии `10.x` через стандартный путь `%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App` (учитывая x64 хост и `DOTNET_ROOT`) или запуск апекс `dotnet --list-runtimes` по полному пути; при отсутствии выдавать понятную ошибку со ссылкой на скачивание .NET Desktop Runtime x64 **до** копирования файлов. Для широкой публичной раздачи рассмотреть `-Portable` (self-contained) вариант по умолчанию.

### L-06. `LanguagePacks.Register` не вызывает валидатор, проверка слотов отвергает законный порядок слов, `Loc.Missing` читается вне блокировки

- **Где:** `src/Wc.Core/Localization/LanguagePack.cs:34-35, 48-52, 89-112`; `src/Wc.Core/Localization/Loc.cs:22, 57-60`.
- **Суть:**
  - `Register` принимает любой `LanguagePack` и кладёт в глобальный `Registry` без вызова `Validate`, несмотря на заявление комментариев о валидации пакетов. Пакет `"en"` можно перезаписать (`Unregister("en")` запрещён, а `Register` — нет), после чего `Loc.TranslateFor` возьмёт строку из этого пакета. Сейчас вызовы `Register` — только внутренние/тесты, поэтому низкий риск, но API-примитив ловушечный.
  - `Validate` сравнивает `Slots(key)` и `Slots(value)` через `SequenceEqual` по **порядку вхождений**: корректный перевод с перестановкой слов (`"{0} of {1}"` → перевод с `{1}` раньше `{0}`) будет отклонён как ошибка плейсхолдеров, хотя форматирование валидно. Напротив, отсутствие второго `{0}` или лишний `{2}` выявится; порядок проверять не нужно, а вот набор индексов и форматы с подсчётом кратности — нужно. Также regex `Slot` игнорирует `alignment` (`{0,10}`), хотя `LocalizedText` его поддерживает.
  - `Loc.Missing` — публичный `List<string>`, в `Translate` он защищён `lock (Missing)`, но внешний читатель диагностики (тесты/панель диагностики), читающий `Loc.Missing.ToArray()` без того же lock, может столкнуться с гонкой модификации при параллельном вызове `Loc.Tr` из фоновых потоков.

**Исправление:** проверять `Validate` внутри `Register` и бросать `ArgumentException` при нарушениях (защитив `"en"` от перезаписи или явно выделив метод тестового сброса); сравнивать слоты как отсортированный список пар `(index, format)` (с сохранением `format`, при необходимости alignment не влияет на смысл, но можно включить), а не исходную последовательность; сделать `Missing` приватным и отдавать `GetMissingSnapshot()` под lock.

---

## 8. Тестовое покрытие и что не покрыто

### 8.1. Общая картина

- Исходный код (без `bin`/`obj`): `src/Wc.Core` — **111** `.cs` (~23 790 строк), `src/Wc.App` — **34** (~15 102 строки), `src/Wc.Agent` — **1** (25 строк); итого **146 файлов, 38 917 строк**. Тесты `tests/Wc.Tests` — **60** `.cs` (12 394 строки, **887** исполняемых тест-кейсов при текущих параметрах `Theory`).
- Сильные зоны: каталоги и `CatalogValidator`, `CleanEngine`/`SafeDeleter` (идентичность, reparse, аудит, исключения, skip-if-running, отмена), журнал и `JournalRepair` (HMAC, DPAPI, индекс, карантин, strict listing), привязка брокера (H-1/H-3/secret/hash/tamper/timeout/Keyless — много офлайн-тестов на fake-провайдерах), UI dark theme/DPI/`Loc.Tr`/weekly dashboard, `ChangeSet`/`ApplyEngine` планирование и revert-step контракты, защита служб/задач.
- **Проблема природы покрытия:** высокая доля новых тестов проверяет «политику на входе» и «тип возвращаемого DTO», но **не исполняет джобу до реального внутреннего результата с журналом/потомками/таймаутом**. Отсюда H-03 (журнал не открыт, операция падает, но тест проверял лишь `IsAllowedTarget` и `CreateRevertStep`), H-04 (тест DNS проверяет `DnsService.ApplyCore`, но не `JobSetDns`, и брокерный `ResultItem.Ok` никем не сверяется с `SimpleResultDto.Ok`), M-04 (тест кормит синтетический формат версии без даты) и M-03 (нет тестов `OsRepairStatusService`).
- **Количественная оценка через упоминания типов (прокси-метрика, не line coverage):** в `src/Wc.Core/Systems` **31 из 48** публичных типов не упоминаются по имени в тестах. В `WindowsHealthServices.cs` имена `WindowsUpdateService`, `PowerPlanService`, `BatteryReport`, `DriverInventoryService`, `OsRepairStatusService`, `ServiceInventoryService`, `UpdateHistoryService` имеют **0** прямых вхождений в тестовых файлах (часть вызывается лишь косвенно через UI/CLI, но их JSON-парсеры и ветки ошибок тестами не фиксируются). `DefaultAppsService`, `LeftoverService`, `UserCleanerStore.Save/LoadRules`, `ScheduledMaintenanceService.Install` также имеют 0 прямых тестовых упоминаний.
- **Line/branch coverage % не приводится намеренно:** в проекте не подключён `coverlet.collector`/`dotnet-coverage` и нет coverage-gate в CI. Встроенный коллектор `dotnet test --collect:"Code Coverage"` доступен на машине (пробный запуск 7 тестов `AuditRegressionTests` прошёл 7/7 и создал `.coverage`), но построение полного отчёта было ограничено политикой запуска standalone-утилиты конвертации в текущей песочнице. Для управляемого проекта нужен воспроизводимый отчёт Cobertura/Sonar в CI с порогом по **изменённым строкам** (patch coverage), а не только общему среднему проценту.

### 8.2. Слепые зоны по подсистемам (что добавить в первую очередь)

| Подсистема | Пробел в покрытии | Минимальный тест, который поймал бы найденные дефекты |
|---|---|---|
| `AgentHost` джобы Plan v2 | Почти нет тестов самих методов `Job*` через `AgentHost.Run` / `ExecuteJob` (`JobSetDns`, `JobSetDoh`, `JobSecureWipe`, `JobDriverMaintenance`, `JobInstallWindowsUpdates` — 0 прямых упоминаний) | Вызывать закрытый диспетчер через in-process тест-шов на моках сервисов, проверять `ResultItem.Ok` и `BrokerResult.Ok`. |
| `CliRunner` clean | Проверяется только help/unknown verb/preset bogus и запрет без `--yes` (`PlanV2Tests`), `--what-if` чистого пресета частично; реальный эффект `--rules` и exit code при `Failed > 0` не проверяются | Чистая функция построения списка правил + мок/тест `CleanReceipt` с `Failed` → exit 1 и `ok:false`; отказ на неизвестный флаг. |
| `SecureWipe` отмена/IO ошибки | Проверены только штатное перезаписывание файла, отказ каталога, пустой массив и один удачный `WipeFreeSpace` на temp-папке с 1 проходом | `cancelled` на втором проходе файла и внутри `WipeFreeSpace` → не truncate, `Ok:false`, нет `.tmp` после инжектированного `IOException`. |
| `FolderRelocation` / `Wallpaper` | Только валидаторы путей и `CreateRevertStep` на готовых `JournalEntry` | Реальный вызов из UI-контекста с фейковым Win32 shell writer и production-MAC журналом → отсутствие `No active journal session`, успешная запись и revert. |
| `OsRepairStatusService` / `DriverCenterService.ParseEnumDrivers` | `OsRepairStatusService` вообще не упоминается; `ParseEnumDrivers` тестируется раздельными версией и датой | Чистый парсер на реальных RU/EN фикстурах: строка `04/08/2024 6.0.0.89`, 1 элемент после `ConvertTo-Json`, «is NOT Dirty», ошибка доступа `fsutil`. |
| Live-поведение privileged мутаций | Все 10 `[LiveFact]` пропущены в обычном прогоне; новые capabilities Plan v2 live-тестами вообще не покрыты | Автоматизированный VM-профиль (одноразовая снапшот-VM) с прогоном live-тестов в elevated и non-elevated контексте + снапшот `Process.HandleCount`. |
| Нагрузочные/стресс-сценарии handles и аудита | Нет тестов на 10k–250k файлов с измерением времени, числа trace-строк и роста handles; нет стресс-теста 50–100 циклов WinGet/WUA/подписей | Бенчмарк-инструмент (BenchmarkDotNet или ручной harness вне CI) с критериями: trace ≤ N строк/сек, handles на плато после прогрева. |

### 8.3. Что обязательно проверить на одноразовой Windows VM

1. **Сборка и установка:** `reg.exe` разрешён → полный `build.ps1 -SkipPublish` зелёный (ожидаемое число тестов после фиксов и без неожиданных пропусков).
2. **Установщик и bootstrap:** `setup.ps1` и `install.ps1` с пробелами в пути, `setup.ps1 -Uninstall` с `-AllowDevInstall` на dev-пакете (проверить, что требование подписи/dev-флагов согласовано между pre-elevation и elevated этапами), подписанный пакет на системе **без** .NET 10 runtime (сейчас установится, но не запустится — L-05), отсутствие сертификатов в хранилищах доверия.
3. **Брокер и отмена:** UAC при стандартном пользователе с вводом пароля администратора (over-the-shoulder) и при split-token одного пользователя — `SetUserPath`, `ApplyContextMenu`, `CleanAnalyze`/`CleanExecute` с `Exclusions` и `CustomRules` работают именно на целевой учётной записи и её `HKCU`/профиле. Закрыть окно `OptiBox` крестиком/через диспетчер задач в середине `CleanExecute` и `InstallWindowsUpdates` — агент обязан остановиться и завершиться (H-05).
4. **Журнал и durability:** принудительное завершение питания/BSOD стенда после `RecordPending` до мутации и между мутацией/`Complete`; проверить, что `SelectLatestForRevert` видит честный индекс и Pending-сессию и откатывает `before`.
5. **Сетевые настройки и очистка:** адаптер с отключённым IPv6 — статус DNS не должен быть `Ok=true` (после фикса H-04), откат IPv4/IPv6 корректен; `Doh` на Windows 10 (`NotApplicable`) не даёт зелёный `Ok=true`; включение/очистка DoH с предсуществующими ручными DoH-записями не удаляет их без явного указания; правила `$Windows.~WS`/`$WinREAgent` пропускаются при pending reboot/активном setup.
6. **Драйверы и планировщик:** экспорт драйверов в каталог с пробелами → удаление строго проверенного `oemNN.inf` → восстановление из того же `backupId`; отключение Task Scheduler service / запрет удаления задачи даёт честную ошибку `Uninstall` и деинсталлятора, а не ложное «задача удалена»; расписание создаётся на несъёмном диске и выполняет только `safe` пользовательские правила с честным exit code.

---

## 9. Приоритизированный план устранения

Порядок построен по соотношению «риск данных/привилегий на единицу трудозатрат» и зависимостям между файлами.

### Этап 0 — стоп-линия перед публикацией (2–4 чел.-дн.)

| Шаг | Пункты | Что сделать и Definition of Done |
|---|---|---|
| 1 | **H-04** (брокер `Ok` и `JobSetDns`) | Нормализовать `ResultItem.Ok`/`allOk` из доменного `DomainOk`; починить выбор `last` в `FailureFromResults` (`Broker.cs:343` — брать `results[i]` сбойного задания); учитывать `!change.IsError`. Регрессионные тесты агента на `SetDns` partial, `FlushDns` fail, `CleanExecute` partial fail: `BrokerResult.Ok == false`, receipts сохранены. |
| 2 | **H-03** (перенос папки и обои) | Перевести на `LazySessionSink`/открытую серверную сессию (или корректный не-elevated writer с открытием сессии, но без ложного production журнала). Устранить `Refused` с мутацией без `AfterJson`/revert. End-to-end unit-тесты с реальным temp-журналом. |
| 3 | **H-01 и H-02** (пути в `RestoreDriverPackage` и `SecureWipe`) | Ввести `backupId` + admin-protected manifest + проверку точного драйвера и репарс-контроль, staging-only по умолчанию и gate restore point для удаления; в `SecureWipe` перейти на pinned no-follow хэндл с проверкой identity и отдельную deny-policy каталогов, удаление по disposition handle. Тесты на junction/hardlink/чужие пути/неверный бэкап. |
| 4 | **H-05** (таймауты и осиротевший агент) | В reader-цикле pipe ставить `_pipeCancelRequested = true` при неожиданном EOF/обрыве; связать `DeadlineExceeded` со всеми циклами/`ProcessProbe`; согласовать внутренние таймауты `WuRepair` с бюджетом; ввести единый блокирующий механизм новых батчей, пока старый child жив. Тест «обрыв pipe → агент остановился». |

### Этап 1 — правда в результатах и безопасность повседневных действий (4–6 чел.-дн.)

| Шаг | Пункты | Что сделать |
|---|---|---|
| 5 | **M-01, M-02** | Починить семантику `--rules` и запрет неизвестных флагов, исключить `RequiresAdmin` из non-elevated `safe`, честный exit code по `Failed`; поднять риск `PerfLogs` до `medium` (M-11). В затирании убрать `SetLength(0)` при отмене, гарантировать удаление `.tmp` в `finally`, честные `Ok`/полные проходы. |
| 6 | **M-03, M-04** | Исправить скрипт dirty-bit (системный диск, код возврата, tri-state без «NOT Dirty»), принудительные массивы JSON и обработку одиночного `Object` в C#. Исправить парсинг `date + version` на одной строке `pnputil` и golden-тесты на реальных фикстурах RU/EN с явной кодировкой stdout. |
| 7 | **M-10, M-11** | `DohService` при частичном изменении возвращает `Change` с `IsError=true` и реальным `afterJson` (не `Refused`), `Clear` не задевает чужие/неуправляемые записи, `NotApplicable` не `Ok=true`. Добавить `skipIfRunning` и проверку `PendingReboot` для сервисных папок обновлений. |
| 8 | **M-08, M-09** | Исключить или отдельно подтверждать импорт рискованных флагов; полный diff без `.Take(20)` и с перечнем ID твиков. Проверка Authenticode через `WinVerifyTrust` либо честные нейтральные метки подписи без «Microsoft» по одному Subject. |

### Этап 2 — производительность, ресурсы и управляемость (5–9 чел.-дн.)

- **M-05 (perf):** троттлинг `ReportStep` до 2–4 раз/сек и удаление per-file `Trace`; убрать тройной probe перед recycle и использовать переиспользуемый STA-worker на batch; один проход индекса `FileRepository` вместо `O(P×D)` обходов.
- **M-06 (COM/handles):** системно закрыть освобождение per-item COM объектов WUA/DriverUpdates/Scheduler, разделить WinRT projection lifetime и COM RCW; `SemaphoreSlim` на `SharedManager` и проверка не вызывать WinGet в 2 потока одновременно; стресс-тест handles на VM.
- **M-07 (UI):** `RefreshPowerPlans` в фон с защитой по `seq`; `SemaphoreSlim` неблокирующий вход для фоновых проверок; `Dispose` таймера в `OnFormClosed`/`Dispose`; объединение 4 PowerShell-запусков `HardwareHealthService` в один.
- **M-12, M-13 (каталоги/расписание):** интеграция install/oem каталогов в `CatalogValidator` и корректный `Summary`; честный `Uninstall` задачи в C# и PowerShell (удаление задачи до файлов в установщике, проверка остаточного состояния), `Install/Uninstall` вне UI-потока, mutex очистки/ротации аудита и запрет задачи на съёмном/USB пути.

### Этап 3 — процесс, тесты и техдолг (3–5 чел.-дн.)

- Закрыть **L-01…L-06**, настроить `coverlet.collector` или `dotnet-coverage` в CI с публикацией XML-отчёта и порогом покрытия изменённых строк.
- Добавить unit-тесты на 0 прямых упоминаний классы (`WindowsHealthServices` парсеры, `OsRepairStatusService`, `PowerPlanService` парсинг, `LeftoverService`, `UserCleanerStore`) и property-тест «парсеры INI/JSON никогда не бросают необработанные исключения на входе».
- Перенести 10 важных `[NonElevatedFact]` брокерных тестов на CI так, чтобы они реально исполнялись (non-elevated джоб/раннер), и открыть автоматический VM-пайплайн (Hyper-V/облачный эфемерный агент с revert snapshot) для минимум 10 текущих `[LiveFact]` и ключевых новых live-сценариев.
- Разделить работу на атомарные коммиты/PR; включить `TreatWarningsAsErrors` и lock-файлы; после финального зелёного `build.ps1 -SkipPublish` синхронизировать счётчики тестов, состав каталогов и пути файлов в `AGENTS.md` и `docs/TECHNICAL.md`.

---

## 10. Итоговый вердикт

- **Транспорт привилегированного брокера, основной журнал и базовый безопасный удалятор** спроектированы сильно — на уровне заметно выше типичного open-source Windows «чистильщика». За прошедший цикл исправлений из 17 старых пунктов 12 закрыты качественно (с небольшими оговорками), включая критический AUD-01.
- **Главный системный риск сейчас — стык старого надёжного ядра с быстро добавленным «Планом v2».** Новые джобы иногда повторяют внешний вид контрактов (`Change`, `IRevertStep`, `SimpleResultDto`, `FeatureFlags`, `DeletionPathPolicy`), не обеспечивая их семантику до конца: отсюда `Ok=true` на доменных сбоях, пустой `AfterJson` на частичных изменениях, journal-first без `StartSession`, проверка пути строкой вместо закреплённого хэндла и server-side проверки allowlist только в UI или не там, где нужно.
- **Рекомендация:** не выпускать публичный пакет и не мерджить текущий объём как единый коммит «план v2 готов». Закрыть **5 пунктов P1**, затем P2 по списку выше, прогнать полный зелёный офлайн-прогон в окружении с разрешённым `reg.exe` и провести VM-матрицу (UAC same-user / other-user, разрыв pipe, cancel/timeout WUA, реальные форматы `pnputil` и `fsutil`). До этого держать функциональные флаги рискованных операций по умолчанию выключенными и считать текущее дерево экспериментальной тестовой сборкой.

---

## 11. Статус устранения после remediation-прохода (тот же день)

Все 25 пунктов отчёта (5 P1, 14 P2, 6 P3) и частичные остатки прежних `AUD-04/05/06/10/16` отработаны в исходниках (поверх существующих незакоммиченных правок, без git commit и без публикации пакета). Две подгипотезы исходного отчёта были сняты после прямой эмпирической перепроверки и помечены выше прямо в тексте: массивы внутри свойств `ConvertTo-Json` не разворачиваются, а `_backgroundTimer` уже освобождался в `MainForm.OnFormClosed`. Также выяснилось, что тест `MaintenanceGate_FreshPointExists...` раньше неявно опирался на игнорирование доменного сбоя живого `ipconfig /flushdns` — фикстура заменена на детерминированный read-only `CleanAnalyze`, чтобы тест проверял gate, а не скрывал отказ DNS.

### Карта исправлений

| Пункты | Что изменено в коде | Ключевые файлы |
|---|---|---|
| **H-01** | HMAC-подписанный манифест бэкапа на производном машинном ключе (`DriverBackupGuard`). Restore переносит только хэш-проверенные файлы из манифеста в новый admin-only staging и передаёт в `pnputil` защищённый путь с `/subdirs`. Delete проверяет наличие **конкретного** `oemNN.inf` в подписанном манифесте и хэши его файлов и проходит `RestorePointGate`. | `DriverCenterService.cs`, `AgentHost.cs` |
| **H-02** | Отдельная `SecureWipe` политика: запрет Windows/Program Files/ProgramData/Boot/pagefile/Recycle.Bin/чужих профилей, reparse-предков, `nNumberOfLinks > 1`. Запись на закреплённом `FileShare.None` no-follow хэндле (`SafeFileOps.OpenWriteNoFollowPinned`) с повторной проверкой `FinalPathOf` и удалением disposition по тому же хэндлу. | `SecureWipeService.cs`, `SafeFileOps.cs` |
| **H-03** | Новые закрытые capabilities `RelocateUserFolder` и `SetDesktopWallpaper` (теперь **45** capabilities, все классифицированы и обрабатываются). Записи идут через серверный `LazySessionSink` и подписанный журнал агента. `Relocate` при частичном отказе делает компенсацию и сохраняет `AfterJson`/revert; `moveFiles` переносит файлы безопасно между томами с точным манифестом перенесённых файлов, который `KnownFolderRevertStep` возвращает перед сменой пути. Shell API при чужом over-the-shoulder профиле fail-closed отклоняется (не меняет профиль администратора). UI переведён на `RunBroker`. | `Broker.cs`, `AgentHost.cs`, `UserEnvironmentServices.cs`, `MainForm.PlanV2Cards.cs` |
| **H-04** | `EvaluateDomainResult` переводит `SimpleResultDto.Ok`, ошибки/аудит `CleanExecuteResultDto`, `WindowsUpdateInstallResult.Ok` и `WipeReceipt` в настоящий `ResultItem.Ok` и `allOk` (receipt сохраняется в `ResultJson`). `IsSuccessfulChange` учитывает `!IsError` в `JobSetDns`/`JobSetDoh` (и `NotApplicable` DoH больше не `Ok=true`). `FailureFromResults` берёт `ResultJson` сбойного задания, не соседнего. | `AgentHost.cs`, `Broker.cs`, тест `BrokerDispatchTests.cs` |
| **H-05** | Изолированный дочерний worker `OsUpdateWorker` для блокирующих WUA COM (`InstallWindowsUpdates` и `InstallDriverUpdates`): привязка к elevated родителю с совпадением образа/SHA-256, хэш входного JSON и секрет эха. Агент остаётся отзывчивым и по cancel/дедлайну/обрыву pipe убивает дерево worker (`Kill(entireProcessTree: true)`). Reader pipe ставит cancel и отменяет batch-токен при неожиданном EOF/исключении до штатного завершения. `ProcessProbe` получил перегрузку с `CancellationToken` (kill дерева при отмене) и используется с batch-токеном в `FlushDns`/`pnputil`/`DISM`/`SFC`/`powercfg`. Для `WuRepair` бюджет 30 мин при сумме внутренних таймаутов 25 мин. Межпроцессный mutex `Local\OptiBox.Broker` сериализует пакеты GUI/CLI, `Local\OptiBox.Clean` — удаления. | `WindowsUpdateCenterService.cs`, `Program.cs`, `ProcessProbe.cs`, `AgentHost.cs`, `Broker.cs` |
| **M-01** | Строгая валидация опций и позиционных аргументов по каждому CLI-глаголу; boolean-флаги не принимают значения. `--rules` на `clean` и `clean --elevate` резолвит точные существующие ID независимо от пресета; явный admin-ID без `--elevate` отклоняется; неизвестные ID — ошибка (код 2). Non-elevated `safe` исключает `RequiresAdmin` (печатается `excludedAdminRules`). `ok` и exit code зависят от `failed`/`auditSkipped`/отмены. `config import` синхронизирует задачу планировщика с настройкой. | `CliRunner.cs` |
| **M-02** | На отмене `WipeFiles` больше не вызывается `SetLength(0)`; честный текст явно предупреждает, что файл уже частично перезаписан и не удалён. `WipeFreeSpace` считает полные проходы, возвращает `Ok=true` только за все проходы, а временный `.tmp` удаляется в `finally` и при ошибках (факт неудачи удаления отражается в detail и `Ok=false`). | `SecureWipeService.cs`, `AgentHost.cs` |
| **M-03** | Dirty-bit берётся для `$env:SystemDrive` (не жёсткого `C:`), проверяется exit code `fsutil`, отрицание `NOT Dirty`/`не грязный` проверяется первым; при ошибке/нераспознанном выводе `Dirty` остаётся `н/д` и `Error` несёт причину (никакого ложного «чисто»). Чистый `ParseStatusJson` вынесен для тестов (плюс защитная поддержка и `Object`, и `Array`). | `WindowsHealthServices.cs` |
| **M-04** | Парсер `pnputil` разбирает реальную объединённую строку `date version` в `Version` и `Date` по отдельности, хранит дату как совпадение даты (не всю строку) и не сбрасывает label. Вывод `pnputil` читается с явной ANSI-кодовой страницей `GetACP` (`CodePagesEncodingProvider`) через `ProcessProbe.RunWithExitEncoded`. | `DriverCenterService.cs`, `ProcessProbe.cs` |
| **M-05** | Удалён per-file `Trace` в очистке, `ReportStep` троттлится до ~3 раз/сек. Проверка Recycle делает один `OpenPinned(forDelete:true)` вместо `DeleteProbe` + `OpenPinned` (право `DELETE` ловит sharing-lock без фактического удаления). Все фоновые recycle-чанки используют **один долгоживущий STA worker** вместо нового потока на каждые 200 файлов. `ListStore` перечисляет `FileRepository` один раз на вызов (с кэшем размера по `stem`) вместо `O(P×D)` обходов. | `AgentHost.cs`, `SafeDeleter.cs`, `WindowsRecycler.cs`, `DriverCenterService.cs` |
| **M-06** | В `PackageUpdates` убран ручной `ReleaseComObject` на WinRT-проекциях и преждевременное освобождение `connect`/`catalog` перед использованием `CatalogPackage`; тяжёлые операции сериализованы через `SemaphoreSlim`. В классическом COM WUA и `DriverUpdates` освобождаются `u`, `Identity`, `kbIds`, `found`, `toInstall`, `resultUpdates.Item`, `Candidate.Update` и остальные вложенные RCW. COM планировщика освобождается в `ReleaseAll` (`finally`). | `PackageUpdates.cs`, `WindowsUpdateCenterService.cs`, `DriverUpdates.cs`, `ScheduledMaintenanceService.cs` |
| **M-07** | `RefreshPowerPlans` работает в фоне через `Task.Run` с защитой от out-of-order по `seq` (не на UI-потоке и при входе на страницу, и после смены схемы). Фоновые проверки защищены неблокирующим `SemaphoreSlim` от наложения; `BackgroundTimerTick` проверяет `IsDisposed` и ловит исключения (сам таймер уже освобождался в `OnFormClosed` — см. уточнение выше). `HardwareHealthService` делает **один** PowerShell-вызов вместо 4 подряд. | `MainForm.SystemCenter.cs`, `NetworkHealthServices.cs` |
| **M-08** | Полный `Diff` включает недостающие флаги (`EnableSysprep`, `EnableWidget`, высоту/час расписания, хоткей/TopMost виджета) и точные списки включаемых/отключаемых ID твиков вместо `N → N`. UI показывает все пункты diff без `.Take(20)` и запрашивает отдельное явное согласие на каждое **вновь** включаемое рискованное флаг-значение (до применения профиля). В документации явно закреплено, что `FeatureFlags` — UX opt-in кнопок, а не server-side граница агента. | `ConfigProfile.cs`, `MainForm.SystemCenter.cs`, `CliRunner.cs` |
| **M-09** | Метка подписи опирается на `WinVerifyTrust` (`WTD_UI_NONE`, cache-only URL retrieval, без блокирующего сетевого CRL): проверенные системные файлы с каталожной подписью `.cat` получают «Подпись проверена», `Microsoft` выставляется только при пройденном `WinVerifyTrust` и подтверждённом издателе в сертификате. | `ProcessSampler.cs` |
| **M-10** | При частичном `DohService.Apply`/`Clear` сохраняется фактический `AfterJson` со статусом `Applied` и `ChangeKind.Change` + `IsError=true` + `DohRevertStep` (не пустой `Refused`, который пропускается откатом). `Clear` удаляет **только** пресетные профили OptiBox (`IsManagedEntry`) и не трогает сторонние DoH-серверы пользователя; `DohRevertStep` удаляет только добавленные/изменённые записи и проверяет IP-адреса. | `NetworkHealthServices.cs`, `AgentHost.cs` |
| **M-11** | Добавлено схемное поле `skipIfPendingReboot` (CleanRule + CatalogValidator + SCHEMA.md). Сервисные правила `$WinREAgent`/`$SysReset`/`$Windows.~WS`/`$GetCurrent`/`ESD` пропускаются при маркере перезагрузки (в Analyze и Clean) и при активных `setup`/`servicing` процессах. `PerfLogs` повышен до `risk: medium` и закрыт от активных `wpr`/`logman`. | `catalog/cleaning.json`, `CleanRule.cs`, `CatalogValidator.cs`, `CleanEngine.cs`, `SCHEMA.md` |
| **M-12** | `CatalogValidator` проверяет `apps-install.json` и `apps-oem.json` и на диске, и в embedded-ресурсах: выводит `6 file(s), 210 entries` (5 rule-файлов + `en.json`), проверяет кросс-уникальность ID со всеми каталогами, дубли `WingetId` и `Package`, null `entries`. Загрузчики сторов тоже усилены. | `CatalogValidator.cs`, `PlanV2Catalogs.cs`, тесты валидатора |
| **M-13** | `ScheduledMaintenanceService.Uninstall` проверяет наличие задачи до/после и возвращает `Ok=false` при неподтверждённом удалении; задача разрешена только на фиксированном диске. `install.ps1` удаляет задачу **до** удаления файлов и бросает ошибку, если она осталась. `Install`/`Uninstall` в UI выполняются через `Task.Run` с блокировкой кнопки и синхронизацией `_settings` только по подтверждённому результату. Введены mutex брокера и очистки. | `ScheduledMaintenanceService.cs`, `install.ps1`, `MainForm.SystemCenter.cs`, `Broker.cs`, `CleanEngine.cs` |
| **M-14** | CI дополнен проверкой уязвимых NuGet JSON; `ReleaseSafety.Static.ps1` дополнен защитой от регресса числа `886`; `AGENTS.md`, `docs/TECHNICAL.md` и `catalog/SCHEMA.md` синхронизированы (45 capabilities, 6 файлов / 210 записей, путь `ProcessService`, правила очистки). **Ограничение среды, а не кода:** на elevated GitHub `windows-latest` 10 `[NonElevatedFact]` по-прежнему пропускаются штатным правилом `build.ps1` — фактический их запуск требует non-elevated CI-раннера/агента. | `.github/workflows/ci.yml`, `tests/ReleaseSafety.Static.ps1`, документация |
| **L-01** | `ParseExclude` требует `parts.Length >= 3` и непустой путь. `UserCleanerStore.LoadRules` проверяет `FileInfo.Length` до открытия и читает ограниченный буфер до `MaxBytes` байт (никакого безграничного `ReadToEnd` в конструкторе UI). | `UserCleanerImportService.cs` |
| **L-02** | Команды context-menu передают `"%V"`/`"%1"`; `Program.ExtractLaunchTarget` извлекает путь и игнорирует `--lang`/флаги; выбранная цель логируется при запуске. `UserPathService` честно возвращает `Skip` и ошибки. В combo корректно отображается ветка реестра (`HKCU:\` парсится с обратными слешами). UAC для HKCU оставлен осознанно: без админ-ключа журнал в реальном профиле подписывать нельзя. | `UserEnvironmentServices.cs`, `Program.cs`, `MainForm.cs`, `MainForm.PlanV2Cards.cs` |
| **L-03** | `RevertSessionCore` собирает статусы и вызывает `SetStatuses` один раз на всю сессию (одна строгая загрузка и одна durable-запись вместо перезаписи JSON на каждый шаг отката). При ошибке записи статусов уже выполненные исходы отката не теряются — добавляется явный `RevertItem(Failed)` с объяснением. Полная запись `Pending` до мутации сохранена намеренно (контракт journal-first). | `Journal.cs`, `ApplyEngine.cs` |
| **L-04** | `SetPowerPlan` стал `ReversibleMutation`, пишет `powerplan` `before`/`After` в журнал и откатывается через `PowerPlanRevertStep` (проверка conflict по живому GUID). `ResetStack` выставляет `RebootRequired=true` при частично выполненных командах и показывает коды обеих команд. Активный план определяется только по ведущему `*`. | `Broker.cs`, `AgentHost.cs`, `WindowsHealthServices.cs`, `ApplyEngine.cs`, `NetworkHealthServices.cs` |
| **L-05** | `TreatWarningsAsErrors=true` и `EnableNETAnalyzers=true` в общих свойствах (0 предупреждений фактической сборки), NuGet lock-файлы во всех 4 проектах и `-p:RestoreLockedMode=true` в `build.ps1`, CI шаг блокировки уязвимых пакетов, документированное исключение `NU1701`. `install.ps1` до staging проверяет наличие .NET 10 Desktop Runtime (x64) для machine scope. Необязательный minor-бамп WinGet `1.30.320` сознательно отложен до VM-прогона (сейчас `1.29.380` без известных CVE; риск менять COM runtime без live-стенда выше выгоды). | `Directory.Build.props`, `*.csproj`, `packages.lock.json`, `build.ps1`, `ci.yml`, `install.ps1` |
| **L-06** | `LanguagePacks.Register` вызывает `EnsureBuiltIn()` и `Validate`, запрещает перезапись встроенного `"en"`. Проверка плейсхолдеров сравнивает мультимножество слотов (перестановка слов в переводе допустима, потеря/дубль слота — нет). `Loc.Missing` возвращает thread-safe snapshot под lock. | `LanguagePack.cs`, `Loc.cs` |

### Проверка исправлений и что осталось для VM

- Добавлен новый файл `tests/Wc.Tests/AuditFixClosureTests.cs` (**14** офлайн-регрессионных тестов) с реальными temp-журналами production-ключа, фейковыми shell-адаптерами, HMAC-манифестами и хэшами, инжектированной отменой/таймаутами и чистыми парсерами — без мутаций реальной ОС.
- Исправлены тестовые ожидания, которые проверяли старое (неверное) поведение: `BrokerDispatchTests` (receipt сбойного задания), `PlanV2Tests` (`Register` невалидного языкового пакета должен отклоняться), `CatalogValidatorTests` (`6 файлов / 210 записей` и 5 `file-missing` для пустой папки), `Wave2AuditTests` (`45` capabilities) и `AgentBindingTests` (offline follow-up вместо живого `FlushDns`).
- **Фактическая итоговая проверка (`.\build.ps1 -SkipPublish`, официальный скрипт без фильтров тестов):**
  - Release-сборка всех 4 проектов в `RestoreLockedMode=true` при `TreatWarningsAsErrors=true` — **0 ошибок, 0 предупреждений**;
  - каталоги на диске и embedded — **`6 file(s), 210 entries, errors 0, warnings 0`** дважды;
  - `ReleaseSafety.Static.ps1` — **`54` проверки**; UTF-8 BOM у всех `.ps1` на месте; уязвимых NuGet-пакетов **0**;
  - тесты — **901 всего: 890 пройдено, 10 ожидаемых `[LiveFact]` пропущено, 1 провалено** (`release-66818417ceba4e8babdfeecce2a18b10.trx`). Поимённая проверка TRX показала, что единственный упавший тест — `Wc.Tests.ApplyEngineTests.Execute_TargetedBackup_CapturesAffectedKey`, а stderr среды прямо подтверждает `PROGRAM BLOCKED BY SECURITY POLICY - reg.exe` (обход запрещён и не предпринимался). **Ни одного другого падения и ни одного неожиданного пропуска нет.** В окружении, где `reg.exe` разрешён, ожидается `891 passed / 10 skipped / 0 failed` — этот конкретный тест должен быть прогнан там.
- **Остаётся только live-VM валидация (не выполнялась на рабочей машине по правилам проекта):**
  1. Реальный прогон `InstallWindowsUpdates` и `InstallDriverUpdates` через новый `OsUpdateWorker` на одноразовой VM со снапшотом: cancel в середине установки, таймаут и закрытие UI — ни worker, ни elevated-агент не остаются живы, история WUA консистентна.
  2. Реальный цикл `pnputil /export-driver` → `DriverBackupGuard` манифест → `RestoreDriverPackage` / `DeleteDriverPackage` на тестовом драйвере в VM (проверка имени экспортируемого INF и папок внутри реального `pnputil` output).
  3. Реальный перенос тестовой shell-папки и смена обоев под same-user UAC, затем `RevertSession` из UI — возврат пути, файлов и обоев.
  4. `install.ps1` / `setup.ps1` (включая sandbox uninstall LiveFact, отсутствие .NET 10 runtime на чистой ОС и удаление расписания) и 10 исходных `[LiveFact]`.
  5. Нагрузочный замер handles на 50–100 циклах WinGet/WUA и повторная очистка на десятках тысяч файлов (ожидается меньше trace I/O, но реальные цифры снимать на стенде).
  6. Визуальная приёмка обновлённых карточек при DPI 125–200% и RU/EN.
