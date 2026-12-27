using System.Diagnostics;
using Wc.Core;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;

namespace Wc.App;

/// <summary>Plan v2 UI wiring (W1 widget lifecycle and later steps). Kept in a separate partial
/// file so MainForm.cs stays readable.</summary>
public sealed partial class MainForm
{
    private readonly Label _sysProcessStatus = new();
    private readonly WcDarkListBox _sysProcessList = new();
    private ProcessRow[] _sysProcesses = [];

    // ---------------- W2: process manager ----------------

    private Control BuildProcessesCard()
    {
        var card = MakeToolCard(Loc.Tr("Процессы"),
            Loc.Tr("Топ процессов по рабочему набору памяти, загрузка ЦП и завершение выбранного процесса без прав администратора. Системные процессы защищены; PID и время запуска перепроверяются перед завершением."));
        var body = (TableLayoutPanel)card.Controls[0];
        _sysProcessStatus.Text = Loc.Tr("Нажмите «Обновить список», чтобы увидеть процессы.");
        body.Controls.Add(_sysProcessStatus);
        _sysProcessList.Height = 150;
        _sysProcessList.AccessibleName = Loc.Tr("Список процессов");
        body.Controls.Add(_sysProcessList);
        var btnRefresh = SysButton(Loc.Tr("Обновить список"), true, WcIconKind.Refresh);
        var btnKill = SysButton(Loc.Tr("Завершить выбранный…"), false, WcIconKind.Warning);
        var btnTaskMgr = SysButton(Loc.Tr("Диспетчер задач"), false, WcIconKind.Diagnostics);
        btnRefresh.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysProcessStatus.Text = Loc.Tr("Читаем список процессов…"));
            var rows = await Task.Run(() => ProcessService.ListWithCpu(40, 200));
            OnUi(() =>
            {
                _sysProcesses = rows.ToArray();
                FillProcessList();
                if (_sysProcesses.Length > 0) _sysProcessList.SelectedIndex = 0;
                _sysProcessStatus.Text = _sysProcesses.Length == 0
                    ? Loc.Tr("Список процессов недоступен.")
                    : Loc.Tr($"Показаны {_sysProcesses.Length} процессов: загрузка ЦП за 0,2 с, рабочий набор и статус подписи. Путь к образу — в журнале.");
                foreach (var r in _sysProcesses.Take(12))
                    SysLog($"   {r.Name} ({r.Pid}) · ЦП {r.CpuPercent:F1}% · {ByteSize.Format(r.WorkingSetBytes)} · {r.Signature} · {(r.ImagePath.Length > 0 ? r.ImagePath : Loc.Tr("путь недоступен"))}");
            });
        });
        btnKill.Click += (_, _) =>
        {
            var idx = OnUi(() => _sysProcessList.SelectedIndex);
            if ((uint)idx >= (uint)_sysProcesses.Length)
            {
                SysLog(Loc.Tr("Сначала обновите список и выберите процесс."));
                return;
            }
            var row = _sysProcesses[idx];
            if (row.IsProtected)
            {
                SysLog(Loc.Tr($"Процесс «{row.Name}» защищён: его завершение небезопасно для Windows."));
                return;
            }
            ConfirmThenRun(Loc.Tr($"Завершить процесс «{row.Name}» (PID {row.Pid})? Несохранённые данные в этой программе могут быть потеряны."), () =>
            {
                var (ok, detail) = ProcessService.Terminate(row.Pid, row.Name, row.StartTimeUtc);
                SysLog(detail);
                if (ok)
                {
                    var rows = ProcessService.ListWithCpu(40, 200);
                    OnUi(() =>
                    {
                        _sysProcesses = rows.ToArray();
                        FillProcessList();
                    });
                }
            });
        };
        btnTaskMgr.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskmgr.exe")) { UseShellExecute = false })?.Dispose(); }
            catch { /* shell may be unavailable */ }
        };
        body.Controls.Add(MakeButtonRow(btnRefresh, btnKill, btnTaskMgr));
        return card;
    }

    private void FillProcessList()
    {
        _sysProcessList.Items.Clear();
        foreach (var r in _sysProcesses)
        {
            var item = $"{r.Name} (PID {r.Pid}) · ЦП {r.CpuPercent:F1}% · {ByteSize.Format(r.WorkingSetBytes)}";
            if (r.IsProtected) item += " · " + Loc.Tr("системный");
            if (r.Signature.Length > 0) item += " · " + r.Signature;
            _sysProcessList.Items.Add(item);
        }
    }

    private bool _syncingWidgetUi;

    private void SetWidgetEnabled(bool enabled)
    {
        _settings.Widget.Enabled = enabled;
        SaveSettings();
        if (enabled) ShowWidget(); else HideWidget();
        SyncWidgetUi();
    }

    private void SyncWidgetUi()
    {
        if (_syncingWidgetUi) return;
        _syncingWidgetUi = true;
        try
        {
            var visible = _widget is { Visible: true };
            _chkWidget.Checked = visible || _settings.Widget.Enabled;
            _trayWidget.Checked = visible;
            if (_widgetToggleBtn is not null)
            {
                _widgetToggleBtn.Visible = _settings.FeatureFlags.EnableWidget;
                _widgetToggleBtn.Accent = visible;
                _widgetToggleBtn.Invalidate();
            }
        }
        finally { _syncingWidgetUi = false; }
    }

    private void ShowWidget()
    {
        if (!_settings.FeatureFlags.EnableWidget) return;
        if (_widget is null || _widget.IsDisposed)
        {
            _widget = new SystemLoadWidget(_settings.Widget);
            _widget.ModeChanged += mode =>
            {
                _settings.Widget.Mode = mode;
                SaveSettings();
                SyncWidgetUi();
            };
            _widget.PositionChanged += (x, y) =>
            {
                _settings.Widget.X = x;
                _settings.Widget.Y = y;
                SaveSettings();
            };
            _widget.OpenRequested += () =>
            {
                ShowFromTray();
                Activate();
            };
            _widget.SystemRequested += () =>
            {
                ShowFromTray();
                NavigateTo(_pageDashboard!, runEnterHook: true);
                Activate();
            };
            _widget.SettingsChanged += next =>
            {
                _settings.Widget = next.Normalized();
                SaveSettings();
            };
            _widget.HighMemoryAlert += text =>
            {
                try
                {
                    OnUi(() =>
                    {
                        try
                        {
                            _tray.ShowBalloonTip(10_000, Loc.Tr("OptiBox Pulse: высокая нагрузка памяти"), text, ToolTipIcon.Warning);
                        }
                        catch { /* tray balloon can fail when explorer is restarting */ }
                    });
                }
                catch { /* widget must never fail on notification plumbing */ }
            };
            _widget.FormClosed += (_, _) => SyncWidgetUi();
            _widget.CloseRequested += () =>
            {
                SetWidgetEnabled(false);
                if (!Visible && !_busy && !_focusSessionActive && !_settings.MinimizeToTray)
                    ExitFromTray();
            };
            _widget.PlaceAt(_settings.Widget.X, _settings.Widget.Y);
        }
        _widget.ApplyTheme();
        _widget.ApplySettings(_settings.Widget);
        _widget.Show();
        _widget.BringToFront();
        SyncWidgetUi();
    }

    private void HideWidget()
    {
        _widget?.Hide();
        SyncWidgetUi();
    }

    /// <summary>W4: applies a merged profile in place (AppSettings is a readonly field).</summary>
    private static void CopySettingsInto(AppSettings target, AppSettings source)
    {
        target.Exclusions = source.Exclusions;
        target.PermanentDeleteByDefault = source.PermanentDeleteByDefault;
        target.RememberedCleanRules = source.RememberedCleanRules;
        target.MinimizeToTray = source.MinimizeToTray;
        target.StartWithWindows = source.StartWithWindows;
        target.ReminderDays = source.ReminderDays;
        target.Language = source.Language;
        target.DarkTheme = source.DarkTheme;
        target.AdvancedMode = source.AdvancedMode;
        target.IncludeFullPathsInAudit = source.IncludeFullPathsInAudit;
        target.PrivacyProfileSession = source.PrivacyProfileSession;
        target.ExcludedPackageUpdates = source.ExcludedPackageUpdates;
        target.BackgroundChecksEnabled = source.BackgroundChecksEnabled;
        target.BackgroundCheckIntervalHours = source.BackgroundCheckIntervalHours;
        target.LowDiskWarningPercent = source.LowDiskWarningPercent;
        target.LastBackgroundCheckUtc = source.LastBackgroundCheckUtc;
        target.FeatureFlags = source.FeatureFlags;
        target.Widget = source.Widget;
        target.ScheduledMaintenanceEnabled = source.ScheduledMaintenanceEnabled;
        target.ScheduledMaintenanceHour = source.ScheduledMaintenanceHour;
        target.ScheduledMaintenanceDays = source.ScheduledMaintenanceDays;
        target.ScheduledMaintenancePreset = source.ScheduledMaintenancePreset;
        target.LastNotifiedMaintenanceUtc = source.LastNotifiedMaintenanceUtc;
        target.NotifyLowDisk = source.NotifyLowDisk;
        target.NotifyUpdates = source.NotifyUpdates;
        target.InstalledUtc = source.InstalledUtc;
        target.LastMaintenanceUtc = source.LastMaintenanceUtc;
        target.CacheAlertThresholdMb = source.CacheAlertThresholdMb;
        target.LastCacheAlertUtc = source.LastCacheAlertUtc;
    }
}
