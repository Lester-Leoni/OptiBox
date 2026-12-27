using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Platform;
using Wc.Core.Primitives;

namespace Wc.Core.Customize;

[Flags]
public enum CustomizeRefreshScope
{
    None = 0,
    Settings = 1 << 0,
    Associations = 1 << 1,
    DesktopIcons = 1 << 2,
    TaskbarSettings = 1 << 3,
    Theme = 1 << 4,
    ExplorerView = Settings | Associations,
}

public sealed record CustomizeRegBinding(
    string Path,
    string Name,
    RegistryValueKind Kind,
    string OnValue,
    string OffValue,
    bool DefaultWhenMissing = false,
    bool RemoveOnOff = false,
    bool DeleteEmptyKeyOnOff = false);

public sealed record CustomizeSettingDef(
    string Id,
    string Group,
    string Title,
    int MinBuild,
    bool RequiresAdmin,
    bool RequiresRebootOrSignOut,
    CustomizeRefreshScope RefreshScope,
    CustomizeRegBinding[] Bindings);

public sealed record CustomizeStateDto(string Id, bool Enabled, bool Applicable);

public static class CustomizeService
{
    public static IReadOnlyList<CustomizeSettingDef> All { get; } =
    [
        new("customize.explorer.extensions", "Проводник",
            "Показывать расширения имён файлов", 10240, false, false,
            CustomizeRefreshScope.ExplorerView,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: false)]),

        new("customize.explorer.hidden-files", "Проводник",
            "Показывать скрытые файлы и папки", 10240, false, false,
            CustomizeRefreshScope.ExplorerView,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden", RegistryValueKind.DWord, "1", "2", DefaultWhenMissing: false)]),

        new("customize.explorer.classic-menu", "Проводник",
            "Классическое полное контекстное меню (Windows 11)", 22000, false, false,
            CustomizeRefreshScope.ExplorerView,
            [new(@"HKCU:\Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", "", RegistryValueKind.String, "", "", DefaultWhenMissing: false, RemoveOnOff: true, DeleteEmptyKeyOnOff: true)]),

        new("customize.explorer.this-pc", "Проводник",
            "Открывать Проводник на «Этот компьютер» (вместо «Быстрый доступ»)", 10240, false, false,
            CustomizeRefreshScope.Settings,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LaunchTo", RegistryValueKind.DWord, "1", "2", DefaultWhenMissing: false)]),

        new("customize.explorer.compact", "Проводник",
            "Компактный режим списков Проводника (Windows 11)", 22000, false, false,
            CustomizeRefreshScope.ExplorerView,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "UseCompactMode", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.explorer.checkboxes", "Проводник",
            "Флажки выделения элементов в Проводнике", 10240, false, false,
            CustomizeRefreshScope.ExplorerView,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "AutoCheckSelect", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.explorer.clipboard-history", "Проводник",
            "История буфера обмена Windows (Win + V)", 17763, false, false,
            CustomizeRefreshScope.Settings,
            [new(@"HKCU:\Software\Microsoft\Clipboard", "EnableClipboardHistory", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.explorer.transfer-details", "Проводник",
            "Подробный вид при копировании и перемещении файлов", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\OperationStatusManager", "EnthusiastMode", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.explorer.hide-gallery", "Проводник",
            "Скрыть раздел «Галерея» на панели навигации Проводника (Windows 11)", 22621, false, false,
            CustomizeRefreshScope.ExplorerView,
            [new(@"HKCU:\Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}", "System.IsPinnedToNameSpaceTree", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: false, RemoveOnOff: true, DeleteEmptyKeyOnOff: true)]),

        new("customize.taskbar.align-left", "Панель задач",
            "Выравнивать значки панели задач слева (Windows 11)", 22000, false, false,
            CustomizeRefreshScope.TaskbarSettings,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: false)]),

        new("customize.taskbar.end-task", "Панель задач",
            "Кнопка «Завершить задачу» в контекстном меню панели задач", 22621, false, false,
            CustomizeRefreshScope.TaskbarSettings,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.taskbar.clock-seconds", "Панель задач",
            "Показывать секунды в часах панели задач", 10240, false, false,
            CustomizeRefreshScope.TaskbarSettings,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSecondsInSystemClock", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.taskbar.last-active-click", "Панель задач",
            "Переключать последнее активное окно по клику на иконку панели задач", 10240, false, false,
            CustomizeRefreshScope.TaskbarSettings,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LastActiveClick", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.taskbar.alttab-windows-only", "Панель задач",
            "Alt+Tab: показывать только открытые окна (без вкладок Microsoft Edge)", 19042, false, false,
            CustomizeRefreshScope.Settings,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "MultiTaskingAltTabFilter", RegistryValueKind.DWord, "3", "0", DefaultWhenMissing: false)]),

        new("customize.theme.dark-windows", "Оформление",
            "Тёмная тема оформления Windows и приложений", 18362, false, false,
            CustomizeRefreshScope.Settings | CustomizeRefreshScope.Theme,
            [
                new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: false),
                new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: false),
            ]),

        new("customize.theme.transparency", "Оформление",
            "Эффекты прозрачности интерфейса Windows", 10240, false, false,
            CustomizeRefreshScope.Settings,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: true)]),

        new("customize.desktop.this-pc", "Рабочий стол",
            "Значок «Этот компьютер» на рабочем столе", 10240, false, false,
            CustomizeRefreshScope.DesktopIcons,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: false)]),

        new("customize.desktop.recycle-bin", "Рабочий стол",
            "Значок «Корзина» на рабочем столе", 10240, false, false,
            CustomizeRefreshScope.DesktopIcons,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", "{645FF040-5081-101B-9F08-00AA002F954E}", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: true)]),

        new("customize.desktop.user-files", "Рабочий стол",
            "Значок «Файлы пользователя» на рабочем столе", 10240, false, false,
            CustomizeRefreshScope.DesktopIcons,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", "{59031a47-3f72-44a7-89c5-5595fe6b30ee}", RegistryValueKind.DWord, "0", "1", DefaultWhenMissing: false)]),

        new("customize.desktop.wallpaper-quality", "Рабочий стол",
            "Максимальное качество JPEG-обоев (без сжатия до 85%)", 10240, false, false,
            CustomizeRefreshScope.Settings,
            [new(@"HKCU:\Control Panel\Desktop", "JPEGImportQuality", RegistryValueKind.DWord, "100", "85", DefaultWhenMissing: false, RemoveOnOff: true)]),

        new("customize.system.numlock-boot", "Система",
            "Включать NumLock при запуске и входе", 10240, false, true,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Control Panel\Keyboard", "InitialKeyboardIndicators", RegistryValueKind.String, "2", "0", DefaultWhenMissing: false)]),

        new("customize.system.long-paths", "Система",
            "Поддержка длинных путей Win32 (> 260 символов)", 14393, true, true,
            CustomizeRefreshScope.None,
            [new(@"HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.system.verbose-status", "Система",
            "Подробные сообщения состояния при входе и выключении Windows", 10240, true, false,
            CustomizeRefreshScope.None,
            [new(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "VerboseStatus", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.system.no-call-ducking", "Система",
            "Не приглушать громкость остальных программ во время звонков", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Software\Microsoft\Multimedia\Audio", "UserDuckingPreference", RegistryValueKind.DWord, "3", "2", DefaultWhenMissing: false)]),

        new("customize.system.game-mode", "Система",
            "Игровой режим Windows", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Software\Microsoft\GameBar", "AutoGameModeEnabled", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.system.hags", "Система",
            "Аппаратное ускорение планирования GPU (HAGS)", 10240, true, true,
            CustomizeRefreshScope.None,
            [new(@"HKLM:\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", RegistryValueKind.DWord, "2", "1", DefaultWhenMissing: false)]),

        new("customize.system.storage-sense", "Система",
            "Контроль памяти (Storage Sense)", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.system.animations", "Система",
            "Анимации окон и меню", 10240, false, true,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Control Panel\Desktop\WindowMetrics", "MinAnimate", RegistryValueKind.String, "1", "0", DefaultWhenMissing: false)]),

        // Plan v2 (W13): safe HKCU-only additions (notifications, Start menu). UAC is never changed.
        new("customize.system.toast-notifications", "Система",
            "Уведомления приложений (баннеры и звук)", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.start.recommendations", "Меню «Пуск»",
            "Рекомендации в меню «Пуск» (Windows 11)", 22000, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: true)]),

        new("customize.start.recent-apps", "Меню «Пуск»",
            "Недавно добавленные приложения в меню «Пуск»", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackProgs", RegistryValueKind.DWord, "1", "0", DefaultWhenMissing: false)]),

        new("customize.system.time-24h", "Система",
            "24-часовой формат времени", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Control Panel\International", "sTimeFormat", RegistryValueKind.String, "HH:mm", "hh:mm tt", DefaultWhenMissing: false)]),

        new("customize.system.date-iso", "Система",
            "Дата в формате ГГГГ-ММ-ДД", 10240, false, false,
            CustomizeRefreshScope.None,
            [new(@"HKCU:\Control Panel\International", "sShortDate", RegistryValueKind.String, "yyyy-MM-dd", "dd.MM.yyyy", DefaultWhenMissing: false)]),
    ];

    public static CustomizeSettingDef? Find(string id) =>
        All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

    public static IReadOnlyList<CustomizeSettingDef> Applicable(int? build = null)
    {
        var current = build ?? OsBuild.Current();
        return All.Where(s => current >= s.MinBuild).ToArray();
    }

    public static bool ReadState(CustomizeSettingDef setting)
    {
        var onMatched = true;
        foreach (var b in setting.Bindings)
        {
            if (b.RemoveOnOff && string.IsNullOrEmpty(b.Name))
            {
                if (!RegistryKeyExists(b.Path))
                {
                    onMatched = false;
                    break;
                }
                continue;
            }

            var live = RegistryService.ReadValue(b.Path, b.Name);
            if (live is null || !live.Existed)
            {
                if (!b.DefaultWhenMissing)
                {
                    onMatched = false;
                    break;
                }
                continue;
            }

            var onRaw = RegistryService.ToRawValue(b.Kind, b.OnValue);
            if (!RegistryService.SameValue(b.Kind, live.Raw, onRaw))
            {
                onMatched = false;
                break;
            }
        }
        return onMatched;
    }

    public static IReadOnlyList<CustomizeStateDto> ProbeAll(int? build = null)
    {
        var current = build ?? OsBuild.Current();
        return All.Select(s => new CustomizeStateDto(
            s.Id,
            current >= s.MinBuild && SafeReadState(s),
            current >= s.MinBuild)).ToArray();
    }

    private static bool SafeReadState(CustomizeSettingDef s)
    {
        try { return ReadState(s); }
        catch { return false; }
    }

    public static (ChangeSet Changes, CustomizeRefreshScope AppliedScope) Apply(
        IJournalSink? journal,
        IReadOnlyList<(string Id, bool Enable)> items)
    {
        var cs = new ChangeSet();
        var reg = new RegistryService(journal);
        var scope = CustomizeRefreshScope.None;

        foreach (var (id, enable) in items)
        {
            var def = Find(id) ?? throw new InvalidOperationException($"Unknown customization id: {id}");
            var anyMutated = false;

            foreach (var b in def.Bindings)
            {
                var remove = !enable && b.RemoveOnOff;
                if (remove && !RegistryKeyExists(b.Path))
                {
                    cs.Add(new Change(ChangeKind.Skip, $"{b.Path}\\{b.Name}", "already absent", null));
                    continue;
                }

                var val = enable ? b.OnValue : b.OffValue;
                var ch = reg.Write(cs, b.Path, b.Name, b.Kind, val, remove);

                if (remove && string.IsNullOrEmpty(b.Name) && ch.Kind == ChangeKind.Change)
                {
                    CleanupEmptyRegistryBranch(b.Path);
                }

                if (ch.Kind == ChangeKind.Change)
                    anyMutated = true;
            }

            if (anyMutated)
                scope |= def.RefreshScope;
        }

        return (cs, scope);
    }

    private static bool RegistryKeyExists(string path)
    {
        var (hive, sub) = RegistryPath.Parse(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(sub, writable: false);
        return key is not null;
    }

    private static void CleanupEmptyRegistryBranch(string path)
    {
        try
        {
            var (hive, sub) = RegistryPath.Parse(path);
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            // Delete the leaf key (e.g. InprocServer32) and its CLSID parent only if empty.
            for (var depth = 0; depth < 2 && sub.Contains('\\'); depth++)
            {
                using (var target = root.OpenSubKey(sub, writable: false))
                {
                    if (target is null || target.SubKeyCount > 0 || target.ValueCount > 0)
                        break;
                }
                var idx = sub.LastIndexOf('\\');
                var parentPath = sub[..idx];
                var leaf = sub[(idx + 1)..];
                using var parent = root.OpenSubKey(parentPath, writable: true);
                parent?.DeleteSubKey(leaf, throwOnMissingSubKey: false);
                sub = parentPath;
            }
        }
        catch { /* leave non-empty or protected parent intact */ }
    }
}
