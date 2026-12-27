# ADR-0021. План v3 S4: паспорт здоровья SSD/NVMe и локальная история износа/температур

- **Статус:** принято
- **Дата:** 2026-12-27
- **Шаг плана:** S4 (`IMPLEMENTATION_PLAN_V3.md`, раздел 6)
- **Базовый коммит:** `ffde950` (Plan v3 S3)

## Контекст

До S4 здоровье накопителей в OptiBox ограничивалось булевым флагом `MSStorageDriver_FailurePredictStatus` и одним датчиком `MSAcpi_ThermalZoneTemperature` (часто отсутствует или показывает температуру матплаты). Владелец не видел процент износа NAND, температуру самого SSD, наработку в часах и динамику во времени.

## Источники идей и лицензионная чистота (clean-room)

- **Источник идеи отслеживания здоровья и истории износа/температур во времени:** официальный проект CrystalDiskInfo (`https://github.com/hiyohiyo/CrystalDiskInfo`, MIT) и общая практика мониторинга SMART.
- **Ключевое лицензионное и техническое отличие:** мы **не используем** код, таблицы SMART-атрибутов, строки, ресурсы, иконки или библиотеки CrystalDiskInfo (и не используем их MIT-код внутри проекта под нашей лицензией без копирования). Вместо чтения сырых SMART-структур через прямой доступ к дискам реализована интеграция **только со штатным Windows Storage PowerShell API** (`Get-PhysicalDisk | Get-StorageReliabilityCounter`) через уже проверенный в проекте `PowerShellProbe.RunJson`.
- **Внешние DLL и драйверы = 0:** никаких `OpenLibSys`/`WinRing0`/`.sys` драйверов — это исключает DLL-hijack поверхность и антивирусные блокировки.
- Скрипт PowerShell написан с нуля: фиксированный текст без подстановки пользовательского ввода, ошибка каждого диска перехватывается отдельно (`try/catch` внутри `foreach`), чтобы отказ USB-корпуса не обнулял данные внутреннего NVMe.

## Решение

### 1. Сервис и чистый парсер (`src/Wc.Core/Systems/StorageHealthService.cs`)
- `StorageHealthRow` содержит все требуемые поля накопителя (`PhysicalDiskName`, `FriendlyName`, `MediaType`, `HealthStatus`, `OperationalStatus`, `SizeBytes`, `SerialNumber`, `DeviceId`) и nullable счётчики (`WearPercent`, `TemperatureCelsius`, `TemperatureMaxCelsius`, `PowerOnHours`, `ReadErrorsUncorrected`, `WriteErrorsUncorrected`) плюс `UnavailableNote`.
- PowerShell возвращает обёртку `{ Disks = @($rows); Error = ... }` через `ConvertTo-Json -InputObject … -Depth 4`. Внутри массива объектов — флаг `HasReliabilityCounter` и поля счётчиков (либо `$null` при ошибке) + `Error`.
- `ParseStorageHealthJson` (детерминированная, без сети/диска):
  - поддерживает корень-массив, одиночный объект-накопитель, объект-обёртку `Disks` с массивом или одиночным объектом; пустые `Disks` → пустой список;
  - ловит `JsonException`/`InvalidOperationException`/`FormatException` как на уровне документа, так и по отдельной строке накопителя (`TryAddRow`), чтобы битый JSON одной строки не обнулял остальные диски (все циклы и `if` оформлены фигурными скобками — устранён риск «висящего `else`», пойманного тестом);
  - поддерживает как плоские поля счётчиков, так и вложенный объект `rc` (для потребителей с вложенным форматом);
  - числа читает из JSON Number или строки в `CultureInfo.InvariantCulture` с отсечением `NaN`/`Infinity` (`double.IsFinite`);
  - санити-фильтры: `WearPercent` только в `[0..100]` (`0` — валидный 0% износа, `<0`/`>100` → `null`, а не clamp), температура строго в `(0..120]` °C, наработка и счётчики ошибок `>= 0`, иначе `null`;
  - при отсутствии reliability counter все поля счётчиков `null` и заполняется понятный `UnavailableNote`, но `HealthStatus` и `SizeBytes` из `Get-PhysicalDisk` сохраняются.

### 2. Чистая оценка порогов (`StorageHealthSummary`)
- Константы: `WearWarnPercent = 80`, `WearCriticalPercent = 95`, `TempWarnCelsius = 70`.
- `Evaluate(rows, smartPredictFailure)`:
  - `smartPredictFailure == true` или `HealthStatus == Unhealthy` → `Critical` с явным баннером «срочно сделайте резервную копию данных» (перекрывает любые остальные статусы);
  - износ `80..<95` → `Warning`, износ `>= 95` → `Critical`;
  - температура `>= 70` °C → мягкий `Warning` («проверьте охлаждение», никогда не красная тревога катастрофы от одной температуры);
  - `HealthStatus == Warning` → минимум `Warning`.
- `FormatMediaType` приводит значения `SSD`/`4` → `SSD`, `HDD`/`3` → `HDD`, пустое → `н/д`.

### 3. История (`src/Wc.Core/Systems/StorageHealthHistoryStore.cs`)
- Путь по умолчанию: `Path.Combine(WcPaths.LogDir(), "storage-health-history.jsonl")`. Путь и размер файла для ротации переопределяются в конструкторе экземпляра (тесты не делят глобальное статическое состояние).
- `StorageHealthHistoryPoint(Utc, DiskKey, Wear, TempC)`:
  - `DiskKey` — `SN:<SerialNumber>` для валидного ненулевого серийника (не `0000…`), иначе `NAME:<PhysicalDiskName>|SIZE:<SizeBytes>` — устойчив к смене индекса устройства;
  - запись только через `SafeFileOps.AppendLineRotated` (проверки reparse/предков/hardlink + ротация по умолчанию `1 МБ` с `keepRotated: 2`);
  - анти-спам: **не чаще одной точки на `DiskKey` за 20 часов** — хвост файла (до 512 КБ) читается через `SafeFileOps.OpenLocalRead` после проверки `!IsReparsePoint`, повторные точки моложе 20 ч пропускаются; время подаётся параметром `utcNow`;
  - `Read(diskKey, maxPoints = 60)` читает хвост (после `Seek` отбрасывается первая потенциально обрезанная строка), парсит каждую строку в отдельном `try/catch JsonException`, возвращает последние `maxPoints` в хронологическом порядке (старые → новые), переживая битую последнюю строку.

### 4. UI (`src/Wc.App/MainForm.StorageHealth.cs` + одна строка в `BuildSystemCenterPage`)
- Карточка «Паспорт накопителей (SSD/NVMe)» сразу после карточки диска в «Центре Windows».
- Статус общего уровня (`норма` / `предупреждение` / `критический`) + исходный `SMART PredictFailure` и его текст из `HardwareHealthService` (не потерян).
- `ListView` (`UiTheme.StyleListViewHeader`, `UiTheme.ApplyDarkScrollbars`): Модель, Тип, Здоровье, Износ ресурса, Температура, Макс. температура, Наработка, Размер — честное `н/д` при `null`.
- Встроенный двухбуферный тренд `Panel` (76 px): рисует износ и температуру по шкале 0–100 с явной подписью шкалы и честной надписью «История накапливается…», когда точек меньше 2. Кисти/перья в `using`, `g.Clear` до `AntiAlias`, общие шрифты `UiTheme` не диспозятся.
- Кнопки: «Обновить» (single-flight `_storageHealthBusy`, весь PowerShell и IO истории в `Task.Run`, `try/catch` на обработчике) и «Открыть настройки резервного копирования» (`OpenSysUri("ms-settings:backup")` — фиксированная константа). Первое открытие карточки запускает фоновое чтение один раз; запись истории всё равно ограничена 20 ч. Таймеров в карточке нет — ничего не течёт при закрытии.

## Безопасность и обратимость

- Новых `WcCapability` = **0** (45), UI `asInvoker`, никаких повышений прав: чтение идёт в процессе пользователя через `PowerShellProbe` (System32 `powershell.exe`, `-EncodedCommand` фиксированного скрипта).
- Никакой записи в реестр/ОС/накопители — только локальный JSONL-файл истории в профиле через `SafeFileOps`. Постоянные файлы через сырые `File.WriteAllText` не пишутся.

## Проверка и критерии приёмки

- `tests/Wc.Tests/StorageHealthServiceTests.cs` — **33 тестовых кейса** (минимум 14 по плану): массив из 2 дисков, одиночный объект, массив корня, одиночный `Disks` объект, пустой/`null`/битый JSON, `rc == null` (поля `null` + note, Health/Size сохранены), границы `Wear` (-5/0/100/12.5/140), `Temperature` (-40/0/38.5/120/999), строковые числа invariant и отклонение `"NaN"`/`"Infinity"`, отрицательные часы/ошибки, пороги `Evaluate` (79.9/80/94.9/95 и 69.9/70), перекрытие `PredictFailure == true` как `Critical`, ключ `DiskKey` и нулевые серийники, анти-спам 20 ч (2 ч отказ, 25 ч принято, независимость других ключей), ротация малого файла с ограничением размера и переживание битых строк, EN-пары.
- Офлайн-гейт перед локальным коммитом S4:
  - Release-сборка — `0` ошибок, `0` предупреждений; каталоги `6 file(s), 210 entries, errors 0, warnings 0` (диск и embedded); статика `54/54`;
  - полный `.trx` — **1041** всего: в sandbox **1030** пройдено, **10** пропущено (точный список `$expectedLiveSkips`), ровно **1** отказ `Execute_TargetedBackup_CapturesAffectedKey` из-за блокировки `reg.exe`. Вне sandbox ожидается **1031** пройдено / **10** пропущено / **0** провалено.
