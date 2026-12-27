namespace Wc.Core.Elevation;

public static class BrokerOperationSets
{
    public const string OsRepairSfc = "SfcScan";
    public const string OsRepairDismScan = "DismScanHealth";
    public const string OsRepairDismRestore = "DismRestoreHealth";
    public const string OsRepairChkdsk = "ChkdskScan";
    public const string OsRepairWu = "WuRepair";

    public static readonly string[] OsRepairOps =
        [OsRepairSfc, OsRepairDismScan, OsRepairDismRestore, OsRepairChkdsk, OsRepairWu];

    public static readonly string[] DriverMaintenanceOps = ["export", "delete", "restore"];
}

public sealed record PayloadFieldContract(string Name, string Type, bool Required, string? ConstraintDescription);

public sealed record CapabilityContract(string Name, string Category, string? RequiredFeatureFlag,
    string RiskSummary, bool RequiresExplicitConfirmation, bool SupportsWhatIfPreview,
    PayloadFieldContract[] Fields, string PayloadExample = "{}", bool RequiresElevation = true);

/// <summary>Plan v3 S8: self-describing catalog of all 45 WcCapability entries. Category is
/// derived from WcCapabilityPolicy.Categories (single source of truth — never drifts), while
/// fields and JSON examples mirror the exact BrokerJobs DTOs and AgentHost handler checks.</summary>
public static class CapabilityContractCatalog
{
    private static readonly PayloadFieldContract[] Empty = [];

    private static PayloadFieldContract F(string name, string type, bool required, string? constraint = null) =>
        new(name, type, required, constraint);

    public static IReadOnlyList<CapabilityContract> GetAll()
    {
        var rows = new List<CapabilityContract>();
        void Add(WcCapability cap, string? flag, string risk, bool confirm, bool whatIf,
            PayloadFieldContract[] fields, string example)
        {
            rows.Add(new CapabilityContract(cap.ToString(), WcCapabilityPolicy.Categories[cap].ToString(),
                flag, risk, confirm, whatIf, fields, example));
        }

        Add(WcCapability.PlanCatalogEntry, null, "Чтение плана правила каталога без применения изменений.", false, true, [F("EntryId", "string", true, "id из каталога")], "{\"EntryId\":\"privacy.telemetry.example\"}");
        Add(WcCapability.ApplyCatalogEntry, null, "Изменение реестра/служб/задач/AppX по записи каталога; журналируется и требует бэкапа.", true, false, [F("EntryId", "string", true, "id из каталога")], "{\"EntryId\":\"<catalog-entry-id>\"}");
        Add(WcCapability.RevertLastSession, null, "Откат последней сессии журнала с конфликт-проверкой живого состояния.", true, false, Empty, "{}");
        Add(WcCapability.RevertSession, null, "Откат одной явно выбранной сессии журнала; строгая проверка HMAC.", true, false, [F("SessionId", "Guid", true, "GUID сессии журнала")], "{\"SessionId\":\"<guid>\"}");
        Add(WcCapability.CleanAnalyze, null, "Только чтение: сканирование правил очистки, агент сохраняет план сканирования.", false, true, [F("RuleIds", "string[]", false, "пусто/отсутствует = все правила каталога"), F("Exclusions", "string[]", false, "пути-исключения пользователя"), F("CustomRules", "CleanRule[]", false, "проходят повторную SanitizeRules в агенте")], "{\"RuleIds\":[\"clean.user.temp\"],\"Exclusions\":[]}");
        Add(WcCapability.CleanExecute, null, "Удаление по результату CleanAnalyze; строго требует Mode (Recycle по умолчанию, Permanent — через точку восстановления).", true, true, [F("RuleIds", "string[]", true, "ID правил из CleanAnalyze"), F("Mode", "string", true, "Recycle | Permanent"), F("ScanSessionId", "Guid", false, "GUID из CleanAnalyzeResultDto.SessionId"), F("ExpectedItemCount", "int", false, "число элементов из Analyze")], "{\"RuleIds\":[\"clean.user.temp\"],\"Mode\":\"Recycle\",\"ScanSessionId\":\"<guid>\",\"ExpectedItemCount\":10}");
        Add(WcCapability.ListBloatware, null, "Только чтение: список предустановленных AppX по каталогу с защищённым белым списком.", false, true, Empty, "{}");
        Add(WcCapability.RemoveBloatware, null, "Удаление выбранных AppX-пакетов; серверный белый список защищённых пакетов не обходится.", true, false, [F("EntryIds", "string[]", true, "ID записей каталога приложений"), F("Packages", "string[]", true, "имена пакетов из проверенного списка"), F("AllUsers", "bool", false, "только проверенные Store-подписи")], "{\"EntryIds\":[\"<entry-id>\"],\"Packages\":[\"<package-family>\"],\"AllUsers\":false}");
        Add(WcCapability.CreateRestorePoint, null, "Создание точки восстановления системы (защитная операция).", false, false, Empty, "{}");
        Add(WcCapability.EmptyRecycleBin, null, "Безвозвратная очистка Корзины Windows без восстановления файлов.", true, false, Empty, "{}");
        Add(WcCapability.FlushDns, null, "Сброс системного кэша DNS через ipconfig /flushdns; проверка доменного Ok.", false, false, Empty, "{}");
        Add(WcCapability.SetStartupEntry, null, "Переключение записи автозапуска в StartupApproved с журналом и перепроверкой.", true, false, [F("ApprovedPath", "string", true, "ветка Run/StartupApproved"), F("ValueName", "string", true, "имя значения из инвентаря"), F("Enable", "bool", true, "true = включить")], "{\"ApprovedPath\":\"HKCU\\\\SOFTWARE\\\\Microsoft\\\\Windows\\\\CurrentVersion\\\\Run\",\"ValueName\":\"<name>\",\"Enable\":true}");
        Add(WcCapability.ApplyCatalogBatch, null, "Пакетное применение нескольких записей каталога: одна точка восстановления, одна сессия журнала.", true, false, [F("EntryIds", "string[]", true, "ID записей каталога")], "{\"EntryIds\":[\"<id1>\",\"<id2>\"]}");
        Add(WcCapability.RestorePoints, null, "Только чтение: список точек восстановления (удаление точек отключено навсегда).", false, true, Empty, "{}");
        Add(WcCapability.DeleteRestorePoint, null, "ПОСТОЯННО ОТКЛЮЧЕННЫЙ TOMBSTONE: агент всегда возвращает Ok=false, слот никогда не переиспользуется.", false, false, [F("SequenceNumber", "int", true, "игнорируется tombstone-обработчиком")], "{\"SequenceNumber\":0}");
        Add(WcCapability.JournalIntegrity, null, "Только чтение: проверка доверия ключа журнала; опционально проверяет HMAC конкретных сессий (≤64 GUID).", false, true, [F("SessionIds", "string[]?", false, "null или пусто = старый режим; до 64 GUID строк")], "{\"SessionIds\":[]}");
        Add(WcCapability.RepairJournal, null, "Переносит недоверенный ключ/индекс/сессии в карантин и создаёт новую эпоху (старые сессии перестают быть доверенными).", true, false, Empty, "{}");
        Add(WcCapability.ComponentCleanup, null, "Очистка хранилища компонентов WinSxS через DISM /StartComponentCleanup (долгая операция).", true, false, Empty, "{}");
        Add(WcCapability.InstallDriverUpdates, null, "Установка драйверов только из Windows Update; GUID и ревизии разрешаются заново агентом.", true, false, [F("(корневой массив)", "DriverSelection[]", true, "элементы {Id (Guid), Revision (int)}")], "[{\"Id\":\"<guid>\",\"Revision\":1}]");
        Add(WcCapability.EnableDefenderRealtime, null, "Включает защиту в реальном времени Microsoft Defender (Tamper Protection не меняется).", false, false, Empty, "{}");
        Add(WcCapability.DisableDefenderRealtime, null, "Временно отключает защиту в реальном времени Defender (Windows может отказать или вернуть её обратно).", true, false, Empty, "{}");
        Add(WcCapability.SetDns, null, "Применяет DNS-пресет к сетевому адаптеру (журнал + откат).", true, false, [F("InterfaceId", "string", true, "GUID/ID адаптера из инвентаря DNS"), F("PresetId", "string", true, "id пресета из DnsService.Presets")], "{\"InterfaceId\":\"<adapter-guid>\",\"PresetId\":\"cloudflare\"}");
        Add(WcCapability.EditHosts, null, "Журналируемое изменение/восстановление файла hosts (атомарная запись и SHA-256 конфликт-контроль).", true, false, [F("Action", "string", true, "enum: " + string.Join("|", Enum.GetNames(typeof(Wc.Core.Network.HostsActionKind)))), F("Ip", "string", false, "IPv4/IPv6 для Add"), F("Hostname", "string", false, "доменное имя для Add"), F("LineNumber", "int", false, "строка для RemoveLine")], "{\"Action\":\"RestoreDefault\"}");
        Add(WcCapability.SetStartupTask, null, "Включает/выключает не-Microsoft задачу Планировщика (журнал + откат; системные задачи защищены).", true, false, [F("TaskPath", "string", true, "полный путь \\Папка\\Имя без \\Microsoft\\"), F("Enable", "bool", true, "true/false")], "{\"TaskPath\":\"\\\\Vendor\\\\TaskName\",\"Enable\":false}");
        Add(WcCapability.ApplyCustomizations, null, "Применяет закрытый набор переключателей персонализации (журнал + откат).", true, false, [F("Items", "CustomizeItemPayload[]", true, "объекты {Id, Enable}")], "{\"Items\":[{\"Id\":\"<tweak-id>\",\"Enable\":true}]}");
        Add(WcCapability.WslUpdate, null, "Запуск фиксированного wsl.exe --update без пользовательских аргументов.", true, false, Empty, "{}");
        Add(WcCapability.ForceEjectDrive, null, "Извлечение съёмного тома: защита тома ОС и номера физического диска, размонтирование всех томов до eject.", true, false, [F("DriveLetter", "string", true, "буква тома вида E:"), F("Expected", "ForceEjectExpectedIdentity?", false, "проверка физического диска и томов")], "{\"DriveLetter\":\"E:\"}");
        Add(WcCapability.ExportDrivers, null, "Экспорт сторонних драйверов через pnputil в папку вне Windows с HMAC-манифестом бэкапа.", true, false, [F("Op", "string", false, "export (ветка выбирается по capability ExportDrivers)"), F("Target", "string", true, "абсолютная папка вне Windows")], "{\"Op\":\"export\",\"Target\":\"C:\\\\DriverBackup\"}");
        Add(WcCapability.DeleteDriverPackage, null, "Удаление OEM INF-пакета драйвера только после проверки манифеста бэкапа и точки восстановления.", true, false, [F("Op", "string", false, "delete"), F("InfName", "string", true, "строго oemNN.inf"), F("Target", "string", true, "проверенная папка бэкапа с манифестом")], "{\"Op\":\"delete\",\"InfName\":\"oem0.inf\",\"Target\":\"C:\\\\DriverBackup\"}");
        Add(WcCapability.RunOsRepair, null, "Ремонт ОС через закрытый список SFC/DISM/CHKDSK или WuRepair (долгие операции до 20 мин, журнал/логи).", true, false, [F("Op", "string", true, "enum: " + string.Join("|", BrokerOperationSets.OsRepairOps))], "{\"Op\":\"SfcScan\"}");
        Add(WcCapability.SetPowerPlan, null, "Переключает активный план питания на существующий GUID из powercfg /list (журнал + откат).", true, false, [F("Guid", "string", true, "GUID существующей схемы питания")], "{\"Guid\":\"<guid>\"}");
        Add(WcCapability.SetServiceStartup, null, "Меняет тип запуска незащищённой живой службы (журнал + откат; агент проверяет ServiceManager.IsProtected).", true, false, [F("Name", "string", true, "системное имя службы (не display name)"), F("Startup", "string", true, "Automatic | Manual | Disabled (не Boot/System)")], "{\"Name\":\"<service-name>\",\"Startup\":\"Manual\"}");
        Add(WcCapability.InstallWindowsUpdates, null, "Устанавливает явно выбранные обновления Windows через изолированный OsUpdateWorker; повторное разрешение ID+ревизии.", true, false, [F("Selected", "UpdateSelectionDto[]", true, "объекты {UpdateId, RevisionNumber} из поиска WU")], "{\"Selected\":[{\"UpdateId\":\"<update-guid>\",\"RevisionNumber\":1}]}");
        Add(WcCapability.ConfigureWindowsUpdate, null, "Настройка активных часов или паузы Windows Update через UX Settings (журнал + откат).", true, false, [F("Mode", "string", true, "enum: ActiveHours|Pause"), F("StartHour", "int", false, "0..23 для ActiveHours"), F("EndHour", "int", false, "0..23, ≠ StartHour"), F("Days", "int", false, "0..35 для Pause")], "{\"Mode\":\"Pause\",\"Days\":7}");
        Add(WcCapability.SecureWipe, null, "Необратимое многопроходное затирание выбранных файлов/свободного места (pinned handle, аудит; на SSD не гарантирует стирание ячеек).", true, false, [F("Paths", "string[]", false, "файлы для затирания (лимит MaxFiles)"), F("Passes", "int", false, "1..7"), F("FreeSpaceRoot", "string?", false, "буква/корень диска для затирания свободного места"), F("MaxBytes", "long", false, "лимит свободного места 64 МБ..16 ГБ")], "{\"Paths\":[\"C:\\\\test\\\\file.bin\"],\"Passes\":1}");
        Add(WcCapability.RestoreDriverPackage, null, "Восстановление драйверов только из проверенного HMAC-манифестом бэкапа с точкой восстановления.", true, false, [F("Op", "string", false, "restore"), F("Target", "string", true, "папка бэкапа, подписанная манифестом OptiBox")], "{\"Op\":\"restore\",\"Target\":\"C:\\\\DriverBackup\"}");
        Add(WcCapability.ManageOptionalFeatures, null, "Включает/отключает компоненты Windows строго из закрытого allowlist через DISM (журнал/откат через ОС).", true, false, [F("Feature", "string", true, "имя компонента из закрытого allowlist"), F("Enable", "bool", true, "true = включить")], "{\"Feature\":\"<feature-name>\",\"Enable\":true}");
        Add(WcCapability.ApplyContextMenu, null, "Добавляет/убирает пункт контекстного меню Проводника в HKCU (журнал + откат).", true, false, [F("VerbId", "string", true, "ID известного пункта меню из сервиса"), F("Enable", "bool", true, "true/false")], "{\"VerbId\":\"<verb-id>\",\"Enable\":true}");
        Add(WcCapability.SetUserPath, null, "Устанавливает список записей пользовательского PATH в HKCU (журнал + откат).", true, false, [F("Entries", "string[]", true, "полные пути папок")], "{\"Entries\":[\"C:\\\\Tools\"]}");
        Add(WcCapability.SetDoh, null, "Настройка DNS-over-HTTPS пресета на Windows 11 (журнал + откат); Clear удаляет только шаблоны OptiBox, не чужие серверы.", true, false, [F("PresetId", "string", false, "cloudflare | google | quad9"), F("Clear", "bool", false, "true = очистить шаблоны OptiBox")], "{\"PresetId\":\"cloudflare\",\"Clear\":false}");
        Add(WcCapability.ResetNetwork, null, "Сброс Winsock/IP через netsh (требуется перезагрузка); доменный Ok=false при частичном сбое.", true, false, [F("AdapterName", "string?", false, "необязательное имя адаптера для DHCP renew")], "{\"AdapterName\":null}");
        Add(WcCapability.ReadOptionalFeatures, null, "Только чтение: состояние компонентов Windows из закрытого allowlist через DISM/агента.", false, true, Empty, "{}");
        Add(WcCapability.RunSysprep, "EnableSysprep", "ТОЛЬКО ОДНОРАЗОВАЯ VM: sysprep /audit /reboot (проверка SystemInformation в агенте и флаг EnableSysprep).", true, false, Empty, "{}");
        Add(WcCapability.RelocateUserFolder, null, "Перенос известной папки пользователя в новую целевую папку (журнал + откат, опциональный перенос файлов).", true, false, [F("FolderId", "string", true, "ID известной папки из инвентаря"), F("Target", "string", true, "абсолютная локальная папка без reparse"), F("MoveFiles", "bool", false, "переносить файлы (занятые остаются)")], "{\"FolderId\":\"Desktop\",\"Target\":\"D:\\\\Desktop\",\"MoveFiles\":true}");
        Add(WcCapability.SetDesktopWallpaper, null, "Устанавливает обои рабочего стола из проверенного изображения (журнал + откат).", true, false, [F("Path", "string", true, "абсолютный путь к файлу изображения")], "{\"Path\":\"C:\\\\Pictures\\\\wallpaper.jpg\"}");

        return rows;
    }
}
