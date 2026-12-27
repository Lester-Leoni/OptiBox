namespace Wc.Core.Localization;

/// <summary>English pairs for the feature-coverage expansion pack (F1–F17).</summary>
internal static class EnFeaturePack
{
    internal static readonly (string Ru, string En)[] Pairs =
    [
        // F1: Privacy change preview
        ("отключить", "disable"),
        ("включить", "enable"),
        ("удалить пакет AppX", "remove AppX package"),
        ("Нет запланированных операций.", "No planned operations."),
        ("выключить", "turn off"),

        // F2 & F3: Browser extensions & SQLite VACUUM
        ("Некорректный путь к базе данных.", "Invalid database path."),
        ("Браузер ({0}) запущен — сжатие пропущено.", "Browser ({0}) is running — compaction skipped."),
        ("Файл базы данных недоступен или является ссылкой.", "Database file is unavailable or is a link."),
        ("Размер файла базы данных вне допустимых границ.", "Database file size is out of allowed bounds."),
        ("Файл не является корректной базой SQLite.", "File is not a valid SQLite database."),
        ("Резервная копия является ссылкой — сжатие отменено.", "Backup file is a link — compaction cancelled."),
        ("SQLite VACUUM не удался ({0}) — восстановлена резервная копия.", "SQLite VACUUM failed ({0}) — backup restored."),
        ("База данных успешно сжата.", "Database compacted successfully."),

        // F5: Disk Insight categories
        ("Видео", "Video"),
        ("Архивы", "Archives"),
        ("Образы", "Disk images"),
        ("Установщики и ПО", "Installers & software"),
        ("Изображения", "Images"),
        ("Аудио", "Audio"),
        ("Документы", "Documents"),
        ("Логи и дампы", "Logs & dumps"),
        ("Код", "Code"),

        // F6: Broken shortcuts
        ("Целевой файл или папка не существует.", "Target file or folder does not exist."),

        // F7: WinGet bundles
        ("Файл бандла WinGet пуст.", "WinGet bundle file is empty."),
        ("Файл бандла WinGet превышает допустимый размер.", "WinGet bundle file exceeds allowed size."),
        ("Неверный формат бандла WinGet (ожидается раздел Sources).", "Invalid WinGet bundle format (expected Sources section)."),
        ("Найдено пакетов WinGet в бандле: {0}.", "WinGet packages found in bundle: {0}."),
        ("В бандле не найдено корректных идентификаторов WinGet.", "No valid WinGet identifiers found in bundle."),
        ("Файл бандла WinGet содержит некорректный JSON.", "WinGet bundle file contains invalid JSON."),
        ("Укажите полный путь к файлу .json.", "Specify a full path to a .json file."),
        ("Бандл WinGet сохранён: {0}", "WinGet bundle saved: {0}"),
        ("Файл бандла WinGet не найден.", "WinGet bundle file not found."),
        ("Рантаймы", "Runtimes"),

        // F8: Boot performance
        ("Журнал Diagnostics-Performance недоступен.", "Diagnostics-Performance log is unavailable."),
        ("Не удалось разобрать метрики загрузки Windows.", "Could not parse Windows boot metrics."),

        // F11: Process tuning (EcoQoS / Priority)
        ("Системный процесс защищён от изменения приоритета.", "System process is protected from priority changes."),
        ("Допустимы только приоритеты Normal, BelowNormal и Idle.", "Only Normal, BelowNormal and Idle priorities are allowed."),
        ("Приоритет процесса «{0}» установлен: {1}.", "Priority for process \"{0}\" set to: {1}."),
        ("Системный процесс защищён от изменения режима эффективности.", "System process is protected from Efficiency Mode changes."),
        ("Windows не применила режим эффективности (EcoQoS) к этому процессу.", "Windows did not apply Efficiency Mode (EcoQoS) to this process."),
        ("Режим эффективности (EcoQoS) включён для «{0}».", "Efficiency Mode (EcoQoS) enabled for \"{0}\"."),
        ("Режим эффективности (EcoQoS) выключен для «{0}».", "Efficiency Mode (EcoQoS) disabled for \"{0}\"."),

        // F12 & F17: Hardening & Firewall
        ("Провайдер Windows Firewall не вернул данные.", "Windows Firewall provider returned no data."),
        ("Не удалось разобрать ответ Windows Firewall.", "Could not parse Windows Firewall response."),

        // F15: OneDrive status
        ("OneDrive не обнаружен.", "OneDrive was not detected."),
        ("Обнаружены облачные файлы OneDrive — сначала перенесите важные данные или освободите локальные копии. Удаление выполняется через «Параметры → Приложения».",
            "OneDrive cloud files were detected — move important data or free local copies first. Removal is performed via Settings → Apps."),
        ("OneDrive установлен. Удаление доступно безопасно через «Параметры → Приложения» или WinGet.",
            "OneDrive is installed. You can safely remove it via Settings → Apps or WinGet."),

        // F16: autounattend.xml export
        ("Укажите полный локальный путь к файлу .xml.", "Specify a full local path to an .xml file."),
        ("Шаблон autounattend.xml сохранён: {0}", "autounattend.xml template saved: {0}"),

        // UI card (MainForm.FeaturePack.cs)
        ("Расширенные инструменты и диагностика", "Extended tools & diagnostics"),
        ("Инвентарь расширений браузеров, безопасное сжатие SQLite закрытых браузеров, анализ типов и больших файлов, битые ярлыки, время загрузки, расширения Проводника, статус OneDrive, защита сети, бандл WinGet и шаблон autounattend.xml.",
            "Browser extensions inventory, safe SQLite VACUUM for closed browsers, file-type & large-file disk analysis, broken shortcuts, boot time, Explorer shell extensions, OneDrive status, network hardening status, WinGet bundle export/import, and autounattend.xml template."),
        ("Расширения браузеров", "Browser extensions"),
        ("Сжать БД браузеров (VACUUM)", "Compact browser DBs (VACUUM)"),
        ("Типы и топ-100 файлов…", "File types & top-100…"),
        ("Битые ярлыки…", "Broken shortcuts…"),
        ("Время загрузки (Event 100)", "Boot time (Event 100)"),
        ("Расширения Проводника", "Shell extensions"),
        ("Защита сети и Firewall", "Network hardening & Firewall"),
        ("Статус OneDrive", "OneDrive status"),
        ("Экспорт бандла WinGet…", "Export WinGet bundle…"),
        ("Шаблон autounattend.xml…", "autounattend.xml template…"),
        ("Предпросмотр изменений…", "Preview changes…"),
        ("Прицел окна (3 с)…", "Pick window (3 s)…"),
        ("Определите окно: через 3 секунды наведите курсор на нужное окно и подождите.", "Pick a window: hover the target window within 3 seconds and wait."),
        ("Не найдено баз данных закрытых браузеров для сжатия.", "No closed browser databases found to compact."),
        ("Битые ярлыки не найдены.", "No broken shortcuts found."),
        ("Проверка битых ярлыков", "Broken shortcut review"),
        ("Отметьте ярлыки для перемещения в Корзину Windows (по умолчанию ничего не выбрано).", "Check shortcuts to move to the Windows Recycle Bin (nothing checked by default)."),
        ("Удалить выбранные ярлыки в Корзину", "Move selected shortcuts to Recycle Bin"),
        ("Битых ярлыков: {0}.", "Broken shortcuts: {0}."),
        ("Удалено ярлыков в корзину: {0}, не перемещено: {1}.", "Shortcuts moved to Recycle Bin: {0}, not moved: {1}."),
        ("Подсистема диагностики загрузки вернула: Boot={0} мс, MainPath={1} мс, PostBoot={2} мс.", "Boot diagnostics reported: Boot={0} ms, MainPath={1} ms, PostBoot={2} ms."),
        ("Обработчиков контекстного меню: {0}; элементов «Отправить»: {1}.", "Context menu handlers: {0}; SendTo items: {1}."),
        ("Нажмите «Да» для включения BypassNRO и отключения телеметрии в шаблоне autounattend.xml (или «Нет» для минимального шаблона локали).", "Click Yes to include BypassNRO and disable telemetry in autounattend.xml (or No for a minimal locale template)."),
        ("Найдено расширений браузеров: {0}.", "Browser extensions found: {0}."),
        ("БД браузеров: сжато {0} из {1}, сэкономлено {2}.", "Browser DBs: compacted {0} of {1}, saved {2}."),
        ("Выберите папку для анализа типов и топ-100 больших файлов", "Select a folder to analyze file types and top-100 largest files"),
        ("Окно под курсором: {0} (PID {1}), память {2}, подпись: {3}.", "Window under cursor: {0} (PID {1}), memory {2}, signature: {3}."),
        ("Не удалось определить окно под курсором.", "Could not identify the window under cursor."),
        ("Категории файлов (всего {0} файлов, {1}):", "File categories ({0} files total, {1}):"),
        ("Топ-10 самых больших файлов:", "Top 10 largest files:"),

        // Audit regression messages
        ("Примените твики отдельно через интерфейс OptiBox.", "Apply customization tweaks separately in OptiBox."),
        ("Типы и топ-10 файлов…", "File types and 10 largest files…"),
        ("Экспорт всего каталога WinGet…", "Export the entire WinGet catalog…"),
        ("Сжать перечисленные базы закрытых браузеров?", "Compact the listed databases of closed browsers?"),
        ("Выберите папку для анализа файлов", "Select a folder to analyze"),
        ("Отменить анализ", "Cancel analysis"),
        ("Анализ отменён.", "Analysis cancelled."),
        ("Достигнут лимит файлов. Сканирование неполное.", "File limit reached. The scan is incomplete."),
        ("Не удалось прочитать файлов или каталогов: {0}.", "Files or folders that could not be read: {0}."),
        ("История разных загрузок: общее время по событиям, мс.", "Boot history across sessions: total time per event, ms."),
        ("Да — локаль, параметры OOBE, BypassNRO, политики телеметрии и облачного содержимого. Нет — только локаль.", "Yes includes locale, OOBE settings, BypassNRO, telemetry and cloud content policies. No includes only locale."),
        ("Список обновлений неполный. Получено: {0}.", "Incomplete update list. Retrieved: {0}."),
        ("Всего: {0}.", "Total: {0}."),
        ("Доступных обновлений не найдено.", "No updates available."),
        ("Настройки сохранены. Твики применяются отдельно.", "Settings saved. Customization tweaks are applied separately."),
        ("Сжатие уже выполняется.", "Compaction is already running."),
        ("Браузер запущен.", "The browser is running."),
        (" Резервная копия сохранена: {0}", " Backup retained: {0}"),
        ("Превышен лимит размера журнала.", "The journal size limit was exceeded."),
        ("Запомненные правила очистки", "Remembered cleanup rules"),
        ("Исключённые обновления WinGet", "Excluded WinGet updates"),
        ("Полные пути в журнале", "Full paths in audit log"),
        ("Уведомления о дисках", "Disk notifications"),
        ("Уведомления об обновлениях", "Update notifications"),
        ("Виджет: скрывать в полноэкранном режиме", "Widget: hide in fullscreen"),
        ("Виджет: белый список fullscreen", "Widget: fullscreen allowlist"),
        ("Расписание применено, настройки сохранить не удалось. ", "Schedule applied, but settings could not be saved. "),
        ("Обнаружены облачные файлы. Перед удалением OneDrive проверьте синхронизацию и локальные копии.", "Cloud files detected. Check sync and local copies before removing OneDrive."),
        ("Проверка папок OneDrive неполная. Проверьте синхронизацию вручную.", "OneDrive folder checks were incomplete. Check sync manually."),
        ("В выборке нет признаков облачных файлов. Перед удалением проверьте синхронизацию.", "No cloud indicators in the sample. Check sync before removal."),
        ("Для расписания нужен CLI. Включите CLI или отключите расписание.", "Scheduling requires the CLI. Enable the CLI or disable scheduling."),
        ("Не удалось проверить состояние задачи. Повторите проверку.", "Could not verify the task state. Try again."),
        ("Планировщик не подтвердил удаление задачи.", "Task Scheduler did not confirm removal."),
        ("Очистка {0}: источник и режим неизвестны.", "Cleanup {0}: unknown source and mode."),
        ("Удалено безвозвратно: {0} ({1}).", "Permanently deleted: {0} ({1})."),
        ("В Корзину: {0} ({1}).", "Moved to Recycle Bin: {0} ({1})."),
        ("Сканирование неполное.", "Scan incomplete."),
        ("Перенос файлов требует доступной исходной папки и журнала.", "Moving files requires an accessible source folder and journal."),
        ("План переноса превышает лимит журнала. Перенесите файлы меньшими группами.", "The relocation plan exceeds the journal limit. Move files in smaller batches."),
        ("Нет плана переноса. Сверьте обе папки вручную.", "Relocation plan unavailable. Check both folders manually."),
    ];
}
