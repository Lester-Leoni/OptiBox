# ADR-0002. OptiBox Pulse — виджет нагрузки (W1)

- **Статус:** принято
- **Шаг плана:** W1
- **Идея (что и зачем):** постоянный виджет с заполнением ОЗУ/ЦП/диска, чтобы не открывать Диспетчер задач.
- **Источник идеи (проект/лицензия):** Rainmeter-скины, PC Manager/IObit (только идея).
- **Что НЕ копируем:** код, темы, иконки, тексты.
- **Изменения в нашем коде:** Status/SystemLoadSampler.cs (Win32: GlobalMemoryStatusEx, GetPerformanceInfo, GetSystemTimes; без WMI), src/Wc.App/SystemLoadWidget.cs (Mini/Compact/Expanded, 1 с, Ctrl+Alt+O), AppSettings.Widget, трей и настройки.
- **Безопасность и обратимость:** без привилегий; только чтение; без кнопок «ускорить RAM».
- **Критерии приёмки и тесты:** PlanV2Tests.W1_*; `build.ps1 -SkipPublish`.

- **Второй проход:** PDH-активность диска, скорость сети, история 60 с, скрытие в fullscreen, snap, настраиваемая горячая клавиша, клавиатурное управление, UI прозрачности/TopMost.
