# ADR-0020. План v3 S3: явный выбор дубликатов и безопасная зачистка Store-остатков в Корзину

- **Статус:** принято
- **Дата:** 2026-12-27
- **Шаг плана:** S3 (`IMPLEMENTATION_PLAN_V3.md`, раздел 5)
- **Базовый коммит:** `4dc84f8` (Plan v3 S2)

## Контекст

В карточке «Диск и очистка» (`MainForm.SystemCenter.cs`) кнопка «Удалить дубликаты в корзину…» делала скрытый выбор кандидатов `g.Paths.Skip(1)` и просила только одно общее подтверждение: пользователь не видел, какая копия остаётся и какая удаляется. Карточка Store-остатков только перечисляла папки в `%LOCALAPPDATA%\Packages` и отправляла пользователя вручную искать кнопку «Очистить выбранную папку…» (которая к тому же сканирует файлы только старше 1 дня, `MinAgeDays = 1`). Для Store-остатков есть риск гонки: пока окно открыто, пакет могли переустановить.

## Источники идей и лицензионная чистота (clean-room)

- **Двухпанельный просмотр «группа → выбор остающегося файла» с текстовыми маркерами `ОСТАВИТЬ →` / `В Корзину`** — общепринятый UX-паттерн проверки дубликатов (CrystalIdea Uninstall Tool / Duplicate Cleaner / WinMerge; только идея явного выбора keep-файла, никакого кода, вёрстки, иконок, списков путей или текстов сторонних проектов).
- **Корзина Windows как единый способ удаления и возврата для этих сценариев** — штатный механизм `SHFileOperation`/`IFileOperation` (`WindowsRecycler` в проекте); осознанно **не** выдаётся за сессию DPAPI-журнала `RevertJournal` (пользователь явно читает, что откат выполняется через Корзину Windows).
- **Что НЕ копируем:** код и правила `_kudu_review/` не использовались; никаких сторонних DLL или драйверов.

## Решение

### 1. Чистый планировщик выбора (`DuplicateSelectionPlanner` в `DiskAndCleanupServices.cs`)
- `DuplicateKeepStrategy { ShortestPath, NewestModified, PreferredDirectory, FirstEnumerated }`.
- `Build(groups, strategy, preferredDirectory)` возвращает `DuplicateGroupChoice(GroupId, Candidates, KeepPath, SelectedByDefault = false, PreferredDirectoryFallback = false)`:
  - кандидаты нормализуются по регистронезависимому множеству и сохраняются в исходном порядке;
  - `KeepPath` всегда входит в `Candidates` (пустые списки безопасно пропускаются);
  - `SelectedByDefault` — **всегда `false`**;
  - `Extras` — все кандидаты, кроме `KeepPath` (по сравнению OrdinalIgnoreCase); в `Extras` никогда не попадает остающийся файл;
  - `NewestModified` использует `File.GetLastWriteTimeUtc` с безопасным fallback на `DateTime.MinValue` при недоступном файле (не падает на исчезнувших файлах) и детерминированным tie-break по длине пути;
  - `PreferredDirectory` проверяется как существующая абсолютная локальная папка без `..`/`.` сегментов, не UNC и не reparse (`SafeFileOps.IsReparsePoint`); сравнение идёт по каноническому префиксу с разделителем (чтобы `C:\foo` не совпадал с `C:\foobar`). Если подходящих кандидатов нет или папка невалидна — fallback на `ShortestPath` с `PreferredDirectoryFallback = true` (видно в UI).
- Поиск скрытого `Paths.Skip(1)` в удалении убран из `MainForm.SystemCenter.cs`. Другие карточки дубликатов проверены: `StorageAnalysisDialog` и карточка «Поиск дубликатов файлов (только чтение)» в `MainForm.Tools.cs` являются read-only и ничего не удаляют — их назначение сохранено.

### 2. `DuplicateReviewDialog` (`src/Wc.App/DuplicateReviewDialog.cs`)
- Слева `CheckedListBox` групп (`CheckOnClick = true`, **все чекбоксы сняты**). Текст строк статичный (`размер · число копий · потенциальный объём`), чтобы изменение элементов никогда не сбрасывало визуальные чекбоксы WinForms.
- Справа `ListBox` файлов текущей группы с явными текстовыми маркерами `ОСТАВИТЬ →` и `В Корзину` (цвет не является единственным индикатором). Выбор строки меняет `KeepPath` группы. Под списком динамическая подпись статуса («группа отмечена…» / «группа пропущена») и полного пути остающегося файла.
- Сверху панель стратегий: `WcComboBox` 4 стратегий, путь папки + `FolderBrowserDialog` («Обзор…»), кнопки «Применить правило к выбранным группам» (к отмеченным галочкой) и «Применить ко всем группам». Обе меняют **только `KeepPath`**, никогда не отмечая группы; если правило папки не сработало, выводится предупреждение с числом групп-fallback.
- Снизу живой пересчёт `Выбрано групп: X из Y; файлов будет перемещено в Корзину: N; объём: Z` и предупреждение про Корзину Windows. Primary-кнопка «Переместить выбранное в Корзину» активна только при `N > 0`; `AcceptButton` намеренно **не** назначен на удаление, чтобы `Enter` при выборе строки не запускал удаление. `CancelButton = Отмена`.
- `SelectedPathsToRecycle` возвращает только не-keep файлы из отмеченных групп (`Distinct` OrdinalIgnoreCase). Само удаление выполняет вызывающий код.

### 3. Подключение дубликатов (`MainForm.SystemCenter.cs`)
- После фонового `DuplicateFinder.Find` на UI-потоке открывается `DuplicateReviewDialog`.
- При `Cancel` или 0 выбранных файлов пишется в лог «Отменено пользователем / ничего не выбрано — дубликаты не перемещались» и `DuplicateCleaner.Recycle` не вызывается.
- При подтверждении `SelectedPathsToRecycle` передаётся в существующий `DuplicateCleaner.Recycle` в `Task.Run` (внутри него `DeletionPathPolicy.IsAllowedFile`, `SafeDeleter.CaptureIdentity` и `WindowsRecycler.Recycle`). Лог содержит и «перемещено в Корзину M из K (байты)», и разбор неудач: `Unsafe`, `Failed`, `NotFound` и прочие.

### 4. Store-остатки: защита пути, защита от переустановки и `PathChecklistDialog`
- `LeftoverService` дополнен методами:
  - `IsDirectChildOfPackages(folderPath, packagesRoot, out reason)` — **чистая** структурная проверка без обращения к диску: отклоняет пустые/относительные пути, UNC (`\\`), сегменты `.`/`..` в сыром пути до нормализации, любые глубины ≠1 (`Path.GetDirectoryName(canonicalFolder)` обязан равняться `canonicalPackagesRoot` OrdinalIgnoreCase — родительская `Packages`, соседняя папка и вложенная `AC\LocalState` отклоняются), некорректное имя листа (`..`, разделители, `:`) и нарушение `DeletionPathPolicy.IsAllowed`.
  - `TryVerifyStillOrphaned` — живая проверка перед очисткой: `Directory.Exists` (не файл), `SafeFileOps.IsReparsePoint` папки **и** самой `Packages` (fail-closed), свежий список `FamilyName` из `PackageManager.FindPackagesForUser("")`. Если чтение пакетов упало (`null`) — **fail-closed отказ**, а не очистка вслепую. Внутренний шов принимает делегаты `directoryExists`, `isReparsePoint` и `liveFamilyNames` (тесты не создают junction и не вызывают реальные пакеты).
  - `FilterStillOrphaned` — делает **одну** свежую выборку `PackageManager` и фильтрует список выбранных пользователем путей (папки, переустановленные пока открыт диалог, исключаются с записью причины в лог).
  - `BuildLeftoverRules` — синтетические `CleanRule` с уникальными `Id` (`user.leftover.appx.0` … `user.leftover.appx.N`) и `MinAgeDays = 0` (чтобы очищались и свежие файлы, в отличие от `CustomFolderCleanService` с `MinAgeDays = 1`).
- **Важный факт из кода:** `UserCleanerImportService.SanitizeRules` принимает только `Id` с префиксом `user.clean.`, пути с шаблоном `${...}` и `MinAgeDays >= 1` — то есть остаточные правила с литеральными путями `user.leftover.*` валидатор импорта отклоняет. Поэтому, как и разрешено в плане S3, используется **прямой внутрипроцессный `CleanEngine.Analyze/Clean` без broker-сериализации и без `SanitizeRules`**: `Analyze` проверяет `DeletionPathPolicy.IsAllowed` каждого корня, повторяет проверку принадлежности файла корню правила в `CleanCore` и перепроверяет reparse/identity через `SafeDeleter` перед `DeleteBatchRecycled`. В `Analyze` и `Clean` передаются `Exclusions` из `_settings.Exclusions` и строго `DeleteMode.Recycle` (без UAC и без повышения прав для `%LOCALAPPDATA%` текущего пользователя).
- Универсальный **`PathChecklistDialog` + чистая `PathSelectionModel`** (`src/Wc.Core/Systems/PathSelectionModel.cs`, переиспользуется в S7):
  - строки: заголовок, размер, число файлов; полный путь, причина и статус политики — в панели деталей;
  - по умолчанию выбрано **0**; модель отклоняет переключение невалидных индексов и путей, не прошедших политику (`DeletionPathPolicy.IsAllowed` по умолчанию);
  - кнопка «Выбрать все подходящие…» всегда сначала спрашивает явное подтверждение с числом выбираемых строк и выбирает только прошедшие политику;
  - primary-кнопка активна только при `SelectedCount > 0`. Модель гарантирует, что `SelectedPaths` не содержит путей вне `DeletionPathPolicy`.
- Повторная проверка `FilterStillOrphaned` выполняется **после** нажатия пользователем кнопки OK в `PathChecklistDialog` и перед построением правил/`CleanEngine.Analyze`.
- Поведение `CleanEngine` честно отражено в UI и тексте: перемещаются **файлы внутри** отмеченной папки в Корзину Windows; пустые оболочки папок могут остаться (OptiBox не удаляет каталоги в обход `SafeDeleter`).
- Оценка результата использует фактические свойства `CleanReceipt`: `Items` с `Outcome == CleanOutcome.DeletedRecycled`, `AuditWriteFailures`, `AuditSkippedCount` (свойств `Failed`/`TimedOut`/`AuditSkipped` на классе нет — число ошибок считается по `Outcome == Failed`, число оставшихся по `requested - moved`). Успех фиксируется только при `failed == 0 && !scan.Cancelled && AuditWriteFailures == 0 && AuditSkippedCount == 0 && notMoved == 0`; иначе выводится честное «Перемещено в Корзину M из N; часть папок осталась…» с счётчиками.

## Безопасность и обратимость

- Новых `WcCapability` = **0** (остаётся **45**, `DeleteRestorePoint` — tombstone). UAC не запрашивается, elevated-брокер не вызывается.
- Удаление только в Корзину Windows (`DeleteMode.Recycle` / `DuplicateCleaner.Recycle`). Постоянное удаление и удаление точек восстановления не добавлены.
- Ни один файл не перемещается без отмеченной пользователем галочкой группы/строки и явно показанного остающегося пути. Восстановление — через Корзину Windows (пользователь предупреждён, что это не `RevertJournal`).

## Проверка и критерии приёмки

- Новый набор `tests/Wc.Tests/DuplicateAndLeftoverSelectionTests.cs` — **17 тестовых кейсов** (минимум по плану — 12):
  - все 4 стратегии планировщика, группы на 2 и 10 файлов, пустой/null список, `KeepPath` в `Candidates` и отсутствие в `Extras`, детерминизм tie-break, невалидный/отсутствующий путь `PreferredDirectory` и fallback-флаг, неудаляющийся файл в `NewestModified`;
  - `IsDirectChildOfPackages` на глубине 1, глубине 2, самой `Packages`, родителе, `..`, UNC, другом диске и чужом предке;
  - делегатные швы `TryVerifyStillOrphaned` (reparse папки и `Packages`, файл вместо каталога, переустановленный `FamilyName` case-insensitive, недоступный список пакетов `null` → fail-closed) и `FilterStillOrphaned`;
  - уникальность `user.leftover.appx.N`, `MinAgeDays = 0`, `DeletionPathPolicy.IsAllowed`, подтверждение отказа `SanitizeRules` (обоснование прямого `CleanEngine`), реальный read-only `CleanEngine.Analyze` на временной папке с новым файлом (находит файл сразу);
  - `PathSelectionModel` (0 по умолчанию, индексы, `SelectAll` только по eligible, пути `C:\` и UNC исключены), отказ `DuplicateCleaner.Recycle` для корня тома/UNC как `Unsafe` без вызова shell;
  - STA-тесты `DuplicateReviewDialog` и `PathChecklistDialog` (ничего не предвыбрано, кнопка неактивна при 0, стратегия не меняет галочки, политика запрещает отметку `C:\`) и EN-переводы.
- Офлайн-гейт перед локальным коммитом S3:
  - Release-сборка 4 проектов — `0` ошибок, `0` предупреждений; `packages.lock.json` не менялись;
  - каталоги (диск и embedded) — `6 file(s), 210 entries, errors 0, warnings 0`;
  - `tests/ReleaseSafety.Static.ps1` — `54/54`;
  - полный `.trx` — **1008** всего: в sandbox **997** пройдено, **10** пропущено (точное совпадение со списком `$expectedLiveSkips`), ровно **1** отказ `Wc.Tests.ApplyEngineTests.Execute_TargetedBackup_CapturesAffectedKey` из-за блокировки `reg.exe` песочницей. Вне sandbox ожидается **998** пройдено / **10** пропущено / **0** провалено.
