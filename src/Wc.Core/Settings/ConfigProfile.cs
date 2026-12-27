using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wc.Core.Platform;

namespace Wc.Core.Settings;

/// <summary>W4: portable configuration profile (schema=1). Contains only preferences that are
/// safe to move between machines: no secrets, no session ids, no machine timestamps, no paths
/// outside the user's own exclusion list. Unknown JSON fields are rejected.</summary>
public sealed class ConfigProfileDocument
{
    public int Schema { get; set; } = 1;
    public string App { get; set; } = "OptiBox";
    public DateTime ExportedUtc { get; set; }
    public ConfigProfileSettings Settings { get; set; } = new();
}

public sealed class ConfigProfileSettings
{
    public string[] Exclusions { get; set; } = [];
    public string[] RememberedCleanRules { get; set; } = [];
    public string[] ExcludedPackageUpdates { get; set; } = [];
    public bool PermanentDeleteByDefault { get; set; }
    public bool MinimizeToTray { get; set; }
    public int ReminderDays { get; set; }
    public string Language { get; set; } = "ru";
    public bool DarkTheme { get; set; }
    public bool AdvancedMode { get; set; }
    public bool IncludeFullPathsInAudit { get; set; }
    public bool BackgroundChecksEnabled { get; set; }
    public int BackgroundCheckIntervalHours { get; set; } = 24;
    public int LowDiskWarningPercent { get; set; } = 10;
    public bool ScheduledMaintenanceEnabled { get; set; }
    public int ScheduledMaintenanceHour { get; set; } = 12;
    public int ScheduledMaintenanceDays { get; set; } = 1;
    public string ScheduledMaintenancePreset { get; set; } = "safe";
    public bool NotifyLowDisk { get; set; } = true;
    public bool NotifyUpdates { get; set; } = true;
    public FeatureFlagsSettings FeatureFlags { get; set; } = new();
    public WidgetSettings Widget { get; set; } = new();
    /// <summary>W4: ids of customization tweaks that were enabled at export time. Import offers
    /// to apply them through the normal (journaled, UAC) customization path.</summary>
    public string[] EnabledTweaks { get; set; } = [];
}

public sealed record ConfigProfilePreview(bool Ok, string Error, string FilePath,
    ConfigProfileDocument? Document, string[] Changes)
{
    public AppSettings? Proposed { get; init; }
    public string[] PendingTweaks { get; init; } = [];
}

/// <summary>W4: export / preview / apply of <see cref="ConfigProfileDocument"/>. Import is never
/// applied automatically: the caller shows the diff first and applies only after confirmation.</summary>
public static class ConfigProfileService
{
    public const int MaxProfileBytes = 128 * 1024;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly JsonSerializerOptions StrictReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>W4: applicable tweaks that are currently ON (read-only registry probe).</summary>
    public static string[] ProbeEnabledTweaks()
    {
        try
        {
            return Customize.CustomizeService.ProbeAll()
                .Where(x => x.Applicable && x.Enabled)
                .Select(x => x.Id)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    public static ConfigProfileDocument FromSettings(AppSettings settings, string[]? enabledTweaks = null)
    {
        var s = settings.Normalized();
        return new ConfigProfileDocument
        {
            Schema = 1,
            App = "OptiBox",
            ExportedUtc = DateTime.UtcNow,
            Settings = new ConfigProfileSettings
            {
                Exclusions = s.Exclusions,
                RememberedCleanRules = s.RememberedCleanRules,
                ExcludedPackageUpdates = s.ExcludedPackageUpdates,
                PermanentDeleteByDefault = s.PermanentDeleteByDefault,
                MinimizeToTray = s.MinimizeToTray,
                ReminderDays = s.ReminderDays,
                Language = s.Language,
                DarkTheme = s.DarkTheme,
                AdvancedMode = s.AdvancedMode,
                IncludeFullPathsInAudit = s.IncludeFullPathsInAudit,
                BackgroundChecksEnabled = s.BackgroundChecksEnabled,
                BackgroundCheckIntervalHours = s.BackgroundCheckIntervalHours,
                LowDiskWarningPercent = s.LowDiskWarningPercent,
                ScheduledMaintenanceEnabled = s.ScheduledMaintenanceEnabled,
                ScheduledMaintenanceHour = s.ScheduledMaintenanceHour,
                ScheduledMaintenanceDays = s.ScheduledMaintenanceDays,
                ScheduledMaintenancePreset = s.ScheduledMaintenancePreset,
                NotifyLowDisk = s.NotifyLowDisk,
                NotifyUpdates = s.NotifyUpdates,
                FeatureFlags = s.FeatureFlags.Normalized(),
                Widget = s.Widget.Normalized(),
                EnabledTweaks = (enabledTweaks ?? []).Where(id => Customize.CustomizeService.Find(id) is not null)
                    .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            },
        };
    }

    public static (bool Ok, string Detail) Export(AppSettings settings, string path, string[]? enabledTweaks = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return (false, Loc.Tr("Укажите полный путь для файла профиля."));
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return (false, Loc.Tr("Файл профиля должен иметь расширение .json."));
        try
        {
            var doc = FromSettings(settings, enabledTweaks ?? ProbeEnabledTweaks());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, WriteOptions);
            if (bytes.Length > MaxProfileBytes)
                return (false, Loc.Tr($"Файл профиля больше {MaxProfileBytes / 1024} КБ."));
            SafeFileOps.WriteAllBytesNoFollow(path, bytes);
            return (true, Loc.Tr($"Профиль настроек сохранён: {path}"));
        }
        catch (Exception ex)
        {
            return (false, Loc.Tr($"Не удалось сохранить профиль: {ex.Message}"));
        }
    }

    // A partial v1 profile inherits omitted preferences, including nested widget/feature flags.
    private static Dictionary<string, object> Overlay(JsonElement baseline, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new JsonException();
        var result = baseline.EnumerateObject().ToDictionary(x => x.Name, x => (object)x.Value, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in patch.EnumerateObject())
        {
            if (!seen.Add(prop.Name) || prop.Value.ValueKind == JsonValueKind.Null
                || !result.TryGetValue(prop.Name, out var previous)) throw new JsonException(prop.Name);
            var existing = (JsonElement)previous;
            result[prop.Name] = existing.ValueKind == JsonValueKind.Object
                ? Overlay(existing, prop.Value) : prop.Value;
        }
        return result;
    }

    internal static ConfigProfileDocument ParseProfile(string text, AppSettings current, string[] tweaks)
    {
        using var input = JsonDocument.Parse(text);
        var root = input.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        var names = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains("schema") || !names.Contains("app") || !names.Contains("settings"))
            throw new JsonException("schema, app, settings");
        var settings = root.EnumerateObject().First(p => p.Name.Equals("settings", StringComparison.OrdinalIgnoreCase)).Value;
        if (settings.ValueKind != JsonValueKind.Object || !settings.EnumerateObject().Any()) throw new JsonException("settings");
        using var defaults = JsonDocument.Parse(JsonSerializer.Serialize(FromSettings(current, tweaks), WriteOptions));
        var merged = Overlay(defaults.RootElement, root);
        return JsonSerializer.Deserialize<ConfigProfileDocument>(JsonSerializer.Serialize(merged), StrictReadOptions)
            ?? throw new JsonException();
    }

    public static ConfigProfilePreview PreviewImport(string path, AppSettings current)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return new ConfigProfilePreview(false, Loc.Tr("Укажите полный путь к файлу профиля."), path ?? "", null, []);
        try
        {
            if (!File.Exists(path)) return new ConfigProfilePreview(false, Loc.Tr("Файл профиля не найден."), path, null, []);
            var info = new FileInfo(path);
            if (info.Length > MaxProfileBytes)
                return new ConfigProfilePreview(false, Loc.Tr($"Файл профиля больше {MaxProfileBytes / 1024} КБ."), path, null, []);
            if (SafeFileOps.IsReparsePoint(path))
                return new ConfigProfilePreview(false, Loc.Tr("Файл профиля является ссылкой — отклонено."), path, null, []);
            var text = SafeFileOps.ReadAllTextNoFollowLimited(path, MaxProfileBytes, Encoding.UTF8);
            var currentTweaks = ProbeEnabledTweaks();
            ConfigProfileDocument? doc;
            try
            {
                doc = ParseProfile(text, current, currentTweaks);
            }
            catch (JsonException ex)
            {
                return new ConfigProfilePreview(false, Loc.Tr($"Файл профиля повреждён или содержит неизвестные поля: {ex.Message}"), path, null, []);
            }
            if (doc is null) return new ConfigProfilePreview(false, Loc.Tr("Файл профиля пуст."), path, null, []);
            if (doc.Schema != 1)
                return new ConfigProfilePreview(false, Loc.Tr($"Неподдерживаемая версия профиля: {doc.Schema}."), path, null, []);
            if (!string.Equals(doc.App, "OptiBox", StringComparison.Ordinal))
                return new ConfigProfilePreview(false, Loc.Tr("Файл не является профилем OptiBox."), path, null, []);
            if (doc.Settings is null)
                return new ConfigProfilePreview(false, Loc.Tr("В профиле нет раздела настроек."), path, null, []);
            if (doc.Settings.ScheduledMaintenanceEnabled && !doc.Settings.FeatureFlags.EnableCli)
                return new(false, Systems.ScheduledMaintenanceService.CliRequired, path, null, []);
            var merged = Merge(doc, current);
            var diff = Diff(current, merged).ToList();
            string[] pending = [];
            var profileTweaks = (doc.Settings.EnabledTweaks ?? [])
                .Where(id => Customize.CustomizeService.Find(id) is not null)
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (!currentTweaks.SequenceEqual(profileTweaks, StringComparer.Ordinal))
            {
                var toEnable = profileTweaks.Except(currentTweaks, StringComparer.Ordinal).ToArray();
                var toDisable = currentTweaks.Except(profileTweaks, StringComparer.Ordinal).ToArray();
                pending = toEnable.Concat(toDisable).ToArray();
                diff.Add($"Твики персонализации — включить: {(toEnable.Length > 0 ? string.Join(", ", toEnable) : "—")}; выключить: {(toDisable.Length > 0 ? string.Join(", ", toDisable) : "—")}");
            }
            return new ConfigProfilePreview(true, "", path, doc, diff.ToArray()) { Proposed = merged, PendingTweaks = pending };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ConfigProfilePreview(false, Loc.Tr($"Не удалось прочитать профиль: {ex.Message}"), path, null, []);
        }
    }

    /// <summary>Builds the new settings from the current ones plus the profile: machine/session
    /// state (timestamps, privacy session) stays untouched, the rest is normalized.</summary>
    public static AppSettings Merge(ConfigProfileDocument doc, AppSettings current)
    {
        var p = doc.Settings;
        var merged = new AppSettings
        {
            Exclusions = p.Exclusions,
            RememberedCleanRules = p.RememberedCleanRules,
            ExcludedPackageUpdates = p.ExcludedPackageUpdates,
            PermanentDeleteByDefault = p.PermanentDeleteByDefault,
            MinimizeToTray = p.MinimizeToTray,
            ReminderDays = p.ReminderDays,
            Language = p.Language,
            DarkTheme = p.DarkTheme,
            AdvancedMode = p.AdvancedMode,
            IncludeFullPathsInAudit = p.IncludeFullPathsInAudit,
            BackgroundChecksEnabled = p.BackgroundChecksEnabled,
            BackgroundCheckIntervalHours = p.BackgroundCheckIntervalHours,
            LowDiskWarningPercent = p.LowDiskWarningPercent,
            ScheduledMaintenanceEnabled = p.ScheduledMaintenanceEnabled,
            ScheduledMaintenanceHour = p.ScheduledMaintenanceHour,
            ScheduledMaintenanceDays = p.ScheduledMaintenanceDays,
            ScheduledMaintenancePreset = p.ScheduledMaintenancePreset,
            LastNotifiedMaintenanceUtc = current.LastNotifiedMaintenanceUtc,
            NotifyLowDisk = p.NotifyLowDisk,
            NotifyUpdates = p.NotifyUpdates,
            FeatureFlags = p.FeatureFlags,
            Widget = (p.Widget ?? new WidgetSettings()).Normalized(),
            StartWithWindows = current.StartWithWindows,
            PrivacyProfileSession = current.PrivacyProfileSession,
            InstalledUtc = current.InstalledUtc,
            LastMaintenanceUtc = current.LastMaintenanceUtc,
            LastBackgroundCheckUtc = current.LastBackgroundCheckUtc,
            CacheAlertThresholdMb = current.CacheAlertThresholdMb,
            LastCacheAlertUtc = current.LastCacheAlertUtc,
        };
        return merged.Normalized();
    }

    public static string[] Diff(AppSettings before, AppSettings after)
    {
        var a = before.Normalized();
        var b = after.Normalized();
        var changes = new List<string>();
        void Add(string name, object? x, object? y)
        {
            if (!Equals(x, y)) changes.Add($"{name}: {Show(x)} → {Show(y)}");
        }
        Add("Язык", a.Language, b.Language);
        Add("Тёмная тема", a.DarkTheme, b.DarkTheme);
        Add("Расширенный режим", a.AdvancedMode, b.AdvancedMode);
        Add("Удалять мимо корзины по умолчанию", a.PermanentDeleteByDefault, b.PermanentDeleteByDefault);
        Add("Сворачивать в трей", a.MinimizeToTray, b.MinimizeToTray);
        Add("Напоминание об обслуживании, дн.", a.ReminderDays, b.ReminderDays);
        void CompareSet(string label, string[] left, string[] right, StringComparer comparer)
        {
            foreach (var item in left.Except(right, comparer)) changes.Add($"{label} − {item}");
            foreach (var item in right.Except(left, comparer)) changes.Add($"{label} + {item}");
        }
        CompareSet(Loc.Tr("Исключения очистки"), a.Exclusions, b.Exclusions, StringComparer.OrdinalIgnoreCase);
        CompareSet(Loc.Tr("Запомненные правила очистки"), a.RememberedCleanRules, b.RememberedCleanRules, StringComparer.Ordinal);
        CompareSet(Loc.Tr("Исключённые обновления WinGet"), a.ExcludedPackageUpdates, b.ExcludedPackageUpdates, StringComparer.Ordinal);
        Add(Loc.Tr("Полные пути в журнале"), a.IncludeFullPathsInAudit, b.IncludeFullPathsInAudit);
        Add(Loc.Tr("Уведомления о дисках"), a.NotifyLowDisk, b.NotifyLowDisk);
        Add(Loc.Tr("Уведомления об обновлениях"), a.NotifyUpdates, b.NotifyUpdates);
        Add(Loc.Tr("Виджет: скрывать в полноэкранном режиме"), a.Widget.HideFullscreen, b.Widget.HideFullscreen);
        Add("X", a.Widget.X, b.Widget.X);
        Add("Y", a.Widget.Y, b.Widget.Y);
        Add("Фоновые проверки", a.BackgroundChecksEnabled, b.BackgroundChecksEnabled);
        Add("Интервал фоновых проверок, ч", a.BackgroundCheckIntervalHours, b.BackgroundCheckIntervalHours);
        Add("Порог низкого места, %", a.LowDiskWarningPercent, b.LowDiskWarningPercent);
        Add("Плановая очистка", a.ScheduledMaintenanceEnabled, b.ScheduledMaintenanceEnabled);
        Add("Плановая очистка: час запуска", a.ScheduledMaintenanceHour, b.ScheduledMaintenanceHour);
        Add("Плановая очистка: каждый N-й день", a.ScheduledMaintenanceDays, b.ScheduledMaintenanceDays);
        Add("Виджет: функция включена (флаг)", a.FeatureFlags.EnableWidget, b.FeatureFlags.EnableWidget);
        Add("Виджет: включён", a.Widget.Enabled, b.Widget.Enabled);
        Add("Виджет: режим", a.Widget.Mode, b.Widget.Mode);
        Add("Виджет: прозрачность", a.Widget.Opacity, b.Widget.Opacity);
        Add("Флаг: установка обновлений Windows", a.FeatureFlags.EnableWindowsUpdateWrites, b.FeatureFlags.EnableWindowsUpdateWrites);
        Add("Флаг: затирание данных", a.FeatureFlags.EnableSecureWipe, b.FeatureFlags.EnableSecureWipe);
        Add("Флаг: компоненты Windows", a.FeatureFlags.EnableOptionalFeatures, b.FeatureFlags.EnableOptionalFeatures);
        Add("Флаг: CLI", a.FeatureFlags.EnableCli, b.FeatureFlags.EnableCli);
        Add("Флаг: Sysprep (только VM)", a.FeatureFlags.EnableSysprep, b.FeatureFlags.EnableSysprep);
        Add("Флаг: фокус-сессия", a.FeatureFlags.EnableFocusSession, b.FeatureFlags.EnableFocusSession);
        Add("Флаг: снимок установки", a.FeatureFlags.EnableInstallSnapshot, b.FeatureFlags.EnableInstallSnapshot);
        Add("Виджет: горячая клавиша", a.Widget.Hotkey, b.Widget.Hotkey);
        Add("Виджет: поверх всех окон", a.Widget.TopMost, b.Widget.TopMost);
        Add("Виджет: стиль диаграммы ОЗУ", a.Widget.RamStyle, b.Widget.RamStyle);
        Add("Виджет: полоса Commit Charge", a.Widget.ShowCommitBar, b.Widget.ShowCommitBar);
        Add("Виджет: окно истории, с", a.Widget.HistoryWindowSeconds, b.Widget.HistoryWindowSeconds);
        Add("Виджет: уведомления о высокой памяти", a.Widget.NotifyHighMemory, b.Widget.NotifyHighMemory);
        Add("Виджет: порог уведомления ОЗУ, %", a.Widget.HighRamNotifyPercent, b.Widget.HighRamNotifyPercent);
        Add("Виджет: порог уведомления Commit, %", a.Widget.HighCommitNotifyPercent, b.Widget.HighCommitNotifyPercent);
        if (!new HashSet<string>(a.Widget.HideFullscreenWhitelist, StringComparer.OrdinalIgnoreCase)
            .SetEquals(b.Widget.HideFullscreenWhitelist))
            Add(Loc.Tr("Виджет: белый список fullscreen"), string.Join(", ", a.Widget.HideFullscreenWhitelist),
                string.Join(", ", b.Widget.HideFullscreenWhitelist));
        return changes.ToArray();
    }

    public static (bool Ok, bool ScheduleApplied, string Detail) ApplyPreferences(AppSettings proposed,
        Func<AppSettings, (bool Ok, string Detail)> configure, Action<AppSettings> save)
    {
        if (proposed.ScheduledMaintenanceEnabled && !proposed.FeatureFlags.EnableCli)
            return (false, false, Systems.ScheduledMaintenanceService.CliRequired);
        var result = configure(proposed);
        if (!result.Ok) return (false, false, result.Detail);
        try { save(proposed); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            return (false, true, Loc.Tr("Расписание применено, настройки сохранить не удалось. ") + ex.Message);
        }
        return (true, true, result.Detail);
    }

    private static string Show(object? value) => value switch
    {
        null => "—",
        bool b => b ? Loc.Tr("да") : Loc.Tr("нет"),
        _ => value.ToString() ?? "—",
    };
}
