# ADR-0024. План v3 S7: снимок установки (Install Snapshot Diff) без kernel-драйвера и управляемые Win32-остатки

- **Статус:** принято
- **Дата:** 2026-12-27
- **Шаг плана:** S7 (`IMPLEMENTATION_PLAN_V3.md`, раздел 9)
- **Базовый коммит:** `1f5d107` (Plan v3 S6)

## Контекст

Пользователям нужна видимость того, что установщик добавил в систему, и безопасная уборка оставшихся папок после штатного удаления приложения. При этом OptiBox принципиально не использует ядерные minifilter-драйверы, не чистит реестр пачками и не запускает чужие строки `UninstallString`.

## Источники идей и лицензионная чистота (clean-room)

- **Источник идеи:** официальный продуктовый принцип «Install Tracker / монитор установки» CrystalIdea Uninstall Tool (`https://crystalidea.com/uninstall-tool/install-tracker-installation-monitor` и официальный репозиторий `https://github.com/crystalidea/uninstall-tool`).
- **Что взято и что нет:** взята только **идея сравнения состояния до и после установки**. Мы **не копируем** их код, XML/тексты интерфейса, списки путей/фильтров, иконки или переводы (`_kudu_review/` не используется). Все списки шумовых папок (`Temp`, `Microsoft\Windows`, `Microsoft\EdgeUpdate`) сформулированы нами самостоятельно исходя из изменчивости стандартных каталогов Windows.
- **Отличие архитектуры:** вместо перехвата файловых операций в ядре — два полных точечных снимка (`before`/`after`) по фиксированным корням + отслеживание дерева процессов установщика (Toolhelp `CreateToolhelp32Snapshot` через SafeHandle), без драйверов и без `OpenLibSys`.

## Принципиальные границы безопасности (инварианты модуля)

1. **Ничего не удаляется автоматически по завершении установки.** Снимок — инструмент видимости и доказательства.
2. **Реестр не чистится.** Разделы `Uninstall` сравниваются и показываются информационно; программное удаление ключей реестра отсутствует.
3. **Штатный деинсталлятор никогда не запускается через `UninstallString`.** `UninstallLaunchPlanner` принимает только имя ключа реестра:
   - строгий regex `^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$` → фиксированный `System32\msiexec.exe` с `ArgumentList = { "/x", "{GUID}" }` (без `/qn`, `/quiet`, `/norestart` — пользователь проходит интерактивный мастер);
   - любое другое имя ключа (включая попытки инъекции `"{guid}" /quiet & calc`) → фиксированный `System32\control.exe` с единственным аргументом `appwiz.cpl` (если `control.exe` отсутствует в System32 — `ms-settings:appsfeatures` константой).
4. **Службы и задачи не удаляются (`sc delete` отсутствует).** Только выборочное отключение через журналируемый брокер: службы — `SetServiceStartup` (`ServiceStartupPayload(name, "Manual")`, агент проверяет `IsProtected` и пишет `ChangeSet`), задачи — `SetStartupTask(name, false)` (агент проверяет `IsProtectedStartupTaskPath`).
5. **Удаление файлов только в Корзину Windows** (`Mode = "Recycle"`, без постоянного удаления и SecureWipe). Откат — через Корзину Windows.

## Решение

### 1. Модели и чистый diff (`src/Wc.Core/Applications/InstallSnapshotService.cs`, namespace `Wc.Core.Applications`)
- `SnapshotFileEntry(RootId, RelativePath, Size, LastWriteUtcTicks)` — только пути, размеры и время последней записи, без содержимого и без чтения хешей всех файлов. Ключ словаря — `RootId + "\n" + RelativePath` (разделитель `\n` исключает склейку соседних полей; сравнение `OrdinalIgnoreCase`).
- `InstallSnapshot` содержит **`Dirs` (`SnapshotDirInfo[]`) — явный набор существовавших каталогов** — наряду с `Files`, `UninstallEntries`, `Services`, `Tasks`, `FileCount`, `Truncated`.
- `InstallSnapshotDiff.ComputeDiff(before, after)` — чистая функция без обращения к диску:
  - `AddedFiles`, `RemovedFiles`, `ChangedFiles` (изменились размер или mtime);
  - `AddedDirs` = каталоги из `after.Dirs`, которых нет в `before.Dirs` (регистронезависимо);
  - `AddedRootFolders` — свёрнутые кандидаты: вложенные `AddedDirs` схлопываются до **самой верхней новой папки** (если предок `X\A` тоже новый, `X\A\Sub` отдельно не показывается), но `Bytes`/`FileCount`/`NewestFileUtc` считаются по **всем** файлам внутри этой папки, включая вложенные;
  - отдельные новые файлы, попавшие в **старую** существовавшую папку, НЕ попадают в `AddedRootFolders`, а выводятся только в `AddedFilesInExistingFolders` (read-only вкладка с объяснением);
  - `AddedUninstallEntries`/`RemovedUninstallEntries` (по `HiveView|KeyName`), `AddedServices` (по `Name`), `AddedTasks` (по полному пути задачи);
  - `IsIncompleteSnapshot = before.Truncated || after.Truncated` — при `true` вкладка очистки показывает предупреждение и перед очисткой требуется дополнительный диалог подтверждения с умолчанием «Нет».

### 2. Фиксированные корни и защищённый обход (`InstallSnapshotCapture`)
- Корни вычисляются **строго из `Environment.GetFolderPath`** (никакого ввода путей пользователем): `pf64` (`ProgramFiles`), `pf32` (`ProgramFilesX86`, если непустой и отличается от `pf64`), `roaming` (`ApplicationData`), `local` (`LocalApplicationData`), `common-start` (`CommonPrograms`), `common-desktop` (`CommonDesktopDirectory`).
- Для `roaming`/`local` (`Kind = "appdata-top"`) обходятся **только подпапки верхнего уровня** и их содержимое — отдельные файлы в самом корне `AppData` не собираются. Шум-фильтр на уровне относительных путей — наш собственный минимум: `Temp`, `Microsoft\Windows`, `Microsoft\EdgeUpdate` (папка `Microsoft` целиком НЕ исключается, потому что туда ставятся реальные приложения).
- Для ярлыков (`Kind = "shortcuts"`) в `Files` записываются только `.lnk` (размер/путь, содержимое не читается), а `Dirs` для этих корней в список папок-кандидатов не добавляется.
- Всюду `EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = ReparsePoint | RemoteContentAttributes }` + явная проверка атрибутов каждого элемента (облачные плейсхолдеры и symlink/junction не обходятся и не загружаются). Обход итеративный через `Stack<...>` (без переполнения стека), проверка `ct.ThrowIfCancellationRequested()`, глобальный лимит **`MaxEntriesPerSnapshot = 400_000`** (при достижении `Truncated = true` и останов).
- Реестр `Uninstall` читается через `RegistryKey.OpenBaseKey` в `using` для `HKLM Registry64`, `HKLM Registry32` (если ОС x64) и `HKCU Default`; ошибки `SecurityException`/`UnauthorizedAccessException`/`IOException` пропускают битую ветку. Службы/задачи — существующие read-only `ServiceInventoryService.Read()` и `ReadScheduledTasks()`. Стадии прогресса выводятся пользователю («Сканируем папки…» → «Читаем реестр установки…» → «Читаем службы и задачи…»).

### 3. Хранение снимков (`InstallSnapshotStore`)
- Папка `%LOCALAPPDATA%\OptiBox\InstallSnapshots` (или `dirOverride` в тестах) — через `SafeFileOps.WriteAllBytesNoFollow` с проверкой размера сериализованных данных **≤64 МБ** до записи; чтение через `SafeFileOps.OpenLocalRead` с проверкой `!IsReparsePoint` и лимитом 64 МБ.
- Черновик снимка «до» сразу сбрасывается на диск (`<id>.draft.json`) на случай закрытия UI до конца слежения. По завершении сохраняется `<id>.json` (`InstallTrackingSession` с обоими снимками) и компактный индекс `<id>.meta.json` (`SnapshotSessionSummary`), чтобы список сохранённых сессий открывался мгновенно без чтения многомегабайтных JSON. `TrackingId` принимается только в формате 32-hex GUID (path traversal `../` отклоняется `ArgumentException`).
- Ротация: не более **20** завершённых сессий. Удаляются только файлы, чьи имена точно соответствуют regex `^[0-9a-f]{32}\.json$` и соответствующие им `.meta.json` внутри нашей папки, после проверки `!IsReparsePoint` (посторонние файлы никогда не трогаются — проверено тестом). Ошибки ротации best-effort и не роняют основной результат.

### 4. Отслеживание установщика (`NativeProcess.SnapshotProcessTree`, `ProcessTreeMath`, `InstallTrackerRunner`)
- `NativeProcess` дополнен read-only снимком дерева через Toolhelp (`CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS)`, `Process32FirstW`/`Process32NextW`, `PROCESSENTRY32W` с `[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]`). Хэндл снимка владеется и закрывается через `SafeFileHandle` (`using`), никаких ручных `CloseHandle(int)` на forgetful-пути.
- Запуск установщика строго проверяется: абсолютный локальный путь (не UNC), существует, `!IsReparsePoint`, расширение `.exe` или `.msi`. Перед запуском показываются размер и Authenticode-статус через новый публичный `ProcessSampler.SignatureStatusForPath` (`WinVerifyTrust` — неизвестная подпись не выдаётся за `Microsoft`, тест проверяет это). Предупреждение о правах пользователя/UAC установщика показано явно.
- Без shell и без пользовательских «тихих аргументов»: `.exe` → `ProcessStartInfo(fullPath) { UseShellExecute = false, WorkingDirectory = dir }` без аргументов; `.msi` → фиксированный `System32\msiexec.exe` с `ArgumentList = { "/i", fullPath }`.
- Цикл слежения в `Task.Run` (шаг 2 с прерываемого `ct.WaitHandle.WaitOne(2s)`, общий предел 60 минут, кнопка «Завершить отслеживание сейчас» с подтверждением «Установщик ещё виден? Снимок после может быть неполным»):
  - `ProcessTreeMath.StepTrackedPids` — чистый шаг `trackedPids ∪ childrenOf(trackedPids)` с потолком `MaxTrackedProcesses = 5000` (защита от неограниченного роста и PID-reuse старых потомков); BFS `ComputeDescendantSet` устойчив к циклам `ParentPid` и цепочкам глубиной 100+ (без рекурсии);
  - известные `trackedPids` сохраняются в множестве, чтобы при смерти промежуточного лаунчера его ещё живые дети не терялись;
  - активность слежения определяется живым корнем (PID в снимке и `!HasExited`) **или** хотя бы одним живым отслеживаемым PID;
  - после исчезновения дерева — фиксированная **стабилизационная пауза 10 секунд** (сбрасывается, если дерево снова появилось). При ручной досрочной остановке снимок «после» строится сразу и помечается `StoppedEarly = true` в диалоге.

### 5. Просмотр diff (`InstallDiffDialog.cs`) и очистка остатков
- Четыре вкладки:
  1. **«Новые папки»** — чеклист только из `AddedRootFolders` этого сохранённого снимка (**нет поля ввода произвольного пути**), по умолчанию снят весь; кнопка возвращает `SelectedFoldersForClean` (индексное пересечение с исходным массивом кандидатов).
  2. **«Приложения и записи удаления»** — новые записи Uninstall + счётчик исчезнувших, кнопка штатного удаления через `UninstallLaunchPlanner` (с подтверждением, без `UninstallString`).
  3. **«Службы и задачи»** — новые службы и задачи чеклистом (по умолчанию сняты) и кнопка «Отключить выбранные через брокер (с откатом)» — один пакет `SetServiceStartup(Manual)` и `SetStartupTask(false)` с проверкой доменного `Ok` каждой позиции (`BrokerJobSucceeded`). Никакого удаления служб/задач.
  4. **«Изменения в общих папках (только просмотр)»** — счётчик и первые 500 путей новых файлов в старых папках, без кнопки удаления и с объяснением.
- Сессию снимка можно сохранить и **открыть повторно позже** (кнопка «Открыть сохранённую сессию снимка…» на карточке) — реальный сценарий «снимок → штатное удаление → возврат к остаткам через день».
- **Повторная проверка в момент клика очистки** (`CleanInstallLeftoversInteractiveAsync`):
  - путь входит в множество `AddedRootFolders` именно этого сохранённого снимка;
  - папка всё ещё существует как директория, сама и все предки не являются reparse, проходит `DeletionPathPolicy.IsAllowed(path, out reason)` (причина отказа пишется в журнал);
  - проверка новых данных пользователя: `LeftoverChangeGuard.HasUserDataChanges` (чистая функция) сравнивает mtime файлов с `trackingFinishedUtc + 2 мин` и наличие путей, отсутствовавших в `after` снимке. При обнаружении новых файлов/изменений папка **по умолчанию не отмечается** (все чекбоксы изначально сняты), а при попытке очистить такую папку показывается отдельный явный warning с умолчанием **«Нет»**.
- **Валидация и брокерный поток очистки:**
  - правила строятся `LeftoverChangeGuard.BuildLeftoverRules` с уникальными ID `user.clean.installleftover.<index>` (≤80 символов) и `MinAgeDays = 0` (свежесозданные файлы попадают в `Analyze` — проверено офлайн-тестом через `CleanEngine.Analyze` на временном файле).
  - **Уточнение к тексту плана (стыковка с фактическим `SanitizeRules`):** `UserCleanerImportService.SanitizeRules` исторически принимал только `Id` с `user.clean.` и шаблонные пути `${...}` с `MinAgeDays >= 1`, а агент всегда пропускает `CustomRules` через `SanitizeRules`. Поэтому в `SanitizeRule` добавлена **узкая явная ветка** префикса `user.clean.installleftover.`: ровно 1 путь, только литеральный абсолютный локальный путь (без `$`, `%`, `*`, `?`, UNC и сырых сегментов `.`/`..`), вне всего дерева `C:\Windows` (включая обычно разрешённый для очистки `Windows\Temp`!), не корень тома и обязательно проходящий `DeletionPathPolicy.IsAllowed`. Для этой ветки сохраняется `MinAgeDays = 0`, на выходе принудительно `DefaultSelected = false`. Общая ветка импорта `user.clean.*` не изменена (тест проверяет, что литеральный путь для неё по-прежнему отвергается).
  - Перед отправкой выполняется **локальная проверка `SanitizeRules` с условием `rejected.Length == 0`** — если хоть одно правило отклонено, брокер не вызывается и причины показываются.
  - Затем штатный elevated поток через `RunBroker` (один запуск UAC на каждый шаг `Analyze` и `Clean`, без постоянного повышения):
    1. `CleanAnalyze` с `CleanAnalyzePayload(RuleIds: ids, Exclusions: exclusions, CustomRules: rules)` — агент повторно прогоняет `SanitizeRules` (`SelectRules`), фильтрует по `RuleIds` и сохраняет `ScanSessionId`. Показывается существующий `CleanPreviewDialog(dto, allowConfirm: false)` и явное подтверждение точного количества/объёма с `ScanSessionId`.
    2. `CleanExecute` с `CleanExecutePayload(RuleIds: ids, Mode: "Recycle", ScanSessionId: plan.SessionId, Exclusions: exclusions, ExpectedItemCount: plan.ItemCount, CustomRules: rules)` — `Mode` строго `"Recycle"`, повторно передаются те же `CustomRules` и `RuleIds`, как требует `SelectRules` в `JobCleanExecute`.
    3. Проверка по фактическим полям `CleanExecuteResultDto`: `Failed == 0 && !TimedOut && AuditWriteFailures == 0 && AuditSkipped == 0 && Cancelled == 0` при `exec.Ok`. Выводится точное число перемещённого и `RecycledBytes` или честный отчёт о частичном результате.

## Безопасность и обратимость

- Новых `WcCapability` = **0** (45); флаг `EnableInstallSnapshot` по умолчанию `false` (в `Normalized()`, `ConfigProfileService.Diff` и списке рискованных флагов второго подтверждения импорта профиля). `DeleteRestorePoint` остаётся tombstone.
- Никаких ядерных драйверов, DLL или сторонних NuGet-пакетов. Никакого `File.WriteAllText` на постоянных файлах снимков (только `SafeFileOps`).

## Проверка и критерии приёмки

- `tests/Wc.Tests/InstallSnapshotTests.cs` — **16 тестовых кейсов** (минимум 16):
  - различение `AddedDirs` от новых файлов в старых папках, схлопывание вложенных `AddedDirs` до верхней новой папки с сохранением полного суммарного размера (`100+200+300=600` байт и 3 файла), регистр `App`/`app` не создаёт ложных diff;
  - флаг `Truncated` → `IsIncompleteSnapshot`, дельты `Uninstall`/`Services`/`Tasks`;
  - `ComputeDescendantSet` на цепочке 100 процессов и цикле `10↔11`, `StepTrackedPids` на умершем лаунчере (его живые дети сохраняются и продолжают приниматься) и потолке `maxTracked`;
  - структура `PROCESSENTRY32W` (`SizeConst = 260`, согласованный `Marshal.SizeOf`) и **живой read-only снимок Toolhelp** содержит `Environment.ProcessId`;
  - `SanitizeRules` принимает `user.clean.installleftover.*` с литеральным путём и `MinAgeDays = 0` и отклоняет `C:\Windows\System32`, `C:\Windows\Temp`, корень `C:\`, UNC, `..`, `${...}`, маски `*` — при этом старая ветка `user.clean.*` остаётся только шаблонной;
  - `CleanEngine.Analyze` на временной папке находит свежий файл по `MinAgeDays = 0` правилу (без `Clean`/удаления);
  - чистый `LeftoverChangeGuard.HasUserDataChanges` (mtime после `finished+2мин` и новые пути);
  - `UninstallLaunchPlanner` (строгий `{GUID}` → `msiexec /x` без quiet-флагов; инъекции `"{guid}" /quiet & calc` и прочие → `control.exe appwiz.cpl` без чужих подстрок; никакого `UninstallString`);
  - `InstallTrackerRunner` (отклонение относительного/UNC/`.bat`, `.exe` без аргументов и `.msi` через System32 `msiexec /i`), `ProcessSampler.SignatureStatusForPath` (неподписанный `.exe` не «Microsoft»);
  - `InstallSnapshotStore` (round-trip, лимит ≤20 ротации, посторонний `keep-me.meta.json` не удалён, `../` TrackingId → `ArgumentException`);
  - флаг `EnableInstallSnapshot` default false + `Diff`/`Merge`, STA-проверка `InstallDiffDialog` (0 выбрано по умолчанию, выбор только из кандидатов снимка), EN-пары.

- Полный офлайн-гейт перед локальным коммитом S7: Release `0/0`, каталоги `6 файлов / 210 записей / 0/0` (диск и embedded), статика `54/54`, `.trx` — **1095** всего (вне sandbox `1085`/`10`/`0`; в sandbox `1084` passed / `10` skip / `1` известный отказ `reg.exe`).
