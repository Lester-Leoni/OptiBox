# ADR-0019. План v3 S2: честная композиция ОЗУ, Commit Charge, потребители памяти и гистерезис-уведомления

- **Статус:** принято
- **Дата:** 2026-12-27
- **Шаг плана:** S2 (`IMPLEMENTATION_PLAN_V3.md`, раздел 4)
- **Базовый коммит:** `66c5b4c` (Plan v3 S1)

## Контекст

После S1 виджет OptiBox Pulse имел исправленную геометрию, `WS_EX_NOACTIVATE`, DPI и фоновый single-flight топ-5. Для S2 требовалось показать реальную структуру занятой/доступной памяти и давление виртуальной памяти (Commit Charge), дать переход к потребителям частной памяти и уведомления о длительно высокой нагрузке, не обманывая пользователя «тремя независимыми кусками RAM» и не убивая процессы с несохранёнными данными.

## Источники идей и лицензионная чистота (clean-room)

- **Пороги предупреждений и гистерезис (sustain + re-arm + cooldown)** — стандартный индустриальный паттерн систем мониторинга и настраиваемых кривых/тревог (идея пороговых профилей и гистерезиса FanControl — официальный hub `Rem0o/FanControl.Releases`, только принцип настраиваемой задержки/гистерезиса, без кода).
- **Свёрнутый ring/donut с компактной сводкой и area-графиком нагрузки** — общие приёмы дашбордов и утилит мониторинга (Windows Task Manager, CrystalDiskInfo — MIT, только идея читаемых графиков).
- **Мягкое закрытие окна как единственный способ завершения** — документированный Win32/WinForms контракт `Process.CloseMainWindow()` и `WaitForExit(timeout)` (Microsoft Learn).
- **Что НЕ копируем:** никакого кода, текстов, цветовых схем, правил, XML/списков путей или переводов сторонних проектов (`_kudu_review/` не использовался). Все классы, модель композиции, трекер порогов и разметка написаны самостоятельно.

## Решение

### 1. Честная двухсегментная ОЗУ и Commit (`src/Wc.Core/Status/RamDisplayModel.cs`)
- `TotalRamBytes = ullTotalPhys`, `AvailableRamBytes = ullAvailPhys` (включает свободные и standby/cached страницы), `UsedRamBytes = Total - Available`.
- `RamDisplayModel.RamComposition` возвращает ровно два процента `UsedPct + FreePct == 100` (при `total == 0` — `HasData = false`, оба `0`; `used` зажимается в `total`, NaN/отрицательные значения отсекаются `ClampPercent`).
- `CachedBytes` (`SystemCache` из `GetPerformanceInfo`) **не** рисуется третьим сегментом: кэш пересекается с доступной памятью. Объяснение выводится только текстом в `ToolTip` («В доступной памяти Windows учитывает кэш и standby — система освобождает его сама») и в RU/EN паре.
- `CommitPercent` возвращает `double?` (`null` при `CommitLimitBytes == 0` → серая пустая полоса и «н/д», а не выдуманный 0%).
- Единые пороги цвета: RAM `<85` норма, `85–90` предупреждение, `>90` опасно; Commit `<80` норма, `80–90` предупреждение, `>90` опасно.

### 2. Настройки и профили (`WidgetSettings`, `ConfigProfileService`, `WidgetDisplayPresets`)
- Новые поля `RamStyle` (`bar`/`donut`), `ShowCommitBar` (по умолчанию `true`), `HistoryWindowSeconds` (`60`/`600`), `NotifyHighMemory` (по умолчанию `false` — opt-in), `HighRamNotifyPercent` (80–95, по умолч. 90), `HighCommitNotifyPercent` (80–98, по умолч. 92), `HideFullscreenWhitelist` (до 32 имён процессов 1–64 символа `[A-Za-z0-9_.-]` без путей/пробелов, необязательный `.exe`, регистронезависимое дедуплицирование).
- Нормализация централизована в `WidgetSettings.Normalized()`. `ConfigProfileService.Merge` явно применяет `p.Widget.Normalized()`, `Diff` включает все новые поля и сам список whitelist (а не только количество, чтобы замена одного имени другим была видна в предпросмотре).
- Пресеты отображения реализованы как пресеты настроек поверх базовых 3 режимов (`mini`/`compact`/`expanded`), без четвёртого layout-режима: «Баланс» (сохраняет вид), «Память и commit» (`compact` + `donut` + commit), «Полный контроль» (`expanded` + `bar` + история 10 мин).

### 3. Визуализация и история (`SystemLoadWidget`, `WidgetLayout`)
- `WidgetLayout` получил опциональный параметр `ramStyle` и прямоугольники `RamDonutRect`/`RamSummaryRect` (включены в `NonEmptyRects()`). В Mini `donut` рисуется компактным кольцом 44×44 слева и сводкой справа; в Compact/Expanded — кольцом 96×96 по центру и строкой сводки под ним.
- Полоса ОЗУ (`bar`) — двухсегментная: заливка `Used` в цвете порога + трек `UiTheme.Button` (остаток) + рамка `SubtleBorder`.
- Два `Queue<double>` заменены одним `Queue<LoadHistoryPoint>` (`RamPct`, `CommitPct`, `CpuPct`, `TimestampUtc`) с жёстким лимитом **600 точек** (1 Гц = 10 минут). Окно отображения берёт последние 60 или 600 точек.
- `DrawHistory` рисует area chart через `GraphicsPath` в `using` (`CloseFigure`, полупрозрачная заливка `Color.FromArgb(40, …)` + линия `1.5f`), шкалу строго 0–100%, пунктирную линию 85% и правую метку `пик N%`. При `<2` точек рисуется дорожка/точка и честный текст «собираем историю…».
- Все кисти/перья/`GraphicsPath` в `using`, общие шрифты `UiTheme` не диспозятся, `g.Clear` до `AntiAlias`, `_toolTip.Dispose()` в `Dispose`.

### 4. Потребители памяти и мягкое закрытие без Kill
- `ProcessService.List(int max = 300, ProcessSortOrder sort = ProcessSortOrder.WorkingSet)` — обратно совместимый параметр `ProcessSortOrder.PrivateBytes`; топ-5 виджета и drill-down сортируются по частной памяти и честно подписаны «Топ процессов по частной памяти».
- Новое немодальное окно `src/Wc.App/RamConsumersDialog.cs` (по клику ≤4 px смещения на полосе/кольце ОЗУ в Compact/Expanded или по пункту меню «Кто съедает память…»):
  - сводка занято/доступно/commit, `ListView` (процесс, частная память, рабочий набор, ЦП, PID), топ-50;
  - фоновый single-flight опрос раз в 2 с только при `Visible` и инвалидация по `seq`/`VisibleChanged`/`Dispose`;
  - кнопки `WcActionButton` через `UiTheme.StyleAction`: «Обновить», «Мягко закрыть выбранный…», «Открыть Диспетчер задач» (`Path.Combine(Environment.SystemDirectory, "taskmgr.exe")`, `UseShellExecute = false`), «Закрыть» (`Escape` тоже закрывает).
- `ProcessService.CloseGracefully` работает через внутренний интерфейс `IGracefulProcess`, в котором **вообще нет метода `Kill`** — конструктивная невозможность принудительного завершения. Метод проверяет PID (не себя), защищённое имя (`IsProtectedName`), совпадение живого имени и `StartTimeUtc` (±1 с), затем только `CloseMainWindow()` и `WaitForExit(timeout)`. Если окна нет или процесс жив после таймаута — возвращает `Ok=false` с явным пояснением, что принудительное завершение не выполнялось. Тесты используют делегатный шов `CloseGracefullyCore` без запуска реальных процессов.
- Диалог потребителей закрывается и диспозится в `OnFormClosed` и `Dispose` виджета (не остаётся сиротой с таймером).

### 5. Гистерезис-уведомления и белый список полноэкранных
- `ThresholdAlertTracker` (чистая state-машина в `Wc.Core.Status`, без WinForms): непрерывное превышение `>= 10 с`, re-arm только когда оба показателя ниже `min(ramThreshold, commitThreshold) - 10`, `cooldown = 10 мин` между уведомлениями, полный сброс при `enabled == false`, перезапуск окна накапливания при обратном скачке часов.
- Событие виджета `HighMemoryAlert` передаётся в `MainForm`, который на UI-потоке через `OnUi` в `try/catch` вызывает `_tray.ShowBalloonTip(..., ToolTipIcon.Warning)` с реальными процентами. Никакого автоматического завершения программ.
- В `IsFullscreenAppActive()` после проверки геометрии окна и shell-классов получается PID через `GetWindowThreadProcessId`, имя образа проверяется по `HideFullscreenWhitelist` (объект `Process` диспозится в `finally`, при ошибке доступа fullscreen-защита сохраняется).

## Безопасность и обратимость

- Новых `WcCapability` = **0** (остаётся **45**, `DeleteRestorePoint` — tombstone); UI остаётся `asInvoker`.
- `CloseGracefully` не поднимает прав, не обходит защищённый список и не вызывает `Kill`; завершение фонового процесса без окна отказывается честно.
- Ничего не публикуется в `app/` и `dist/`; живые OS-изменения и live-тесты не запускаются на хосте.

## Проверка и критерии приёмки

- Новый файл `tests/Wc.Tests/PulseMemoryAndAlertTests.cs` (+48 тестовых кейсов с учётом `[Theory]`/`InlineData`):
  - композиция ОЗУ суммируется в 100% (включая `available > total`, `used > total`, `ulong.MaxValue`, `total = 0`), `ClampPercent` на `NaN`/∞;
  - точные границы порогов RAM (84.9/85/90/90.1) и Commit (79.9/80/90/90.1), `commitLimit = 0 → null`;
  - нормализация `WidgetSettings`, JSON round-trip, `ConfigProfile` diff различает whitelist равного размера и применяет `Normalized()`;
  - гистерезис: 5 с молчит, 10 с сигналит, cooldown 10 мин, полоса 82% не сбрасывает armed, падение ниже 80% вооружает снова, `enabled=false` сбрасывает, скачок часов назад перезапускает таймер, commit-only триггер;
  - макеты `bar`/`donut` всех режимов на DPI 1.0/1.5/2.0 (с commit и без) без пересечений и переполнений;
  - рендер в `Bitmap` с `NaN` входом, пустой/1-точечной/600-точечной историей и лимитом 600 точек;
  - сортировка `List(..., PrivateBytes)`, guards `CloseGracefullyCore` на делегатах (инвариант отсутствия `Kill` и `killCalled`), топ-50 диалога и EN-пары.
- Полный офлайн-гейт на момент завершения S2:
  - сборка Release всех 4 проектов — `0` ошибок, `0` предупреждений;
  - каталог-гейт на диске и embedded — `6 file(s), 210 entries, errors 0, warnings 0`;
  - `tests/ReleaseSafety.Static.ps1` — `54/54` проверки;
  - полный `.trx` — **991** всего: в sandbox **980** пройдено, **10** пропущено (точное совпадение со списком `$expectedLiveSkips`), ровно **1** ожидаемый отказ `Wc.Tests.ApplyEngineTests.Execute_TargetedBackup_CapturesAffectedKey` из-за системной блокировки `reg.exe` в песочнице. В обычной среде ожидается **981** пройдено / **10** пропущено / **0** провалено (подтверждается на VM в S11).
