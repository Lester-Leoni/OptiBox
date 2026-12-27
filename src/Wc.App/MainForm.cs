using System.Diagnostics;
using System.Text.Json;
using Wc.Core;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Wc.Core.Settings;
using Wc.Core.Startup;

namespace Wc.App;

/// <summary>
/// Catalog-driven UI, responsive layout, and native vector glyphs,
/// non-blocking background probes, and dual one-click / modular maintenance UX.
/// All elevations flow exclusively through the Wc.Agent Named Pipe broker.
/// </summary>
public sealed partial class MainForm : Form
{
    private readonly List<CatalogEntry> _privacyEntries;
    private readonly List<CleanRule> _cleanRules;
    private readonly List<CatalogEntry> _appEntries;
    private readonly ApplyEngine _engine;
    private readonly string _agentPath;
    private volatile bool _busy;

    private readonly WcCheckList _privacyList = new();
    private readonly TextBox _privacyDetail = UiTheme.StyleLog(new TextBox { AccessibleName = Loc.Tr("Подробности правила") });
    private readonly WcSearchBox _privacySearch = new(Loc.Tr("поиск политики или ID…"));
    private readonly WcCheckBox _privacyOnlyPending = new() { Text = Loc.Tr("Только не применённые"), AutoSize = true };
    private readonly Label _privacyCount = UiTheme.StyleStatus(new Label());
    private readonly List<CatalogEntry> _privacyVisible = [];
    private readonly HashSet<string> _checkedPrivacy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PrivacyLiveState> _privacyStates = new(StringComparer.Ordinal);
    private readonly Lock _privacyPlanLock = new();
    private int _privacyProbeGeneration;

    private readonly WcCheckList _cleanList = new();
    private readonly WcSearchBox _cleanSearch = new(Loc.Tr("поиск правила…"));
    private readonly WcComboBox _cleanGroupFilter = new();
    private readonly Label _cleanCount = UiTheme.StyleStatus(new Label());
    private readonly List<CleanRule> _cleanVisible = [];
    private readonly HashSet<string> _checkedClean = new(StringComparer.Ordinal);
    private string[] _cleanGroupKeys = [];

    private readonly WcDarkListBox _journalList = new();

    private readonly TextBox _log = UiTheme.StyleLog(new TextBox());
    private readonly TextBox _log2 = UiTheme.StyleLog(new TextBox());
    private readonly TextBox _logJournal = UiTheme.StyleLog(new TextBox());
    private readonly Label _status = UiTheme.StyleStatus(new Label());
    private readonly Label _lblSafetyGate = UiTheme.StyleMuted(new Label(), 0, 0);
    private readonly CheckBox _chkPermanent = UiTheme.StyleCheck(new WcCheckBox());
    private readonly Panel _pages = new();

    private readonly AppSettings _settings;
    private readonly WcDarkListBox _settingsExclusions = new();
    private readonly CheckBox _chkPermanentDefault = UiTheme.StyleCheck(new WcCheckBox());
    private readonly CheckBox _chkAuditFullPaths = UiTheme.StyleCheck(new WcCheckBox());
    private WcSurfaceCard? _tracesCard;
    private readonly WcDarkListBox _tracesList = new();
    private readonly TextBox _logSettings = UiTheme.StyleLog(new TextBox());

    private readonly TextBox _diagText = UiTheme.StyleLog(new TextBox());
    private readonly TextBox _logDiag = UiTheme.StyleLog(new TextBox());
    private readonly WcAlertStrip _lblJournalWarning = new() { IconKind = WcIconKind.Warning, Tone = UiTheme.Danger, Visible = false };
    private readonly WcAlertStrip _lblRebootWarning = new() { IconKind = WcIconKind.Warning, Tone = UiTheme.Warning, Visible = false };
    private readonly WcAlertStrip _lblMaintWarning = new() { IconKind = WcIconKind.Maintenance, Tone = UiTheme.Accent, Visible = false };

    private readonly WcDarkListBox _restoreList = new();
    private readonly TextBox _logRestore = UiTheme.StyleLog(new TextBox());
    private BrokerJobs.RestorePointDto[] _restorePoints = [];

    private readonly Panel _progressStrip = new()
    {
        Dock = DockStyle.Bottom, Height = 54, BackColor = UiTheme.Panel, Visible = false,
        Padding = new Padding(14, 6, 14, 6),
    };
    private Label _progressLabel = new();
    private WcProgressBar _progressBar = new();
    private Button _btnCancelOp = new();
    private readonly System.Windows.Forms.Timer _progressTimer = new() { Interval = 250 };
    private volatile string? _operationSessionDir;
    private volatile bool _operationCancelRequested;

    private readonly NotifyIcon _tray = new();
    private readonly ToolStripMenuItem _trayAutoStart = new();
    private readonly ToolStripMenuItem _trayWidget = new();
    private SystemLoadWidget? _widget;
    private readonly CheckBox _chkWidget = UiTheme.StyleCheck(new WcCheckBox());
    private readonly ComboBox _cmbWidgetMode = new WcComboBox();
    private readonly ComboBox _cmbWidgetOpacity = new WcComboBox();
    private readonly ComboBox _cmbWidgetHotkey = new WcComboBox();
    private readonly CheckBox _chkWidgetTopMost = UiTheme.StyleCheck(new WcCheckBox());
    private readonly CheckBox _chkWidgetFullscreen = UiTheme.StyleCheck(new WcCheckBox());
    private readonly CheckBox _chkTray = UiTheme.StyleCheck(new WcCheckBox());
    private readonly CheckBox _chkAutoStart = UiTheme.StyleCheck(new WcCheckBox());
    private readonly ComboBox _cmbReminder = new WcComboBox();
    private readonly ComboBox _cmbLanguage = new WcComboBox();
    private bool _exiting;
    private readonly bool _startHidden;

    private readonly List<(Guid SessionId, DateTime StartedUtc, int EntryCount)> _journalSessions = [];
    private int _journalIssueCount = -1;
    private int _journalLoadSeq;

    private Panel? _pageDashboard, _pageMaintenance, _pagePrivacy, _pageClean, _pageApps, _pageStartup,
        _pageJournal, _pageSettings, _pageDiag, _pageRestore, _pageSystemCenter;
    private readonly Dictionary<string, UiStatusCard> _cards = new();
    private volatile bool _sessionModifiedSystem;
    private readonly List<(WcNavButton Button, Panel Page, Action? OnEnter)> _navEntries = [];
    private readonly List<(Label Header, List<WcNavButton> Buttons)> _navGroups = [];
    private List<WcNavButton>? _currentNavGroup;
    private readonly Wc.Core.Status.SystemLoadSampler _dashSampler = new();
    private readonly System.Windows.Forms.Timer _dashTimer = new() { Interval = 2000 };
    private Task<Wc.Core.Status.SystemLoadSnapshot>? _dashSampleTask;
    private WcRingGauge? _dashRamGauge, _dashCpuGauge, _dashCommitGauge;
    private Label? _dashRamSub, _dashCpuSub, _dashCommitSub;
    private Control? _cmdPaletteBtn;
    private WcActionButton? _themeToggleBtn;
    private WcActionButton? _widgetToggleBtn;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_quickOperation is not null && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            NavigateTo(MaintenanceLandingPage, runEnterHook: false);
            CancelQuickCleanup();
            _exiting = false;
            return;
        }

        if (_wslOperation is not null && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            CancelWslExport();
            _exiting = false;
            return;
        }

        if (_busy && e.CloseReason == CloseReason.UserClosing)
        {
            var answer = MessageBox.Show(this,
                Loc.Tr("Выполняется операция через брокер (агент работает автономно).\nЗакрыть окно всё равно? Операция может продолжиться после закрытия окна."),
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) { e.Cancel = true; _exiting = false; return; }
        }

        if (!PromptFocusSessionBeforeExit(e)) return;

        try { SaveSettings(); } catch { /* closing must never fail on settings write */ }
        // Keep the process in the tray whenever Pulse is visible so closing the main window
        // lets the user keep monitoring RAM/Commit/CPU with minimal overhead.
        if (_settings.ShouldHideOnClose(e.CloseReason == CloseReason.UserClosing, _exiting)
            || (e.CloseReason == CloseReason.UserClosing && !_exiting && _widget is { Visible: true }))
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_startHidden)
        {
            HideToTray();
            ShowReminderBalloonIfDue();
        }
        StartBackgroundChecks();
        if (_settings.AdvancedMode && !_startHidden) RefreshDashboard();
        if (_settings.Widget.Enabled && _settings.FeatureFlags.EnableWidget) ShowWidget();
        InitializeFocusSessionStartup();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _progressTimer.Stop();
        _dashTimer.Stop();
        _dashTimer.Dispose();
        if (_dashSampleTask is { IsCompleted: false } activeDash)
            _ = activeDash.ContinueWith(_ => _dashSampler.Dispose(), TaskScheduler.Default);
        else _dashSampler.Dispose();
        _installTrackCts?.Cancel();
        _diskScan?.Cancel();
        _progressTimer.Dispose();
        _backgroundTimer?.Stop();
        _backgroundTimer?.Dispose();
        _backgroundCheckGate.Dispose();
        if (_widget is not null)
        {
            _widget.Close();
            _widget.Dispose();
            _widget = null;
        }
        DisposeFocusSessionResources();
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
        base.OnFormClosed(e);
    }

    public MainForm(bool startHidden = false)
    {
        SuspendLayout();
        _agentPath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "OptiBox.exe");
        _privacyEntries = CatalogStore.Applicable(CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy))
            .Where(e => !Wc.Core.Status.DefenderControl.IsLegacyEntry(e.Id)).ToList();
        // W8: user-imported cleaner rules live next to the embedded catalog; they are always
        // risk=high/defaultSelected=false and re-validated by the agent on every request.
        _cleanRules = CleanRuleStore.LoadEmbedded().Entries.Concat(UserCleanerStore.LoadRules()).ToList();
        _appEntries = CatalogStore.Applicable(CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps));
        _engine = new ApplyEngine();
        _settings = SettingsStore.Load();
        _startHidden = _settings.ShouldStartInTray(startHidden);
        if (_settings.InstalledUtc is null)
        {
            _settings.InstalledUtc = DateTime.UtcNow;
            try { SettingsStore.Save(_settings); } catch { /* defaults still work */ }
        }
        foreach (var id in FilterRememberedCleanRuleIds(_settings.RememberedCleanRules, _cleanRules))
            _checkedClean.Add(id);

        BrokerJobRunner.TraceFile = Path.Combine(WcPaths.EnsureLogDir(), "ui-broker.log");
        ScanPlanCrypto.CleanupExpired(WcPaths.CleanScansDir(), DateTime.UtcNow, ScanPlanCrypto.PlanLifetime);

        Text = AppInfo.Title;
        MinimumSize = new Size(1040, 680);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        if (_startHidden)
        {
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
        }
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        DoubleBuffered = true;
        UiTheme.ApplyWindowIcon(this);
        BuildUi();
        UiTheme.Apply(this, _settings.DarkTheme);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(performLayout: true);
        void FitWorkingArea()
        {
            if (IsDisposed || !IsHandleCreated) return;
            var available = Screen.FromHandle(Handle).WorkingArea;
            MinimumSize = new Size(Math.Min(LogicalToDeviceUnits(1040), available.Width),
                Math.Min(LogicalToDeviceUnits(680), available.Height));
        }
        HandleCreated += (_, _) => FitWorkingArea();
        Shown += (_, _) => FitWorkingArea();
        DpiChanged += (_, _) => BeginInvoke((Action)FitWorkingArea);
        UiTheme.ApplyTitleBar(this);
        InitTray();
        Log(Loc.Tr($"{AppInfo.Title} готов. Записей каталога: privacy={_privacyEntries.Count}") +
            $", cleaning={_cleanRules.Count}, apps={_appEntries.Count}.");
        Log(Loc.Tr("UI без прав администратора; изменения — через брокер (один UAC на операцию)."));
    }

    // ---------------- Shell & Navigation ----------------

    private Label _currentMode = null!;

    internal static (Panel Sidebar, FlowLayoutPanel Stack, Label CurrentMode) BuildSidebar(Label status)
    {
        var sidebar = new Panel
        {
            Dock = DockStyle.Left,
            Width = 244,
            BackColor = UiTheme.Sidebar,
            Padding = new Padding(0),
        };
        // Subtle 1px right hairline separating sidebar and canvas.
        var sidebarBorder = new Panel { Dock = DockStyle.Right, Width = 1, BackColor = UiTheme.SubtleBorder };
        sidebar.Controls.Add(sidebarBorder);

        var brand = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            Padding = Padding.Empty,
        };
        var brandSubtitle = Loc.Tr("Инструменты для Windows");
        brand.AccessibleName = $"{AppInfo.Name} — {brandSubtitle}";
        brand.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.Clear(UiTheme.Sidebar);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var x = brand.LogicalToDeviceUnits(16);
            var height = brand.LogicalToDeviceUnits(54);
            var bounds = new Rectangle(x, (brand.Height - height) / 2, brand.Width - 2 * x, height);
            UiTheme.FillRoundedRect(g, bounds, brand.LogicalToDeviceUnits(UiTheme.RadiusCard), UiTheme.Ink, UiTheme.EdgeHighlight);
            var iconSize = brand.LogicalToDeviceUnits(21);
            var iconX = x + brand.LogicalToDeviceUnits(13);
            WcIcons.Draw(g, WcIconKind.BrandToolbox,
                new Rectangle(iconX, (brand.Height - iconSize) / 2, iconSize, iconSize), UiTheme.Accent);
            var textX = iconX + iconSize + brand.LogicalToDeviceUnits(8);
            var splitY = bounds.Top + brand.LogicalToDeviceUnits(31);
            var right = bounds.Right - brand.LogicalToDeviceUnits(10);
            const TextFormatFlags brandFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g, AppInfo.Name, UiTheme.Brand,
                Rectangle.FromLTRB(textX, bounds.Top + brand.LogicalToDeviceUnits(2), right, splitY), UiTheme.InkText, brandFlags);
            TextRenderer.DrawText(g, brandSubtitle, UiTheme.Small,
                Rectangle.FromLTRB(textX, splitY, right, bounds.Bottom - brand.LogicalToDeviceUnits(4)), UiTheme.InkText, brandFlags);
        };

        // Sidebar footer (no text cutoff: explicit multi-line auto-sizing inside 244px width)
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Sidebar,
            Padding = new Padding(14, 10, 14, 12),
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.Paint += (_, e) =>
        {
            using var sep = new Pen(UiTheme.SubtleBorder);
            e.Graphics.DrawLine(sep, 12, 0, footer.Width - 12, 0);
        };

        var lblCore = UiTheme.StyleStatus(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(244, 0),
            Text = Loc.Tr($"Версия {AppInfo.Version}"),
            ForeColor = UiTheme.Text,
            Font = UiTheme.Small,
            Margin = new Padding(0, 0, 0, 4),
        });
        status.AutoSize = true;
        status.MaximumSize = new Size(244, 0);
        status.Margin = Padding.Empty;
        footer.Controls.Add(lblCore, 0, 0);
        footer.Controls.Add(status, 0, 1);

        var current = new Label
        {
            Name = "CurrentMode", Dock = DockStyle.Top, Height = 24, TextAlign = ContentAlignment.MiddleLeft,
            Font = UiTheme.BodyBold, ForeColor = UiTheme.Muted, Padding = new Padding(26, 0, 0, 0),
            UseMnemonic = false,
        };

        var navScroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = UiTheme.Sidebar,
            Padding = new Padding(10, 10, 10, 10),
        };
        UiTheme.ApplyDarkScrollbars(navScroll);

        var navStack = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Sidebar,
        };
        navScroll.Controls.Add(navStack);

        sidebar.Controls.Add(navScroll);
        sidebar.Controls.Add(footer);
        sidebar.Controls.Add(current);
        sidebar.Controls.Add(brand);

        void FitButtons()
        {
            int width = Math.Max(1, navScroll.ClientSize.Width - navScroll.Padding.Horizontal);
            foreach (Control item in navStack.Controls)
                if (item.Width != width) item.Width = width;
        }
        navScroll.ClientSizeChanged += (_, _) => FitButtons();
        navStack.ControlAdded += (_, _) => FitButtons();
        return (sidebar, navStack, current);
    }

    private void BuildUi()
    {
        UpdateSidebarStatus();
        var (sidebar, navStack, current) = BuildSidebar(_status);
        _currentMode = current;
        _pages.Dock = DockStyle.Fill;
        _pages.Padding = new Padding(24, 4, 24, 12);
        _pages.BackColor = UiTheme.Bg;
        BuildProgressStrip();
        var workspace = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Bg };
        workspace.Controls.Add(_pages);
        workspace.Controls.Add(BuildThemeBar());
        Controls.Add(workspace);
        Controls.Add(_progressStrip);
        Controls.Add(sidebar);

        // Build all pages before dashboard so card click navigation never captures null.
        _pagePrivacy = BuildPrivacyPage();
        _pageCustomize = BuildCustomizePage();
        _pageClean = BuildCleanPage();
        _pageApps = BuildAppsPage();
        _pageStartup = new StartupOverview(StartupInventory.Read, ConfirmThenRun, jobs => RunBroker(jobs));
        _pageJournal = BuildJournalPage();
        _pageSettings = BuildSettingsPage();
        _pageRestore = BuildRestorePage();
        _pageDiag = BuildDiagnosticsPage();
        _pageTools = BuildToolsPage();
        _pageSystemCenter = BuildSystemCenterPage();
        _pageMaintenance = BuildMaintenancePage();
        _pageDashboard = BuildDashboardPage();
        _pageHome = BuildSimpleHome();
        _pageUpdates = BuildUpdatesPage();

        foreach (var p in new[]
        {
            _pageDashboard, _pageMaintenance, _pagePrivacy, _pageCustomize, _pageClean,
            _pageApps, _pageStartup, _pageJournal, _pageRestore, _pageDiag, _pageTools, _pageSystemCenter!,
            _pageSettings, _pageHome, _pageUpdates,
        })
        {
            _pages.Controls.Add(p);
        }
        if (!string.IsNullOrWhiteSpace(Program.LaunchTargetPath))
        {
            Program.Trace("context-menu target: " + Program.LaunchTargetPath);
            AppendLog(_log, Loc.Tr("Цель, переданная из контекстного меню: ") + Program.LaunchTargetPath);
        }

        BeginNavGroup(navStack, Loc.Tr("МОНИТОР"));
        AddSectionButton(navStack, Loc.Tr("Обслуживание"), WcIconKind.Maintenance, _pageHome, ReturnFromSimpleCleanup);
        AddSectionButton(navStack, Loc.Tr("Система"), WcIconKind.Dashboard, _pageDashboard!, RefreshDashboard);

        BeginNavGroup(navStack, Loc.Tr("ОЧИСТКА"));
        AddSectionButton(navStack, Loc.Tr("Очистка"), WcIconKind.Clean, _pageMaintenance!, null);
        AddSectionButton(navStack, Loc.Tr("Правила очистки"), WcIconKind.Maintenance, _pageClean!, null);
        AddSectionButton(navStack, Loc.Tr("Обновления"), WcIconKind.Refresh, _pageUpdates, null);

        BeginNavGroup(navStack, Loc.Tr("СИСТЕМА"));
        AddSectionButton(navStack, Loc.Tr("Приватность"), WcIconKind.Privacy, _pagePrivacy!, () => _ = RefreshPrivacyStatesAsync());
        AddSectionButton(navStack, Loc.Tr("Персонализация"), WcIconKind.BrandToolbox, _pageCustomize!, () => _ = RefreshCustomizeStatesAsync());
        AddSectionButton(navStack, Loc.Tr("Приложения"), WcIconKind.Apps, _pageApps!, null);
        AddSectionButton(navStack, Loc.Tr("Автозапуск"), WcIconKind.Startup, _pageStartup!, null);
        AddSectionButton(navStack, Loc.Tr("Сеть и утилиты"), WcIconKind.NetworkDns, _pageTools!, RefreshToolsPage);
        AddSectionButton(navStack, Loc.Tr("Центр Windows"), WcIconKind.Diagnostics, _pageSystemCenter!, RefreshSystemCenter);

        BeginNavGroup(navStack, Loc.Tr("АУДИТ"));
        AddSectionButton(navStack, Loc.Tr("Журнал"), WcIconKind.Journal, _pageJournal!, RefreshJournalListAsync);
        AddSectionButton(navStack, Loc.Tr("Восстановление"), WcIconKind.Restore, _pageRestore!, null);
        AddSectionButton(navStack, Loc.Tr("Диагностика"), WcIconKind.Diagnostics, _pageDiag!, RefreshDiagnostics);
        AddSectionButton(navStack, Loc.Tr("Настройки"), WcIconKind.Settings, _pageSettings!, RefreshSettingsList);
        AddReinstallProfile(navStack);

        ApplyViewMode();
    }

    private void ApplyAppTheme(bool dark)
    {
        _settings.DarkTheme = dark;
        UiTheme.Apply(this, dark);
        if (_themeToggleBtn is not null) SetThemeCaption(_themeToggleBtn, dark);
        _cmdPaletteBtn?.Invalidate();
        _widget?.ApplyTheme();
        SaveSettings();
    }

    private Control BuildThemeBar()
    {
        var (bar, mode, theme) = CreateThemeBar(_settings.DarkTheme);
        _modeToggle = mode;
        _themeToggleBtn = theme;
        theme.Click += (_, _) => ApplyAppTheme(!_settings.DarkTheme);
        _modeToggle.Click += (_, _) =>
        {
            if (_busy) return;
            _settings.AdvancedMode = !_settings.AdvancedMode;
            ApplyViewMode();
            SaveSettings();
        };

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 4,
            RowCount = 1,
            Height = 52,
            BackColor = UiTheme.Bg,
            Padding = new Padding(24, 9, 20, 7),
            Margin = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        // Left-aligned command trigger pill with full text + right Ctrl+K chip (zero clipping/collapse).
        var cmdHost = new WcCommandTrigger
        {
            Name = "CommandPaletteTrigger",
            Dock = DockStyle.Fill,
            MinimumSize = new Size(280, 34),
            MaximumSize = new Size(460, 34),
            Margin = new Padding(0, 1, 16, 1),
        };
        cmdHost.Click += (_, _) => OpenCommandPalette();
        _cmdPaletteBtn = cmdHost;
        header.Controls.Add(cmdHost, 0, 0);

        var btnWidget = new WcActionButton
        {
            Name = "WidgetToggle",
            Text = Loc.Tr("Виджет"),
            IconKind = WcIconKind.Diagnostics,
            AutoSize = true,
            MinimumSize = new Size(96, 34),
            Height = 34,
            Margin = new Padding(0, 0, 8, 0),
            Anchor = AnchorStyles.Right,
            AccessibleName = Loc.Tr("Показать или скрыть виджет OptiBox Pulse"),
        };
        UiTheme.StyleAction(btnWidget, accent: _settings.Widget.Enabled && _settings.FeatureFlags.EnableWidget);
        btnWidget.Visible = _settings.FeatureFlags.EnableWidget;
        btnWidget.Click += (_, _) => SetWidgetEnabled(!(_widget is { Visible: true }));
        _widgetToggleBtn = btnWidget;
        header.Controls.Add(btnWidget, 1, 0);

        var btnTray = MakeAction(Loc.Tr("В трей"), accent: false);
        btnTray.AutoSize = true;
        btnTray.MinimumSize = new Size(84, 34);
        btnTray.MaximumSize = new Size(140, 34);
        btnTray.Height = 34;
        btnTray.Margin = new Padding(0, 0, 8, 0);
        btnTray.Anchor = AnchorStyles.Right;
        btnTray.AccessibleName = Loc.Tr("Свернуть в трей (виджет останется)");
        btnTray.Click += (_, _) => HideToTray();
        header.Controls.Add(btnTray, 2, 0);

        bar.Dock = DockStyle.Fill;
        bar.Anchor = AnchorStyles.Right;
        bar.Margin = Padding.Empty;
        bar.Padding = Padding.Empty;
        header.Controls.Add(bar, 3, 0);
        return header;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.K))
        {
            OpenCommandPalette();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void OpenCommandPalette()
    {
        if (IsDisposed || Disposing) return;
        var items = new List<CommandPaletteItem>();
        foreach (var entry in _navEntries)
        {
            if (!entry.Button.Visible) continue;
            var targetPage = entry.Page;
            items.Add(new CommandPaletteItem(
                entry.Button.Text,
                Loc.Tr("Раздел"),
                entry.Button.IconKind,
                "Enter",
                () => NavigateTo(targetPage, runEnterHook: true)));
        }
        items.Add(new CommandPaletteItem(
            Loc.Tr("Обновить состояние системы"),
            Loc.Tr("Команда · только чтение"),
            WcIconKind.Refresh,
            "",
            () => { NavigateTo(_pageDashboard!, runEnterHook: false); RefreshDashboard(); }));
        if (_settings.FeatureFlags.EnableWidget)
        {
            items.Add(new CommandPaletteItem(
                Loc.Tr("Открыть виджет OptiBox Pulse"),
                Loc.Tr("Команда · только чтение"),
                WcIconKind.Diagnostics,
                _widget?.HotkeyText ?? "Ctrl+Alt+O",
                ToggleWidgetFromPalette));
        }
        items.Add(new CommandPaletteItem(
            Loc.Tr("Переключить тему (тёмная / светлая)"),
            Loc.Tr("Команда · только чтение"),
            _settings.DarkTheme ? WcIconKind.Sun : WcIconKind.Moon,
            "",
            () => ApplyAppTheme(!_settings.DarkTheme)));
        items.Add(new CommandPaletteItem(
            Loc.Tr("Переключить режим (простой / расширенный)"),
            Loc.Tr("Команда · только чтение"),
            WcIconKind.Maintenance,
            "",
            () =>
            {
                if (_busy) return;
                _settings.AdvancedMode = !_settings.AdvancedMode;
                ApplyViewMode();
                SaveSettings();
            }));

        using var dialog = new CommandPaletteDialog(items);
        if (dialog.ShowDialog(this) == DialogResult.OK && dialog.SelectedCommand is { } cmd)
            cmd.Execute();
    }

    private void ToggleWidgetFromPalette()
    {
        if (_widget is { Visible: true }) _widget.Hide();
        else ShowWidget();
    }

    internal static (Control Bar, Button Mode, WcActionButton Theme) CreateThemeBar(bool dark)
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.RightToLeft, BackColor = UiTheme.Bg,
            Padding = new Padding(0, 1, 0, 0), WrapContents = false,
        };
        var toggle = new WcActionButton
        {
            Name = "ThemeToggle", AutoSize = true, MinimumSize = new Size(132, 34), Height = 34,
            Margin = Padding.Empty,
        };
        UiTheme.StyleAction(toggle, accent: false);
        SetThemeCaption(toggle, dark);
        bar.Controls.Add(toggle);
        var mode = MakeAction("", accent: false, WcIconKind.Maintenance);
        mode.Name = "ModeToggle";
        mode.MinimumSize = new Size(146, 34);
        mode.Height = 34;
        mode.Margin = new Padding(0, 0, 8, 0);
        bar.Controls.Add(mode);
        return (bar, mode, toggle);
    }

    private static void SetThemeCaption(WcActionButton button, bool dark)
    {
        button.IconKind = dark ? WcIconKind.Sun : WcIconKind.Moon;
        button.Text = dark ? Loc.Tr("Светлая тема") : Loc.Tr("Тёмная тема");
        button.Invalidate();
    }

    internal static void SetModeCaptions(Label current, Button toggle, bool advanced)
    {
        current.Text = advanced ? Loc.Tr("Расширенный режим") : Loc.Tr("Простой режим");
        toggle.Text = advanced ? Loc.Tr("В простой режим") : Loc.Tr("В расширенный режим");
        toggle.AccessibleDescription = current.Text;
    }

    private void UpdateSidebarStatus()
    {
        _status.Text = Loc.Tr($"Windows: сборка {OsBuild.Current()}");
    }

    private void BeginNavGroup(FlowLayoutPanel stack, string title)
    {
        var header = new Label
        {
            Text = title,
            Font = UiTheme.Badge,
            ForeColor = UiTheme.Muted,
            BackColor = UiTheme.Sidebar,
            AutoSize = false,
            Size = new Size(224, 22),
            TextAlign = ContentAlignment.BottomLeft,
            Padding = new Padding(12, 6, 0, 2),
            Margin = new Padding(0, stack.Controls.Count > 0 ? 8 : 2, 0, 2),
            UseMnemonic = false,
        };
        stack.Controls.Add(header);
        var groupButtons = new List<WcNavButton>();
        _navGroups.Add((header, groupButtons));
        _currentNavGroup = groupButtons;
    }

    private void AddSectionButton(FlowLayoutPanel stack, string text, WcIconKind icon, Panel page, Action? onEnter)
    {
        var b = CreateNavigationItem(text, icon);
        b.Click += (_, _) => NavigateTo(page, runEnterHook: true);
        _navEntries.Add((b, page, onEnter));
        _currentNavGroup?.Add(b);
        stack.Controls.Add(b);
    }

    internal static WcNavButton CreateNavigationItem(string text, WcIconKind icon) => new(text, icon)
    {
        Size = new Size(224, 40), Margin = new Padding(0, 0, 0, 3),
    };

    private void NavigateTo(Panel page, bool runEnterHook = true)
    {
        foreach (Control c in _pages.Controls) c.Visible = c == page;
        Action? hook = null;
        foreach (var entry in _navEntries)
        {
            var active = entry.Page == page;
            entry.Button.Active = active;
            if (active) hook = entry.OnEnter;
        }
        if (runEnterHook) hook?.Invoke();
    }

    private void ShowPage(Panel page) => NavigateTo(page, runEnterHook: true);

    private static Button MakeAction(string text, bool accent, WcIconKind icon = WcIconKind.None)
    {
        var b = new WcActionButton
        {
            Text = text,
            IconKind = icon,
            AutoSize = true,
            MinimumSize = new Size(146, 36),
            Padding = new Padding(10, 0, 12, 0),
            Margin = new Padding(0, 3, 8, 3),
        };
        return UiTheme.StyleAction(b, accent);
    }

    private static (TableLayoutPanel Tlp, Panel Body) MakePage(string title, string desc)
    {
        var page = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Bg };
        var tlp = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            BackColor = UiTheme.Bg,
            Padding = new Padding(4, 2, 4, 2),
        };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));            // 0 header+desc
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));        // 1 body
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));            // 2 actions
        tlp.RowStyles.Add(new RowStyle(SizeType.Absolute, 138));       // 3 log

        var head = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 0, 0, 8),
            Padding = Padding.Empty,
        };
        head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        head.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        head.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headTitle = UiTheme.StyleHeading(new Label { Text = title, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 0, 0, 3) });
        var d = UiTheme.StyleMuted(new Label { Text = desc, Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty }, 0, 0);
        head.Controls.Add(headTitle, 0, 0);
        head.Controls.Add(d, 0, 1);
        void FitDescription()
        {
            var limit = new Size(Math.Max(120, tlp.ClientSize.Width - tlp.Padding.Horizontal), 0);
            d.MaximumSize = limit;
            headTitle.MaximumSize = limit;
        }
        tlp.SizeChanged += (_, _) => FitDescription();
        FitDescription();
        tlp.Controls.Add(head, 0, 0);

        page.Controls.Add(tlp);
        return (tlp, page);
    }

    private static void AddToTlp(TableLayoutPanel tlp, Control c, int row)
    {
        c.Dock = DockStyle.Fill;
        c.Margin = new Padding(2, 3, 2, 3);
        tlp.Controls.Add(c, 0, row);
    }

    private static FlowLayoutPanel MakeButtonRow(params Control[] buttons)
    {
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 4, 0, 4),
        };
        foreach (var b in buttons) flow.Controls.Add(b);
        return flow;
    }

    // ---------------- P1-7: tray, autostart, maintenance reminder ----------------

    private void InitTray()
    {
        _tray.Icon = UiTheme.AppSmallIcon;
        _tray.Text = AppInfo.Title;
        var menu = new ContextMenuStrip();
        menu.Items.Add(Loc.Tr("Открыть OptiBox"), null, (_, _) => ShowFromTray());
        menu.Items.Add(Loc.Tr("Обслуживание и очистка"), null, (_, _) => { ShowFromTray(); NavigateTo(MaintenanceLandingPage); });
        _trayWidget.Text = Loc.Tr("Виджет нагрузки (OptiBox Pulse)");
        _trayWidget.CheckOnClick = true;
        _trayWidget.Click += (_, _) => SetWidgetEnabled(_trayWidget.Checked);
        menu.Items.Add(_trayWidget);
        menu.Items.Add(new ToolStripSeparator());
        _trayAutoStart.Text = Loc.Tr("Запускать с Windows");
        _trayAutoStart.CheckOnClick = true;
        _trayAutoStart.Click += (_, _) => SetAutoStart(_trayAutoStart.Checked);
        menu.Items.Add(_trayAutoStart);
        _trayFocusSession.Visible = false;
        menu.Items.Add(_trayFocusSession);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Loc.Tr("Выход"), null, (_, _) => ExitFromTray());
        menu.Opening += (_, _) =>
        {
            _trayAutoStart.Checked = AutoStart.IsEnabled(_agentPath);
            _chkAutoStart.Checked = _trayAutoStart.Checked;
            _trayWidget.Checked = _widget is { Visible: true };
            _trayFocusSession.Visible = _focusSessionActive;
        };
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowFromTray();
        Program.Trace("tray icon created");
    }

    private void HideToTray()
    {
        _tray.Visible = true;
        ShowInTaskbar = false;
        Hide();
        Program.Trace("hidden to tray");
        Log(Loc.Tr("Окно свёрнуто в трей. Выход — правой кнопкой по значку → «Выход»."));
    }

    private void ShowFromTray()
    {
        _tray.Visible = false;
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Maximized;
        Activate();
        BringToFront();
        UpdateMaintenanceReminder();
    }

    private void ExitFromTray()
    {
        _exiting = true;
        Close();
    }

    private void SetAutoStart(bool enabled)
    {
        try
        {
            if (enabled) AutoStart.Set(_agentPath);
            else AutoStart.Clear();
            _settings.StartWithWindows = enabled;
            SaveSettings();
            var actual = AutoStart.IsEnabled(_agentPath);
            _chkAutoStart.Checked = actual;
            _trayAutoStart.Checked = actual;
            var line = actual
                ? Loc.Tr($"Автозапуск включён: HKCU\\{AutoStart.RunKeyPath}\\{AutoStart.ValueName} = {AutoStart.CommandFor(_agentPath)}")
                : Loc.Tr("Автозапуск выключен: значение в HKCU Run удалено.");
            Log(line);
            LogS(line);
        }
        catch (Exception ex)
        {
            Log(Loc.Tr("[ОШИБКА] автозапуск: ") + ex.Message);
            LogS(Loc.Tr("[ОШИБКА] автозапуск: ") + ex.Message);
            var actual = AutoStart.IsEnabled(_agentPath);
            _chkAutoStart.Checked = actual;
            _trayAutoStart.Checked = actual;
        }
    }

    private void UpdateMaintenanceReminder()
    {
        var reminder = MaintenanceReminder.Evaluate(_settings.LastMaintenanceUtc,
            _settings.InstalledUtc ?? DateTime.UtcNow, DateTime.UtcNow, _settings.ReminderDays);
        _lblMaintWarning.Visible = reminder.ShouldRemind;
        if (!reminder.ShouldRemind) return;
        var text = reminder.Text;
        _lblMaintWarning.Text = char.ToUpperInvariant(text[0]) + text[1..];
    }

    private void ShowReminderBalloonIfDue()
    {
        var reminder = MaintenanceReminder.Evaluate(_settings.LastMaintenanceUtc,
            _settings.InstalledUtc ?? DateTime.UtcNow, DateTime.UtcNow, _settings.ReminderDays);
        if (!reminder.ShouldRemind) return;
        try
        {
            _tray.ShowBalloonTip(10_000, Loc.Tr("OptiBox: пора обслужиться"), reminder.Text, ToolTipIcon.Info);
        }
        catch { /* policy */ }
    }

    private void NoteMaintenanceDone(string what) => OnUi(() =>
    {
        _settings.LastMaintenanceUtc = DateTime.UtcNow;
        SaveSettings();
        UpdateMaintenanceReminder();
        Log(Loc.Tr($"Обслуживание выполнено ({what}); напоминание сброшено."));
    });

    // ---------------- Dashboard page ----------------

    private Panel BuildDashboardPage()
    {
        var page = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Bg, Padding = new Padding(4, 2, 4, 2) };

        var headRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 0, 0, 10),
        };
        headRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        headRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = UiTheme.StyleHeading(new Label
        {
            Text = Loc.Tr("Состояние системы"),
            AutoSize = true,
            UseMnemonic = false,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(6, 0, 0, 5),
        });
        headRow.Controls.Add(title, 0, 0);
        var btnRefresh = MakeAction(Loc.Tr("Обновить состояние"), accent: false, icon: WcIconKind.Refresh);
        btnRefresh.Click += (_, _) => RunWithUi(RefreshDashboard);
        btnRefresh.Anchor = AnchorStyles.Right;
        headRow.Controls.Add(btnRefresh, 1, 0);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = UiTheme.Bg };
        UiTheme.ApplyDarkScrollbars(scroll);
        var cards = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            BackColor = UiTheme.Bg,
        };

        var cardDefs = new (string Key, Panel Target, WcIconKind Icon, string DefaultSub)[]
        {
            ("defender", _pagePrivacy!, WcIconKind.Guard, Loc.Tr("Резидентная антивирусная защита Windows Defender")),
            ("tamper", _pagePrivacy!, WcIconKind.Privacy, Loc.Tr("Tamper Protection: блокировка несанкционированных изменений")),
            ("telemetry", _pagePrivacy!, WcIconKind.Diagnostics, Loc.Tr("Активные задачи сбора телеметрии в планировщике")),
            ("guard", _pagePrivacy!, WcIconKind.Browser, Loc.Tr("Политика BlockExternalExtensions для браузеров")),
            ("restore", _pageRestore!, WcIconKind.Restore, Loc.Tr("Последняя точка восстановления системы")),
            ("journal", _pageJournal!, WcIconKind.Journal, Loc.Tr("Зашифрованные сессии изменений с возможностью отката")),
            ("health", _pageDiag!, WcIconKind.Check, Loc.Tr("Целостность журнала и защита исполняемого файла")),
            ("reboot", _pageDiag!, WcIconKind.Warning, Loc.Tr("Ожидание перезапуска для применения обновлений")),
        };

        foreach (var def in cardDefs)
        {
            var card = new UiStatusCard(CaptionFor(def.Key), def.Icon, def.DefaultSub)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(6),
            };
            var target = def.Target;
            card.Click += (_, _) => NavigateTo(target);
            _cards[def.Key] = card;
        }
        var currentColumns = 0;
        var currentHeight = 0;
        void FitCards()
        {
            var dpi = scroll.DeviceDpi / 96.0;
            var columns = Math.Clamp((int)(scroll.ClientSize.Width / (326 * dpi)), 1, 3);
            var height = (int)Math.Round(116 * dpi);
            if (currentColumns == columns && currentHeight == height) return;
            currentColumns = columns;
            currentHeight = height;
            cards.SuspendLayout();
            cards.Controls.Clear();
            cards.ColumnStyles.Clear();
            cards.RowStyles.Clear();
            cards.ColumnCount = columns;
            cards.RowCount = (cardDefs.Length + columns - 1) / columns;
            for (var c = 0; c < columns; c++) cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
            for (var r = 0; r < cards.RowCount; r++) cards.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            cards.Height = cards.RowCount * height;
            for (var i = 0; i < cardDefs.Length; i++) cards.Controls.Add(_cards[cardDefs[i].Key], i % columns, i / columns);
            cards.ResumeLayout();
        }
        scroll.Controls.Add(cards);
        scroll.Controls.Add(BuildStorageOverview());
        scroll.Controls.Add(BuildTelemetryKpiRow());
        scroll.ClientSizeChanged += (_, _) => FitCards();
        scroll.VisibleChanged += (_, _) =>
        {
            if (scroll.Visible) { FitCards(); RefreshDashboardTelemetry(); _dashTimer.Start(); }
            else _dashTimer.Stop();
        };
        _dashTimer.Tick += (_, _) =>
        {
            if (_pageDashboard is { Visible: true }) RefreshDashboardTelemetry();
            else _dashTimer.Stop();
        };
        FitCards();

        _lblJournalWarning.Margin = new Padding(6, 4, 6, 2);
        _lblJournalWarning.Dock = DockStyle.Bottom;
        _lblJournalWarning.Click += (_, _) => NavigateTo(_pageDiag!);

        _lblRebootWarning.Margin = new Padding(6, 4, 6, 2);
        _lblRebootWarning.Dock = DockStyle.Bottom;
        _lblRebootWarning.Click += (_, _) => NavigateTo(_pageDiag!);

        _lblMaintWarning.Margin = new Padding(6, 4, 6, 2);
        _lblMaintWarning.Dock = DockStyle.Bottom;
        _lblMaintWarning.Click += (_, _) => NavigateTo(_pageMaintenance!);

        // Reverse dock order: fill cards, bottom alerts, top header.
        page.Controls.Add(scroll);
        page.Controls.Add(_lblJournalWarning);
        page.Controls.Add(_lblRebootWarning);
        page.Controls.Add(_lblMaintWarning);
        page.Controls.Add(headRow);
        return page;
    }

    private Control BuildTelemetryKpiRow()
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 3,
            RowCount = 1,
            Height = 196,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 0, 0, 10),
        };
        for (var i = 0; i < 3; i++) row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333f));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        (Control Card, WcRingGauge Gauge, Label Sub) MakeKpi(string title, Color color)
        {
            var card = new WcSurfaceCard
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(6, 4, 6, 4),
                Padding = new Padding(14, 12, 14, 10),
                BackColor = UiTheme.Panel,
                BorderColor = UiTheme.SubtleBorder,
            };
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                BackColor = UiTheme.Panel,
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var heading = new Label
            {
                Text = title,
                Font = UiTheme.BodyBold,
                ForeColor = UiTheme.Text,
                AutoSize = true,
                UseMnemonic = false,
                Margin = new Padding(0, 0, 0, 2),
            };
            var gauge = new WcRingGauge
            {
                Dock = DockStyle.Fill,
                BackColor = UiTheme.Panel,
                FillColor = color,
                RingStyle = WcRingStyle.Segmented360,
            };
            gauge.SetValue(0, "—");
            var sub = new Label
            {
                Text = Loc.Tr("Ожидаем снимок…"),
                Font = UiTheme.Mono,
                ForeColor = UiTheme.Muted,
                TextAlign = ContentAlignment.MiddleCenter,
                Dock = DockStyle.Fill,
                AutoSize = true,
                UseMnemonic = false,
                Margin = new Padding(0, 2, 0, 0),
            };
            layout.Controls.Add(heading, 0, 0);
            layout.Controls.Add(gauge, 0, 1);
            layout.Controls.Add(sub, 0, 2);
            card.Controls.Add(layout);
            return (card, gauge, sub);
        }

        var ram = MakeKpi(Loc.Tr("ОЗУ (RAM)"), UiTheme.Accent);
        var commit = MakeKpi(Loc.Tr("Вирт. память (Commit)"), UiTheme.Accent);
        var cpu = MakeKpi(Loc.Tr("ЦП (CPU)"), UiTheme.Success);
        _dashRamGauge = ram.Gauge; _dashRamSub = ram.Sub;
        _dashCommitGauge = commit.Gauge; _dashCommitSub = commit.Sub;
        _dashCpuGauge = cpu.Gauge; _dashCpuSub = cpu.Sub;
        row.Controls.Add(ram.Card, 0, 0);
        row.Controls.Add(commit.Card, 1, 0);
        row.Controls.Add(cpu.Card, 2, 0);
        return row;
    }

    private void RefreshDashboardTelemetry()
    {
        if (_dashSampleTask is not null || IsDisposed || Disposing) return;
        _ = SampleDashboardTelemetryAsync();
    }

    private async Task SampleDashboardTelemetryAsync()
    {
        try
        {
            _dashSampleTask = Task.Run(_dashSampler.Sample);
            var s = await _dashSampleTask;
            if (IsDisposed || Disposing) return;

            var comp = Wc.Core.Status.RamDisplayModel.RamComposition(s.UsedRamBytes, s.AvailableRamBytes, s.TotalRamBytes);
            var commitPct = Wc.Core.Status.RamDisplayModel.CommitPercent(s);
            var ramCol = comp.UsedPct >= 90 ? UiTheme.Danger : comp.UsedPct >= 85 ? UiTheme.Warning : UiTheme.Accent;
            if (_dashRamGauge is not null && comp.HasData)
            {
                _dashRamGauge.FillColor = ramCol;
                _dashRamGauge.SetValue(comp.UsedPct, $"{comp.UsedPct:F0}%");
                _dashRamSub!.Text = $"{Wc.Core.Platform.ByteSize.Format((long)Math.Min(s.UsedRamBytes, (ulong)long.MaxValue))} / {Wc.Core.Platform.ByteSize.Format((long)Math.Min(s.TotalRamBytes, (ulong)long.MaxValue))}";
            }
            if (_dashCpuGauge is not null)
            {
                var cpuPct = Wc.Core.Status.RamDisplayModel.ClampPercent(s.CpuPercent);
                _dashCpuGauge.FillColor = cpuPct >= 90 ? UiTheme.Danger : cpuPct >= 75 ? UiTheme.Warning : UiTheme.Success;
                _dashCpuGauge.SetValue(cpuPct, $"{cpuPct:F0}%");
                _dashCpuSub!.Text = s.DiskBusyPercent is { } d ? $"{Loc.Tr("Диск")} {d:F0}%" : "";
            }
            if (_dashCommitGauge is not null)
            {
                if (commitPct is { } cp)
                {
                    _dashCommitGauge.FillColor = cp >= 90 ? UiTheme.Danger : cp >= 80 ? UiTheme.Warning : UiTheme.Accent;
                    _dashCommitGauge.SetValue(cp, $"{cp:F0}%");
                    _dashCommitSub!.Text = $"{Wc.Core.Platform.ByteSize.Format((long)Math.Min(s.CommitTotalBytes, (ulong)long.MaxValue))} / {Wc.Core.Platform.ByteSize.Format((long)Math.Min(s.CommitLimitBytes, (ulong)long.MaxValue))}";
                }
                else
                {
                    _dashCommitGauge.SetValue(0, "—");
                    _dashCommitSub!.Text = Loc.Tr("н/д");
                }
            }
        }
        catch { /* next tick retries */ }
        finally { _dashSampleTask = null; }
    }

    private static string CaptionFor(string key) => key switch
    {
        "defender" => "Windows Defender",
        "tamper" => Loc.Tr("ЗАЩИТА ОТ ПОДДЕЛКИ"),
        "telemetry" => Loc.Tr("ТЕЛЕМЕТРИЯ: АКТИВНЫЕ ЗАДАЧИ"),
        "guard" => Loc.Tr("БРАУЗЕР-GUARD"),
        "restore" => Loc.Tr("ТОЧКА ВОССТАНОВЛЕНИЯ"),
        "journal" => Loc.Tr("СЕССИЙ В ЖУРНАЛЕ"),
        "health" => Loc.Tr("ЗДОРОВЬЕ ДАННЫХ И ЖУРНАЛА"),
        "reboot" => Loc.Tr("ПЕРЕЗАГРУЗКА WINDOWS"),
        _ => key,
    };

    private bool _statusInFlight;

    private void RefreshDashboard()
    {
        CheckJournalHealth();
        UpdateMaintenanceReminder();
        if (_statusInFlight) return;
        _statusInFlight = true;
        Task.Run(() => Wc.Core.Status.SystemStatusService.Read())
            .ContinueWith(t =>
            {
                _statusInFlight = false;
                if (IsDisposed) return;
                if (t.IsFaulted)
                {
                    Program.Trace($"dashboard refresh failed: {t.Exception?.GetBaseException().Message}");
                    ShowStorageVolumes(Wc.Core.Status.StorageVolume.ReadLocal());
                    return;
                }
                ApplyStatus(t.Result);
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void CheckJournalHealth()
    {
        Task.Run(() =>
        {
            var notes = new List<string>();
            try
            {
                var journal = _engine.Journal;
                var listing = journal.ListSessionsDetailed();
                if (listing.UnreadableFiles > 0)
                    notes.Add(Loc.Tr($"нечитаемых файлов журнала: {listing.UnreadableFiles}"));
                var pending = 0;
                foreach (var s in listing.Sessions.Take(50))
                    if (journal.TryLoadSessionForDisplay(s.SessionId, out var items, out _))
                        pending += items.Count(e => e.Status is "Pending");
                if (pending > 0)
                    notes.Add(Loc.Tr($"незавершённых записей: {pending} — прошлое применение прервано"));
            }
            catch (Exception ex)
            {
                notes.Add(Loc.Tr("журнал не читается: ") + ex.Message);
            }
            var binInfo = BinarySecurity.DescribeBinarySecurity(Environment.ProcessPath);
            return (notes, binInfo);
        }).ContinueWith(t =>
        {
            if (IsDisposed || t.IsFaulted) return;
            ApplyJournalHealth(t.Result.notes, t.Result.binInfo);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ApplyJournalHealth(List<string> notes, BinarySecurity.BinarySecurityInfo binInfo)
    {
        _journalIssueCount = notes.Count;
        var binHint = binInfo.InstalledInProgramFiles && binInfo.AdminOnlyWriteAcl
            ? Loc.Tr("Установлено в Program Files (ACL OK)")
            : Loc.Tr("Портативный режим — доступна установка в Program Files");

        if (notes.Count == 0)
        {
            _lblJournalWarning.Visible = false;
            _lblJournalWarning.Text = "";
            Card("health", Loc.Tr("ОК"), UiTheme.Success, Loc.Tr("НОРМА"), binHint);
            return;
        }
        var text = Loc.Tr("ВНИМАНИЕ: ") + string.Join("; ", notes) + Loc.Tr(" — нажмите, чтобы открыть диагностику и решить, нужен ли откат.");
        _lblJournalWarning.Text = text;
        _lblJournalWarning.Visible = true;
        Card("health", Loc.Tr("проблем: ") + notes.Count, UiTheme.Danger, Loc.Tr("ТРЕБУЕТСЯ ПРОВЕРКА"), string.Join("; ", notes));
        AppendLog(_logJournal, Loc.Tr("[ЖУРНАЛ] ") + string.Join("; ", notes));
    }

    private void ApplyStatus(Wc.Core.Status.SystemStatus s)
    {
        Card("defender", s.DefenderRealtime, DotByBit(s.DefenderRealtimeBit),
            s.DefenderRealtimeBit == 1 ? Loc.Tr("АКТИВНО") : s.DefenderRealtimeBit == 0 ? Loc.Tr("ОТКЛ") : "?");
        Card("tamper", s.Tamper, DotByBit(s.TamperBit),
            s.TamperBit == 1 ? Loc.Tr("ВКЛ") : s.TamperBit == 0 ? Loc.Tr("ОТКЛ") : "?");

        var telemetryDot = s.TelemetryUnreadable > 0 ? UiTheme.Warning : s.TelemetryActive == 0 ? UiTheme.Success
            : s.TelemetryActive <= 2 ? UiTheme.Warning : UiTheme.Danger;
        var telemetryVal = s.TelemetryTotal == 0
            ? (s.TelemetryUnreadable > 0 ? Loc.Tr("н/д") : Loc.Tr("нет задач"))
            : Loc.Tr($"{s.TelemetryActive} из {s.TelemetryTotal}");
        Card("telemetry", telemetryVal, telemetryDot,
            s.TelemetryUnreadable > 0 ? Loc.Tr("ТРЕБУЕТСЯ ПРОВЕРКА") : s.TelemetryActive == 0 ? Loc.Tr("ТИХО") : Loc.Tr("АКТИВНО"));

        Card("guard", s.GuardPoliciesPresent ? Loc.Tr("ВКЛЮЧЁН") : Loc.Tr("НЕ ВКЛЮЧЁН"),
            s.GuardPoliciesPresent ? UiTheme.Success : UiTheme.Muted,
            s.GuardPoliciesPresent ? Loc.Tr("ЗАЩИТА") : Loc.Tr("БАЗОВО"));

        ShowStorageVolumes(s.Volumes);

        Card("restore", s.LastRestorePoint, UiTheme.Accent, Loc.Tr("СИСТЕМА"));
        Card("journal", s.JournalSessions < 0 ? Loc.Tr("н/д") : s.JournalSessions.ToString(),
            s.JournalSessions < 0 ? UiTheme.Muted : UiTheme.Accent,
            s.JournalSessions < 0 ? Loc.Tr("Н/Д") : Loc.Tr("DPAPI"));

        Card("reboot", s.RebootPending ? Loc.Tr("ДА") : Loc.Tr("НЕТ"),
            s.RebootPending ? UiTheme.Warning : UiTheme.Success,
            s.RebootPending ? Loc.Tr("ОЖИДАЕТ") : Loc.Tr("АКТУАЛЬНО"));

        // Show the bottom reboot banner only after OptiBox itself performed a reboot-requiring change
        // in this session; the passive Windows status remains accurately displayed on the card above.
        _lblRebootWarning.Text = Loc.Tr("WINDOWS ЖДЁТ ПЕРЕЗАГРУЗКУ — изменения вступят в силу после перезапуска. Нажмите: причины в диагностике.");
        _lblRebootWarning.Visible = s.RebootPending && _sessionModifiedSystem;
        UpdateSidebarStatus();
    }

    private void Card(string key, string value, Color dot, string badge = "", string? subtitle = null)
    {
        if (_cards.TryGetValue(key, out var card))
        {
            card.Value = value;
            card.Dot = dot;
            card.Badge = badge;
            if (subtitle is not null) card.Subtitle = subtitle;
            card.AccessibleName = $"{card.Caption}: {card.Value}";
            card.AccessibleDescription = string.IsNullOrEmpty(card.Badge) ? card.Subtitle : $"{card.Badge}. {card.Subtitle}";
            card.Invalidate();
        }
    }

    private static Color DotByBit(int bit) => bit switch
    {
        1 => UiTheme.Success,
        0 => UiTheme.Danger,
        _ => UiTheme.Muted,
    };

    // ---------------- Privacy page ----------------

    private Panel BuildPrivacyPage()
    {
        var (tlp, page) = MakePage(Loc.Tr("ПРИВАТНОСТЬ И ТЕЛЕМЕТРИЯ (каталог privacy.json)"),
            Loc.Tr("План правил приватности можно посмотреть без прав администратора. Для пакета правил действуют UAC, точка восстановления, резервная копия реестра и откат из журнала."));

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = UiTheme.Bg,
            Margin = Padding.Empty,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var toolbar = BuildFilterToolbar(_privacySearch, _privacyCount, Loc.Tr("СНЯТЬ ОТМЕТКИ"), () =>
        {
            _checkedPrivacy.Clear();
            ApplyPrivacyFilter();
        }, _privacyOnlyPending);
        _privacySearch.SearchChanged += (_, _) => ApplyPrivacyFilter();
        _privacyOnlyPending.CheckedChanged += (_, _) => ApplyPrivacyFilter();
        body.Controls.Add(toolbar, 0, 0);

        _privacyList.Dock = DockStyle.Fill;
        _privacyList.ItemCheck += (_, e) =>
        {
            if (e.Index >= 0 && e.Index < _privacyVisible.Count)
            {
                var id = _privacyVisible[e.Index].Id;
                if (e.NewValue == CheckState.Checked) _checkedPrivacy.Add(id);
                else _checkedPrivacy.Remove(id);
                UpdatePrivacyCounter();
            }
        };
        _privacyList.SelectedIndexChanged += (_, _) => UpdatePrivacyDetail();
        _privacyDetail.Font = UiTheme.Small;
        _privacyDetail.WordWrap = true;
        _privacyDetail.Dock = DockStyle.Fill;
        _privacyDetail.Height = 64;
        _privacyDetail.MinimumSize = new Size(0, 56);
        _privacyDetail.Margin = new Padding(0, 6, 0, 4);
        body.RowStyles[2] = new RowStyle(SizeType.Absolute, 70);
        body.Controls.Add(_privacyList, 0, 1);
        body.Controls.Add(_privacyDetail, 0, 2);
        ApplyPrivacyFilter();
        AddToTlp(tlp, body, 1);

        _lblSafetyGate.Text = Loc.Tr("Пакет правил приватности не применяется без точки восстановления и резервной копии ключей реестра.");
        _lblSafetyGate.AutoSize = true;
        _lblSafetyGate.Margin = new Padding(4, 4, 4, 4);

        var btnProbe = MakeAction(Loc.Tr("ПРОВЕРИТЬ СТАТУСЫ"), accent: false, icon: WcIconKind.Refresh);
        btnProbe.Click += async (_, _) => await RefreshPrivacyStatesAsync();

        var btnDrift = MakeAction(Loc.Tr("ПРОВЕРИТЬ СОХРАННОСТЬ"), accent: false, icon: WcIconKind.Guard);
        btnDrift.Click += async (_, _) => await CheckPrivacyDriftAsync();

        var btnPlan = MakeAction(Loc.Tr("ПОКАЗАТЬ ПЛАН"), accent: false, icon: WcIconKind.Search);
        btnPlan.Click += (_, _) => RunWithUi(() =>
        {
            var selected = SelectedPrivacy();
            if (selected.Count == 0) { Log(Loc.Tr("Ничего не отмечено.")); return; }
            foreach (var entry in selected)
            {
                Log(Loc.Tr($"ПЛАН «{CatalogText.Title(entry)}» ({entry.Id}):"));
                foreach (var s in _engine.Plan(entry))
                    Log($"   [{s.Kind}] {s.Target} — {s.Reason}");
            }
        });

        var btnApply = MakeAction(Loc.Tr("ПРИМЕНИТЬ ОТМЕЧЕННОЕ"), accent: true, icon: WcIconKind.Play);
        btnApply.Click += (_, _) => ApplySelectedConfirmed();

        var btnRevert = MakeAction(Loc.Tr("ОТКАТИТЬ ПОСЛЕДНЮЮ СЕССИЮ"), accent: false, icon: WcIconKind.Restore);
        btnRevert.Click += (_, _) => ConfirmThenRun(Loc.Tr("Откатить изменения последней сессии (по журналу)?"), () => RevertLastSession(Log));

        var presetBox = new WcComboBox
        {
            Width = 230,
            Margin = new Padding(0, 8, 8, 3),
            Anchor = AnchorStyles.Left,
            AccessibleName = Loc.Tr("Шаблоны правил"),
        };
        presetBox.Items.AddRange([
            Loc.Tr("Шаблон: выбрать…"),
            Loc.Tr("Шаблон: Стандартная приватность (безопасно)"),
            Loc.Tr("Шаблон: Строгая приватность (без Defender)"),
            Loc.Tr("Шаблон: Починка ограничений Windows"),
        ]);
        presetBox.SelectedIndex = 0;
        presetBox.SelectedIndexChanged += (_, _) =>
        {
            var idx = presetBox.SelectedIndex;
            if (idx <= 0) return;
            _checkedPrivacy.Clear();
            foreach (var entry in _privacyEntries)
            {
                bool select = idx switch
                {
                    1 => entry.Risk == "low" && entry.Id.StartsWith("privacy.", StringComparison.Ordinal)
                         && !entry.Id.StartsWith("privacy.defender.", StringComparison.Ordinal),
                    2 => entry.Risk != "high" && !entry.Id.StartsWith("privacy.defender.", StringComparison.Ordinal)
                         && entry.Id.StartsWith("privacy.", StringComparison.Ordinal),
                    3 => entry.Id.StartsWith("repair.windows.", StringComparison.Ordinal),
                    _ => false,
                };
                if (select) _checkedPrivacy.Add(entry.Id);
            }
            ApplyPrivacyFilter();
            Log(Loc.Tr($"Выбран шаблон «{presetBox.SelectedItem}»: отмечено {_checkedPrivacy.Count} правил (изменения ещё не применены)."));
            presetBox.SelectedIndex = 0;
        };

        var actions = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 2, AutoSize = true, Dock = DockStyle.Fill, BackColor = UiTheme.Bg,
            Padding = new Padding(0, 4, 0, 0),
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        actions.RowCount = 3;
        actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        actions.Controls.Add(MakeDefenderControls(page), 0, 0);
        actions.Controls.Add(_lblSafetyGate, 0, 1);
        actions.Controls.Add(MakeButtonRow(presetBox, btnProbe, btnDrift, btnPlan, btnApply, btnRevert), 0, 2);
        void FitSafetyGate() => _lblSafetyGate.MaximumSize = new Size(Math.Max(320, actions.ClientSize.Width - 16), 0);
        actions.SizeChanged += (_, _) => FitSafetyGate();
        FitSafetyGate();
        AddToTlp(tlp, actions, 2);

        AddToTlp(tlp, _log, 3);
        return page;
    }

    private TableLayoutPanel BuildFilterToolbar(WcSearchBox search, Label counter, string clearText, Action onClear, Control? extraControl = null)
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = extraControl is null ? 3 : 4,
            RowCount = 1,
            Height = 42,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 0, 0, 8),
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360));
        if (extraControl is not null)
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

        search.Margin = new Padding(0, 2, 12, 2);
        search.Dock = DockStyle.Fill;
        search.Height = 36;
        search.MaximumSize = new Size(360, 36);
        bar.Controls.Add(search, 0, 0);

        var nextCol = 1;
        if (extraControl is not null)
        {
            extraControl.Anchor = AnchorStyles.Left;
            extraControl.Margin = new Padding(0, 0, 12, 0);
            bar.Controls.Add(extraControl, nextCol++, 0);
        }

        counter.Dock = DockStyle.Fill;
        counter.TextAlign = ContentAlignment.MiddleRight;
        counter.Margin = new Padding(6, 0, 12, 0);
        bar.Controls.Add(counter, nextCol++, 0);

        var btnClear = MakeAction(clearText, accent: false);
        btnClear.MinimumSize = new Size(124, 34);
        btnClear.Anchor = AnchorStyles.Right;
        btnClear.Margin = new Padding(0, 2, 0, 2);
        btnClear.Click += (_, _) => onClear();
        bar.Controls.Add(btnClear, nextCol, 0);

        return bar;
    }

    internal enum PrivacyLiveState { Pending, Partial, Applied, NotApplicable, Unavailable }

    internal static PrivacyLiveState ClassifyPlan(IReadOnlyList<ApplyEngine.PlannedStep> steps)
    {
        if (steps.Count == 0) return PrivacyLiveState.Pending;
        bool hasChange = false, hasSkip = false, hasRefused = false, hasNotApplicable = false;
        foreach (var s in steps)
        {
            switch (s.Kind)
            {
                case Wc.Core.Changes.ChangeKind.Change: hasChange = true; break;
                case Wc.Core.Changes.ChangeKind.Skip: hasSkip = true; break;
                case Wc.Core.Changes.ChangeKind.Refused: hasRefused = true; break;
                case Wc.Core.Changes.ChangeKind.NotApplicable: hasNotApplicable = true; break;
            }
        }
        if (hasChange) return hasSkip ? PrivacyLiveState.Partial : PrivacyLiveState.Pending;
        if (hasRefused) return PrivacyLiveState.Unavailable;
        if (hasSkip) return PrivacyLiveState.Applied;
        return hasNotApplicable ? PrivacyLiveState.NotApplicable : PrivacyLiveState.Pending;
    }

    internal static (string Text, Color Color) RiskBadge(string risk)
    {
        if (risk.Equals("high", StringComparison.OrdinalIgnoreCase)) return (Loc.Tr("ОСТОРОЖНО"), UiTheme.Danger);
        if (risk.Equals("medium", StringComparison.OrdinalIgnoreCase)) return (Loc.Tr("УМЕРЕННО"), UiTheme.Warning);
        return (Loc.Tr("БЕЗОПАСНО"), UiTheme.Accent);
    }

    private static (string Text, Color Color) PrivacyStateHint(PrivacyLiveState state) => state switch
    {
        PrivacyLiveState.Applied => (Loc.Tr("Применено"), UiTheme.Success),
        PrivacyLiveState.Partial => (Loc.Tr("Частично"), UiTheme.Warning),
        PrivacyLiveState.NotApplicable => (Loc.Tr("Не применимо"), UiTheme.Muted),
        PrivacyLiveState.Unavailable => (Loc.Tr("Недоступно"), UiTheme.Warning),
        _ => (Loc.Tr("Не применено"), UiTheme.Muted),
    };

    private async Task RefreshPrivacyStatesAsync()
    {
        if (IsDisposed || Disposing) return;
        var generation = Interlocked.Increment(ref _privacyProbeGeneration);
        var entries = _privacyEntries.ToArray();
        try
        {
            var map = await Task.Run(() =>
            {
                var dict = new Dictionary<string, PrivacyLiveState>(entries.Length, StringComparer.Ordinal);
                lock (_privacyPlanLock)
                {
                    foreach (var entry in entries)
                    {
                        try { dict[entry.Id] = ClassifyPlan(_engine.Plan(entry)); }
                        catch { dict[entry.Id] = PrivacyLiveState.Unavailable; }
                    }
                }
                return dict;
            });
            if (IsDisposed || Disposing || generation != _privacyProbeGeneration) return;
            OnUi(() =>
            {
                if (IsDisposed || Disposing || generation != _privacyProbeGeneration) return;
                _privacyStates.Clear();
                foreach (var kv in map) _privacyStates[kv.Key] = kv.Value;
                ApplyPrivacyFilter();
            });
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            Log(Loc.Tr("[ОШИБКА] ") + ex.Message);
        }
    }

    private async Task CheckPrivacyDriftAsync()
    {
        if (IsDisposed || Disposing) return;
        var entries = _privacyEntries.ToArray();
        try
        {
            var (report, map) = await Task.Run(() =>
            {
                var dict = new Dictionary<string, PrivacyLiveState>(entries.Length, StringComparer.Ordinal);
                lock (_privacyPlanLock)
                {
                    var drift = PrivacyDriftService.Check(_engine.Journal, entries, e =>
                    {
                        var steps = _engine.Plan(e);
                        dict[e.Id] = ClassifyPlan(steps);
                        return steps;
                    });
                    foreach (var e in entries)
                    {
                        if (!dict.ContainsKey(e.Id))
                        {
                            try { dict[e.Id] = ClassifyPlan(_engine.Plan(e)); }
                            catch { dict[e.Id] = PrivacyLiveState.Unavailable; }
                        }
                    }
                    return (drift, dict);
                }
            });
            if (IsDisposed || Disposing) return;
            OnUi(() =>
            {
                if (IsDisposed || Disposing) return;
                _privacyStates.Clear();
                foreach (var kv in map) _privacyStates[kv.Key] = kv.Value;

                if (report.TrackedCount == 0)
                {
                    ApplyPrivacyFilter();
                    Log(Loc.Tr("Сохранность: ранее применённых правил приватности в «Журнале» не найдено."));
                }
                else if (report.DriftedEntries.Count == 0)
                {
                    ApplyPrivacyFilter();
                    Log(Loc.Tr($"Сохранность подтверждена: все ранее применённые правила ({report.IntactCount} из {report.TrackedCount}) остаются активны."));
                }
                else
                {
                    _checkedPrivacy.Clear();
                    foreach (var d in report.DriftedEntries)
                        _checkedPrivacy.Add(d.Id);
                    ApplyPrivacyFilter();
                    Log(Loc.Tr($"Обнаружен откат настроек ({report.DriftedEntries.Count} из {report.TrackedCount} ранее применённых правил изменены и отмечены):"));
                    foreach (var d in report.DriftedEntries)
                        Log($"   [{Loc.Tr("Сброшено")}] {CatalogText.Title(d)} ({d.Id})");
                }

                if (report.UnreadableSessions > 0)
                    Log(Loc.Tr($"Предупреждение: не удалось прочитать сессий журнала: {report.UnreadableSessions}."));
            });
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            Log(Loc.Tr("[ОШИБКА] ") + ex.Message);
        }
    }

    private void ApplyPrivacyFilter()
    {
        var filter = _privacySearch.SearchText.Trim();
        var onlyPending = _privacyOnlyPending.Checked;
        _privacyVisible.Clear();
        _privacyList.BeginUpdate();
        try
        {
            _privacyList.ClearItems();
            foreach (var e in _privacyEntries)
            {
                var title = CatalogText.Title(e);
                if (filter.Length > 0
                    && !title.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !e.Id.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                bool hasState = _privacyStates.TryGetValue(e.Id, out var state);
                if (onlyPending && hasState
                    && state is PrivacyLiveState.Applied or PrivacyLiveState.NotApplicable
                    && !_checkedPrivacy.Contains(e.Id))
                    continue;
                _privacyVisible.Add(e);
                var (badgeText, badgeColor) = RiskBadge(e.Risk);
                var (hintText, hintColor) = hasState ? PrivacyStateHint(state) : (null, default);
                _privacyList.AddItem(new WcCheckListItem(title, badgeText, badgeColor, hintText, hintColor),
                    _checkedPrivacy.Contains(e.Id));
            }
        }
        finally { _privacyList.EndUpdate(); }
        UpdatePrivacyCounter();
        UpdatePrivacyDetail();
    }

    private void UpdatePrivacyDetail()
    {
        if (IsDisposed || Disposing) return;
        var idx = _privacyList.SelectedIndex;
        var entry = (uint)idx < (uint)_privacyVisible.Count ? _privacyVisible[idx] : null;
        PrivacyLiveState? st = entry is not null && _privacyStates.TryGetValue(entry.Id, out var state) ? state : null;
        _privacyDetail.Text = FormatPrivacyDetail(entry, st);
    }

    internal static string FormatPrivacyDetail(CatalogEntry? entry, PrivacyLiveState? liveState = null)
    {
        if (entry is null)
            return Loc.Tr("Выберите правило в списке выше, чтобы увидеть точные операции (реестр, службы, задачи), обоснование и источники.");

        var meta = new List<string>
        {
            CatalogText.Title(entry),
            $"ID: {entry.Id}",
            entry.RequiresAdmin ? Loc.Tr("Требуется UAC") : Loc.Tr("Без UAC"),
        };
        if (entry.RequiresReboot) meta.Add(Loc.Tr("Нужна перезагрузка"));
        if (liveState is { } st) meta.Add(PrivacyStateHint(st).Text);

        var opsPreview = entry.Payload.Take(4).Select(FormatPayloadOp).ToList();
        if (entry.Payload.Count > 4)
            opsPreview.Add(Loc.Tr($"… и ещё {entry.Payload.Count - 4}"));

        var lines = new List<string>
        {
            string.Join("  •  ", meta),
            Loc.Tr("Операции: ") + string.Join("; ", opsPreview),
            Loc.Tr($"Проверка ({entry.Verification.VerifiedAt}): {entry.Verification.Evidence}"),
        };
        if (entry.Verification.References.Count > 0)
            lines.Add(Loc.Tr("Источники: ") + string.Join("; ", entry.Verification.References));
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatPayloadOp(CatalogOp op) => op.Op switch
    {
        "registry" => $"{op.Path}\\{op.Name} -> {(op.Remove ? Loc.Tr("удалить значение") : op.Value)}",
        "service" => op.StartNow == true
            ? $"service {op.Name} -> Start"
            : $"service {op.Name} -> {op.Startup}",
        "task" => $"task {op.Path} -> {op.State}",
        "appx" => $"appx {op.Package}{(op.Deprovision ? " (deprovision)" : "")}",
        _ => op.Op,
    };

    private void UpdatePrivacyCounter() =>
        _privacyCount.Text = Loc.Tr($"показано: {_privacyVisible.Count} из {_privacyEntries.Count} · отмечено: {_checkedPrivacy.Count}");

    private List<CatalogEntry> SelectedPrivacy() => OnUi(() =>
        _privacyEntries.Where(e => _checkedPrivacy.Contains(e.Id)).ToList());

    private void ApplySelectedConfirmed()
    {
        var selected = SelectedPrivacy();
        if (selected.Count == 0) { Log(Loc.Tr("Ничего не отмечено.")); return; }

        var highRisk = selected.Where(e => string.Equals(e.Risk, "high", StringComparison.OrdinalIgnoreCase)).ToList();
        var question = highRisk.Count > 0
            ? Loc.Tr($"ВНИМАНИЕ: выбраны настройки ВЫСОКОГО РИСКА ({highRisk.Count}):\n")
              + string.Join("\n", highRisk.Select(e => " • " + CatalogText.Title(e)))
              + "\n\n"
              + Loc.Tr("Применить отмеченные настройки? Будут изменены реестр/службы/задачи Windows (точка восстановления и бэкап ключей — перед изменениями).")
            : Loc.Tr("Применить отмеченные настройки? Будут изменены реестр/службы/задачи Windows (точка восстановления и бэкап ключей — перед изменениями).");

        ConfirmThenRun(question, () => ApplySelected(selected));
    }

    private void ApplySelected(IReadOnlyList<CatalogEntry> selected)
    {

        Log(Loc.Tr($"Применение {selected.Count} настроек через брокер (один запрос UAC)..."));
        var payload = JsonSerializer.Serialize(new BrokerJobs.ApplyBatchPayload(selected.Select(e => e.Id).ToArray()));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ApplyCatalogBatch, payload));
        if (!result.Ok)
        {
            Log(Loc.Tr($"   [ОТКАЗ] {result.Error}"));
            var partial = BrokerResponse.Parse<BrokerJobs.ApplyBatchResultDto>(result.ResultJson);
            if (partial is not null)
                Log(result.Cancelled
                    ? Loc.Tr($"   остановлено по ОТМЕНЕ: применено записей {partial.Entries.Length} из {selected.Count} — они уже в журнале и откатываются «ОТКАТОМ».")
                    : Loc.Tr($"   выполнено частично: записей {partial.Entries.Length} из {selected.Count} — они уже в журнале и откатываются «ОТКАТОМ»."));
            return;
        }
        var batch = BrokerResponse.Parse<BrokerJobs.ApplyBatchResultDto>(result.ResultJson);
        if (batch is null) { Log(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        Log(Loc.Tr($"   точка восстановления: {batch.RestorePointNote}; бэкап ключей: {batch.BackupFolder ?? "—"}"));
        if (!string.IsNullOrEmpty(batch.JournalNote)) Log(Loc.Tr($"   [ВНИМАНИЕ] журнал: {batch.JournalNote}"));
        foreach (var dto in batch.Entries)
        {
            var entryOfDto = selected.FirstOrDefault(e => e.Id == dto.EntryId);
            var title = entryOfDto is null ? dto.EntryId : CatalogText.Title(entryOfDto);
            Log(Loc.Tr($"«{title}»: применено {dto.Applied}, уже было {dto.Skipped}, нет на этой системе {dto.NotApplicable}, отказано {dto.Refused}, сбои {dto.Failed}"));
            foreach (var s in dto.Steps.Where(s => s.Kind is "Change" or "Refused" or "Irreversible" || s.IsError))
                Log($"   [{s.Kind}] {s.Target} — {s.Reason}");
        }

        Log(Loc.Tr("Готово. Откат всего, что применено сейчас, — кнопкой «ОТКАТИТЬ ПОСЛЕДНЮЮ СЕССИЮ»."));
        _ = RefreshPrivacyStatesAsync();
        if (batch.Entries.Sum(e => e.Applied) > 0 &&
            batch.Entries.All(e => e.Failed == 0 && e.Refused == 0) &&
            string.IsNullOrEmpty(batch.JournalNote))
            NoteMaintenanceDone(Loc.Tr($"применено настроек: {selected.Count}"));
    }

    private void RevertLastSession(Action<string> log) => RevertSession(null, log);

    private void RevertSession(Guid? sessionId, Action<string> log)
    {
        log(sessionId is null
            ? Loc.Tr("Откат последней сессии через брокер...")
            : Loc.Tr($"Откат сессии {sessionId.Value.ToString()[..8]} через брокер..."));
        var result = sessionId is null
            ? RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RevertLastSession, "{}"))
            : RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RevertSession,
                JsonSerializer.Serialize(new BrokerJobs.RevertSessionPayload(sessionId.Value))));
        if (!result.Ok) { log(Loc.Tr($"[ОТКАЗ] {result.Error}")); return; }
        var dto = BrokerResponse.Parse<BrokerJobs.RevertResultDto>(result.ResultJson);
        if (dto is null) { log(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        foreach (var i in dto.Items)
            log($"   [{i.Outcome}] {i.Target} — {i.Detail}");
        var restored = dto.Items.Count(i => i.Outcome is "Restored" or "AlreadyRestored");
        var irreversible = dto.Items.Count(i => i.Outcome == "IrreversibleByDesign");
        var conflicts = dto.Items.Count(i => i.Outcome == "Conflict");
        var failed = dto.Items.Count(i => i.Outcome == "Failed");
        if (dto.Items.Length == 0)
            log(sessionId is null
                ? Loc.Tr("В последней сессии нечего откатывать — изменений не было.")
                : Loc.Tr("В этой сессии нечего откатывать — изменений не было."));
        else if (conflicts == 0 && failed == 0)
            log(Loc.Tr($"Откат завершён: восстановлено {restored}, конфликтов 0, ошибок 0.")
                + (irreversible > 0 ? Loc.Tr($" Необратимо (удаление приложений): {irreversible}.") : ""));
        else
            log(Loc.Tr($"Откат выполнен НЕ полностью: восстановлено {restored}, конфликтов {conflicts}, ошибок {failed}. ")
                + Loc.Tr("Строки [Conflict]/[Failed] выше показывают, что именно не откатилось и почему."));
        if (restored > 0)
            OnUi(() => Wc.Core.Customize.ShellRefresh.Apply(
                Wc.Core.Customize.CustomizeRefreshScope.ExplorerView
                | Wc.Core.Customize.CustomizeRefreshScope.TaskbarSettings
                | Wc.Core.Customize.CustomizeRefreshScope.DesktopIcons
                | Wc.Core.Customize.CustomizeRefreshScope.Theme));
        _ = RefreshPrivacyStatesAsync();
        _ = RefreshCustomizeStatesAsync();
    }

    // ---------------- Cleaning rules page ----------------

    private Panel BuildCleanPage()
    {
        var (tlp, page) = MakePage(Loc.Tr("Очистка по правилам"),
            Loc.Tr("Выберите категории файлов, запустите проверку и посмотрите список перед очисткой."));

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = UiTheme.Bg,
            Margin = Padding.Empty,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var rawGroups = _cleanRules
            .Select(r => string.IsNullOrEmpty(r.Group) ? "" : r.Group)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _cleanGroupKeys = ["", .. rawGroups.Where(g => g.Length > 0)];
        _cleanGroupFilter.Width = 220;
        _cleanGroupFilter.Items.Add(Loc.Tr("Все группы"));
        foreach (var g in _cleanGroupKeys.Skip(1))
            _cleanGroupFilter.Items.Add(CatalogText.Group(g));
        _cleanGroupFilter.SelectedIndex = 0;
        _cleanGroupFilter.SelectedIndexChanged += (_, _) => ApplyCleanFilter();
        _cleanSearch.SearchChanged += (_, _) => ApplyCleanFilter();

        var toolbar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 0, 0, 6),
        };
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _cleanSearch.Margin = new Padding(0, 2, 10, 2);
        _cleanSearch.Dock = DockStyle.Fill;
        toolbar.Controls.Add(_cleanSearch, 0, 0);

        _cleanGroupFilter.Anchor = AnchorStyles.Left;
        _cleanGroupFilter.Margin = new Padding(0, 2, 10, 2);
        toolbar.Controls.Add(_cleanGroupFilter, 1, 0);

        _cleanCount.AutoSize = true;
        _cleanCount.TextAlign = ContentAlignment.MiddleLeft;
        _cleanCount.Margin = new Padding(8, 10, 4, 3);

        var btnSelectVisible = MakeAction(Loc.Tr("ВЫБРАТЬ ВСЁ"), accent: false);
        btnSelectVisible.MinimumSize = new Size(124, 34);
        btnSelectVisible.Margin = new Padding(0, 2, 6, 2);
        btnSelectVisible.Click += (_, _) =>
        {
            foreach (var id in SelectBulkCleanRuleIds(_cleanVisible)) _checkedClean.Add(id);
            InvalidatePendingScan();
            ApplyCleanFilter();
            SaveRememberedCleanRules();
        };

        var btnClearClean = MakeAction(Loc.Tr("СНЯТЬ ВСЁ"), accent: false);
        btnClearClean.MinimumSize = new Size(110, 34);
        btnClearClean.Margin = new Padding(0, 2, 0, 2);
        btnClearClean.Click += (_, _) =>
        {
            _checkedClean.Clear();
            InvalidatePendingScan();
            ApplyCleanFilter();
            SaveRememberedCleanRules();
        };
        var selection = MakeButtonRow(btnSelectVisible, btnClearClean, _cleanCount);
        toolbar.Controls.Add(selection, 0, 1);
        toolbar.SetColumnSpan(selection, 2);

        body.Controls.Add(toolbar, 0, 0);

        _cleanList.Dock = DockStyle.Fill;
        _cleanList.ItemCheck += (_, e) =>
        {
            if (e.Index >= 0 && e.Index < _cleanVisible.Count)
            {
                var id = _cleanVisible[e.Index].Id;
                if (e.NewValue == CheckState.Checked) _checkedClean.Add(id);
                else _checkedClean.Remove(id);
                InvalidatePendingScan();
                UpdateCleanCounter();
                if (IsHandleCreated) BeginInvoke(new Action(SaveRememberedCleanRules));
            }
        };
        body.Controls.Add(_cleanList, 0, 1);
        ApplyCleanFilter();
        AddToTlp(tlp, body, 1);

        var btnScan = MakeAction(Loc.Tr("Проверить выбранное"), accent: true, icon: WcIconKind.Search);
        btnScan.Click += (_, _) => ConfirmThenRun(Loc.Tr("Просканировать отмеченные правила? (только чтение, один UAC)"), CleanScan);

        _btnShowFiles = MakeAction(Loc.Tr("Посмотреть файлы"), accent: false, icon: WcIconKind.Journal);
        _btnShowFiles.Visible = false;
        _btnShowFiles.Click += (_, _) => ShowCleanPreview();

        var btnClean = MakeAction(Loc.Tr("Очистить выбранное"), accent: false, icon: WcIconKind.Clean);
        btnClean.Click += (_, _) => ConfirmCleanExecution();

        var btnBin = MakeAction(Loc.Tr("Очистить корзину"), accent: false, icon: WcIconKind.RecycleBin);
        btnBin.Click += (_, _) => ConfirmThenRun(
            BuildEmptyRecycleBinConfirm(),
            () => EmptyRecycleBinToLog(Log2));

        _chkPermanent.Text = Loc.Tr("Мимо корзины");
        _chkPermanent.AutoSize = true;
        _chkPermanent.Margin = new Padding(8, 10, 12, 0);
        _chkPermanent.Checked = _settings.PermanentDeleteByDefault;

        var btnLog = MakeAction(Loc.Tr("Журнал очистки"), accent: false, icon: WcIconKind.Journal);
        btnLog.Click += (_, _) => ToggleCleanLog(tlp);
        _openCleanLog = () => { if (!_log2.Visible && page.Visible) ToggleCleanLog(tlp); };
        AddToTlp(tlp, MakeButtonRow(btnScan, _btnShowFiles, btnClean, _chkPermanent, btnBin, btnLog), 2);
        AddToTlp(tlp, _log2, 3);
        _log2.Visible = false;
        tlp.RowStyles[3].Height = 0;
        return page;
    }

    private void ToggleCleanLog(TableLayoutPanel layout)
    {
        var show = !_log2.Visible;
        layout.RowStyles[3].Height = show ? 112 : 0;
        _log2.Visible = show;
    }

    private void ApplyCleanFilter()
    {
        var filter = _cleanSearch.SearchText.Trim();
        var groupIdx = _cleanGroupFilter.SelectedIndex;
        var selectedGroupKey = groupIdx > 0 && groupIdx < _cleanGroupKeys.Length ? _cleanGroupKeys[groupIdx] : null;

        _cleanVisible.Clear();
        _cleanList.BeginUpdate();
        try
        {
            _cleanList.ClearItems();
            foreach (var r in _cleanRules)
            {
                if (selectedGroupKey is not null && !string.Equals(r.Group, selectedGroupKey, StringComparison.Ordinal))
                    continue;
                var groupLabel = string.IsNullOrEmpty(r.Group) ? Loc.Tr("Прочее") : CatalogText.Group(r.Group);
                var title = CatalogText.Title(r);
                if (filter.Length > 0
                    && !title.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !groupLabel.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !r.Id.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                _cleanVisible.Add(r);
                var badgeFill = r.Group switch
                {
                    "Браузеры" => UiTheme.Lavender,
                    "Медиа и графика" => UiTheme.Rose,
                    "Мессенджеры" => UiTheme.Mint,
                    "Разработка" => UiTheme.Peach,
                    "Системное обслуживание" => UiTheme.Butter,
                    "AI-приложения" => UiTheme.ActiveSection,
                    _ => UiTheme.Button,
                };
                _cleanList.AddItem(
                    new WcCheckListItem(title, groupLabel, UiTheme.Text, r.RequiresAdmin ? "UAC" : null, UiTheme.Muted)
                    {
                        BadgeFill = badgeFill,
                    },
                    _checkedClean.Contains(r.Id));
            }
        }
        finally { _cleanList.EndUpdate(); }
        UpdateCleanCounter();
    }

    private void UpdateCleanCounter() =>
        _cleanCount.Text = Loc.Tr($"показано: {_cleanVisible.Count} · отмечено: {_checkedClean.Count}");

    private void InvalidatePendingScan()
    {
        if (_cleanScanSessionId is null) return;
        _cleanScanSessionId = null;
        _lastScanDto = null;
        if (_btnShowFiles is not null) _btnShowFiles.Visible = false;
    }

    private string[] SelectedCleanRuleIds() => OnUi(() =>
        _cleanRules.Where(r => _checkedClean.Contains(r.Id)).Select(r => r.Id).ToArray());

    private static string Mb(long bytes) => Loc.Tr($"{bytes / 1024.0 / 1024.0:F1} МБ");

    private Guid? _cleanScanSessionId;
    private string[] _cleanScanRules = [];
    private string[] _cleanScanExclusions = [];
    private BrokerJobs.CleanAnalyzeResultDto? _lastScanDto;
    private Button? _btnShowFiles;
    private Action? _openCleanLog;

    private void CleanScan()
    {
        var ruleIds = SelectedCleanRuleIds();
        if (ruleIds.Length == 0) { Log2(Loc.Tr("Ничего не отмечено.")); return; }

        var exclusions = OnUi(() => _settings.Exclusions.ToArray());
        OnUi(InvalidatePendingScan);
        Log2(Loc.Tr($"Сканирование {ruleIds.Length} правил через брокер..."));
        if (exclusions.Length > 0)
            Log2(Loc.Tr($"Исключения из настроек (не будут найдены и не будут удалены): {exclusions.Length}."));
        var customRules = OnUi(() => CustomCleanRulesFor(ruleIds));
        var payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds, exclusions, customRules));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.CleanAnalyze, payload));
        if (!result.Ok)
        {
            if (result.Cancelled && result.ResultJson is not null)
                Log2(Loc.Tr("СКАНИРОВАНИЕ ОСТАНОВЛЕНО: ") + result.Error + Loc.Tr(" — ниже итог по уже проверенным правилам; остальные не сканировались."));
            else
            {
                Log2(Loc.Tr($"[ОТКАЗ] {result.Error}"));
                return;
            }
        }
        var dto = BrokerResponse.Parse<BrokerJobs.CleanAnalyzeResultDto>(result.ResultJson);
        if (dto is null) { Log2(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        _cleanScanSessionId = result.Ok && !dto.Cancelled ? dto.SessionId : null;
        _cleanScanRules = ruleIds;
        _cleanScanExclusions = exclusions;
        _lastScanDto = dto;
        OnUi(() => { if (_btnShowFiles is not null) _btnShowFiles.Visible = dto.ItemCount > 0; return 0; });
        Log2(Loc.Tr($"Найдено файлов: {dto.ItemCount} ({Mb(dto.TotalBytes)})."));
        if (dto.Truncated) Log2(Loc.Tr($"Внимание: скан остановлен на лимите {FileScanner.MaxFiles:N0} файлов — после очистки запустите ещё раз."));
        foreach (var t in (dto.RuleTotals ?? []).Take(20))
            Log2(Loc.Tr($"   {Mb(t.Bytes),10}  {CatalogText.Title(t.RuleId, t.Title)} ({t.Files} файлов)"));
        LogSkippedRules(dto);
        LogScanDiagnostics(dto);
        if (dto.ItemCount > 0)
            Log2(Loc.Tr("Выберите «Посмотреть файлы», чтобы проверить список перед очисткой."));
    }

    private void ShowCleanPreview()
    {
        if (_lastScanDto is null)
        {
            Log2(Loc.Tr("Сначала запустите проверку выбранных правил."));
            return;
        }
        using var dialog = new CleanPreviewDialog(_lastScanDto);
        dialog.ShowDialog(this);
    }

    private void ConfirmCleanExecution()
    {
        var ruleIds = SelectedCleanRuleIds();
        var exclusions = _settings.Exclusions.ToArray();
        if (_cleanScanSessionId is not { } session || _lastScanDto is not { } plan ||
            plan.Cancelled || plan.ItemCount == 0 ||
            !ruleIds.SequenceEqual(_cleanScanRules, StringComparer.Ordinal) ||
            !exclusions.SequenceEqual(_cleanScanExclusions, StringComparer.OrdinalIgnoreCase))
        {
            Log2(Loc.Tr("Сначала запустите проверку выбранных правил."));
            return;
        }
        if (_busy) return;
        var permanent = _chkPermanent.Checked;
        var elevated = GetElevatedRiskCleanRules(ruleIds, _cleanRules);
        if (permanent)
        {
            using var preview = new CleanPreviewDialog(plan, allowConfirm: true);
            if (preview.ShowDialog(this) != DialogResult.OK) return;
            if (elevated.Length > 0 && !ConfirmHomeAction(FormatElevatedRiskCleanWarning(elevated, permanent: true)))
                return;
            StartConfirmedOperation(() => CleanExecute(ruleIds, exclusions, session, permanent: true, plan.ItemCount));
            return;
        }
        var confirmText = elevated.Length > 0
            ? Loc.Tr($"Переместить в корзину все {plan.ItemCount:N0} файлов из проверенного плана?")
              + Environment.NewLine + Environment.NewLine
              + FormatElevatedRiskCleanWarning(elevated, permanent: false)
            : Loc.Tr($"Переместить в корзину все {plan.ItemCount:N0} файлов из проверенного плана?");
        ConfirmThenRun(confirmText,
            () => CleanExecute(ruleIds, exclusions, session, permanent: false, plan.ItemCount));
    }

    private void CleanExecute(string[] ruleIds, string[] exclusions, Guid session, bool permanent, int expectedItemCount = 0)
    {
        if (!OnUi(() => _cleanScanSessionId == session &&
                       exclusions.SequenceEqual(_settings.Exclusions, StringComparer.OrdinalIgnoreCase)))
        {
            Log2(Loc.Tr("Запустите проверку ещё раз."));
            return;
        }
        Log2(Loc.Tr($"Очистка через брокер по показанному плану ({(permanent ? Loc.Tr("мимо корзины") : Loc.Tr("в корзину"))})..."));
        var payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(ruleIds,
            permanent ? "Permanent" : "Recycle", session, Exclusions: exclusions,
            IncludeFullPathsInAudit: _settings.IncludeFullPathsInAudit,
            ExpectedItemCount: expectedItemCount,
            CustomRules: OnUi(() => CustomCleanRulesFor(ruleIds))));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.CleanExecute, payload));
        if (!result.Ok && result.ResultJson is null)
        {
            Log2(Loc.Tr($"[ОТКАЗ] {result.Error}"));
            return;
        }
        if (!result.Ok)
            Log2((result.Cancelled ? Loc.Tr("ОЧИСТКА ОСТАНОВЛЕНА: ") : Loc.Tr("[ОШИБКА] "))
                + result.Error + Loc.Tr(" — ниже итог по уже обработанному."));
        var receipt = BrokerResponse.Parse<BrokerJobs.CleanExecuteResultDto>(result.ResultJson);
        if (receipt is null) { Log2(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        _cleanScanSessionId = null;
        _lastScanDto = null;
        OnUi(() => { if (_btnShowFiles is not null) _btnShowFiles.Visible = false; return 0; });
        LogCleanReceipt(receipt, permanent);
        Log2(Loc.Tr("Для повторной очистки запустите проверку ещё раз."));
        if (result.Ok && receipt.Deleted > 0 && receipt.Failed == 0 && receipt.Cancelled == 0)
            NoteMaintenanceDone(permanent
                ? Loc.Tr($"очистка: {Mb(receipt.FreedBytes)}")
                : Loc.Tr($"в корзину: {Mb(receipt.RecycledBytes)}"));
    }

    private void LogScanDiagnostics(BrokerJobs.CleanAnalyzeResultDto dto)
    {
        if (dto.RejectedPaths is { Length: > 0 })
        {
            const string transientSuffix = " (file identity unavailable)";
            var policyRejections = dto.RejectedPaths.Where(p => !p.EndsWith(transientSuffix, StringComparison.Ordinal)).ToArray();
            var transientSkips = dto.RejectedPaths.Where(p => p.EndsWith(transientSuffix, StringComparison.Ordinal)).ToArray();
            if (policyRejections.Length > 0)
            {
                Log2(Loc.Tr("Отклонено политикой безопасности (эти пути не сканировались):"));
                foreach (var r in policyRejections.Take(20))
                    Log2(Loc.Tr($"   [ОТКАЗ] {r}"));
            }
            if (transientSkips.Length > 0)
            {
                Log2(Loc.Tr($"Пропущено при сканировании (блокировка, ссылка или изменение файла): {transientSkips.Length}"));
            }
        }
        if (dto.MissingPaths is { Length: > 0 })
            Log2(Loc.Tr($"Не найдено путей: {dto.MissingPaths.Length} (нормально для отсутствующих профилей/приложений)."));
    }

    private void LogSkippedRules(BrokerJobs.CleanAnalyzeResultDto dto)
    {
        if (dto.SkippedRules is { Length: > 0 })
        {
            Log2(Loc.Tr("Пропущено, потому что программа сейчас запущена (закройте её и повторите; у Edge/Chrome проверьте фоновый режим в трее):"));
            foreach (var s in dto.SkippedRules) Log2($"   {s}");
        }
    }

    private void LogCleanReceipt(BrokerJobs.CleanExecuteResultDto dto, bool permanent) =>
        LogCleanReceiptTo(Log2, dto, permanent);

    private static void LogCleanReceiptTo(Action<string> writeLog, BrokerJobs.CleanExecuteResultDto dto, bool permanent)
    {
        if (!string.IsNullOrEmpty(dto.RestorePointNote)) writeLog(Loc.Tr($"Точка восстановления: {dto.RestorePointNote}."));
        if (dto.Cancelled > 0) writeLog(dto.TimedOut
            ? Loc.Tr($"Остановлено по таймауту агента: {dto.Cancelled} файлов не тронуты и остались на месте.")
            : Loc.Tr($"Остановлено по ОТМЕНЕ: {dto.Cancelled} файлов не тронуты и остались на месте."));
        writeLog(permanent
            ? Loc.Tr($"Удалено навсегда: {Mb(dto.FreedBytes)} ({dto.Deleted} файлов). Пропущено (заняты/изменились/нет доступа): {dto.Skipped}, сбои: {dto.Failed}.")
            : Loc.Tr($"Перемещено в корзину: {Mb(dto.RecycledBytes)} ({dto.Deleted} файлов) — место освободится после очистки корзины. Пропущено: {dto.Skipped}, сбои: {dto.Failed}."));
        if (dto.AuditSkipped > 0)
            writeLog(Loc.Tr($"Пропущено из-за недоступности аудита (файлы не удалялись): {dto.AuditSkipped}."));
        if (dto.AuditWriteFailures > 0)
            writeLog(Loc.Tr($"Не записано в аудит: {dto.AuditWriteFailures}."));
        if (dto.ObservedFreeSpaceDeltaBytes is { } delta && delta != 0)
        {
            var sign = delta > 0 ? "+" : "-";
            writeLog(Loc.Tr($"Наблюдаемое изменение свободного места на диске: {sign}{ByteSize.Format(delta > 0 ? delta : (delta == long.MinValue ? long.MaxValue : -delta))}."));
        }
        foreach (var i in dto.ItemsPreview.Where(i => !i.Outcome.StartsWith("Deleted", StringComparison.Ordinal)
                                                      && i.Outcome != "SkippedLocked").Take(15))
            writeLog($"   [{i.Outcome}] {i.Path} — {i.Detail}");
    }

    private void Log2(string text) => OnUi(() =>
    {
        _openCleanLog?.Invoke();
        AppendLog(_log2, text);
        return 0;
    });

    // ---------------- Journal page ----------------

    private Panel BuildJournalPage()
    {
        var (tlp, page) = MakePage(Loc.Tr("ЖУРНАЛ ИЗМЕНЕНИЙ И ОТКАТ"),
            Loc.Tr("Каждая операция записана в DPAPI-журнал до изменения (before/after). Откат перечитывает живое состояние: чужие новые значения не затираются (conflict)."));

        _journalList.SelectedIndexChanged += (_, _) => ShowSelectedSessionDetails();
        AddToTlp(tlp, _journalList, 1);

        var btnRefresh = MakeAction(Loc.Tr("ОБНОВИТЬ"), accent: false, icon: WcIconKind.Refresh);
        btnRefresh.Click += (_, _) => RefreshJournalListAsync();

        var btnRevertSel = MakeAction(Loc.Tr("ОТКАТИТЬ ВЫБРАННУЮ"), accent: true, icon: WcIconKind.Restore);
        btnRevertSel.Click += (_, _) =>
        {
            var session = SelectedJournalSession();
            if (session is null)
            {
                AppendLog(_logJournal, Loc.Tr("Сначала выберите сессию в списке."));
                return;
            }
            var s = session.Value;
            ConfirmThenRun(Loc.Tr($"Откатить сессию {s.SessionId.ToString()[..8]} от {s.StartedUtc:yyyy-MM-dd HH:mm} ") +
                           Loc.Tr($"({s.EntryCount} записей)?") + Environment.NewLine + Environment.NewLine +
                           Loc.Tr("Откат идёт по журналу: чужие новые значения не затираются (conflict), ") +
                           Loc.Tr("более новые сессии не затрагиваются."),
                () =>
                {
                    RevertSession(s.SessionId, t => AppendLog(_logJournal, t));
                    OnUi(() => { RefreshJournalListAsync(); return 0; });
                });
        };

        var btnRevert = MakeAction(Loc.Tr("ОТКАТИТЬ ПОСЛЕДНЮЮ СЕССИЮ"), accent: false, icon: WcIconKind.Restore);
        btnRevert.Click += (_, _) => ConfirmThenRun(Loc.Tr("Откатить изменения последней сессии (по журналу)?"),
            () =>
            {
                RevertLastSession(t => AppendLog(_logJournal, t));
                OnUi(() => { RefreshJournalListAsync(); return 0; });
            });

        var journalButtons = MakeButtonRow(btnRefresh, btnRevertSel, btnRevert);
        foreach (var extra in BuildProofJournalButtons()) journalButtons.Controls.Add(extra);
        AddToTlp(tlp, journalButtons, 2);
        AddToTlp(tlp, _logJournal, 3);
        return page;
    }

    private void RefreshJournalListAsync()
    {
        var seq = Interlocked.Increment(ref _journalLoadSeq);
        Task.Run(() => _engine.Journal.ListSessionsDetailed()).ContinueWith(t =>
        {
            if (IsDisposed || seq != _journalLoadSeq) return;
            if (t.IsFaulted)
            {
                AppendLog(_logJournal, Loc.Tr("[ОШИБКА] журнал не прочитан: ")
                    + t.Exception?.GetBaseException().Message);
                return;
            }
            var listing = t.Result;
            _journalList.BeginUpdate();
            try
            {
                _journalList.Items.Clear();
                _journalSessions.Clear();
                if (listing.UnreadableFiles > 0)
                    AppendLog(_logJournal,
                        Loc.Tr($"[ВНИМАНИЕ] нечитаемых файлов журнала: {listing.UnreadableFiles} — откат может быть отказан, разберите файлы вручную."));
                if (listing.Sessions.Count == 0)
                {
                    _journalList.Items.Add(Loc.Tr("(журнал пуст — ещё ничего не применялось)"));
                    return;
                }
                foreach (var s in listing.Sessions)
                {
                    _journalSessions.Add(s);
                    _journalList.Items.Add(Loc.Tr($"{s.StartedUtc:yyyy-MM-dd HH:mm:ss}  сессия {s.SessionId.ToString()[..8]}  записей: {s.EntryCount}"));
                }
            }
            finally { _journalList.EndUpdate(); }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private (Guid SessionId, DateTime StartedUtc, int EntryCount)? SelectedJournalSession()
    {
        var i = _journalList.SelectedIndex;
        if (i < 0 || i >= _journalSessions.Count) return null;
        return _journalSessions[i];
    }

    private void ShowSelectedSessionDetails()
    {
        var session = SelectedJournalSession();
        if (session is null) return;
        var s = session.Value;
        AppendLog(_logJournal, Loc.Tr($"--- сессия {s.SessionId} от {s.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}: {s.EntryCount} записей ---"));
        if (!_engine.Journal.TryLoadSessionForDisplay(s.SessionId, out var items, out var reason))
        {
            AppendLog(_logJournal, Loc.Tr("не читается: ") + (reason ?? Loc.Tr("причина неизвестна")));
            return;
        }
        foreach (var e in items.Take(100))
            AppendLog(_logJournal, $"   [{e.Status}] {e.OpType} {e.Target}" + (string.IsNullOrWhiteSpace(e.Intent) ? "" : $" — {e.Intent}"));
        if (items.Count > 100) AppendLog(_logJournal, Loc.Tr($"   ... ещё {items.Count - 100} записей (показаны первые 100)"));
    }

    // ---------------- Settings page (P0-1) ----------------

    private static readonly int[] ReminderChoices = [0, 3, 7, 14, 30];
    private static readonly string[] ReminderLabels =
        [Loc.Tr("не напоминать"), Loc.Tr("каждые 3 дня"), Loc.Tr("каждую неделю"), Loc.Tr("каждые 14 дней"), Loc.Tr("каждые 30 дней")];

    private static readonly UiLanguage[] LanguageChoices = [UiLanguage.Russian, UiLanguage.English];

    private Panel BuildSettingsPage()
    {
        var (tlp, page) = MakePage(Loc.Tr("НАСТРОЙКИ (settings.json в папке данных)"),
            Loc.Tr("Исключения защищают пути от очистки: движок пропускает их и при просмотре, и при удалении. Здесь же — трей, автозапуск и напоминание об обслуживании. Настройки локальные, в сеть ничего не уходит."));

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = UiTheme.Bg,
            Margin = Padding.Empty,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Top card: behavior, language, reminder, binary protection status.
        var prefsCard = new WcSurfaceCard
        {
            Dock = DockStyle.Fill,
            LeftAccentColor = UiTheme.Accent,
            Padding = new Padding(18, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        var prefsStack = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };

        prefsStack.Controls.Add(new Label
        {
            Text = Loc.Tr("Поведение приложения"),
            Font = UiTheme.SectionHeading,
            ForeColor = UiTheme.Text,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8),
        });

        _chkPermanentDefault.Text = Loc.Tr("По умолчанию удалять мимо корзины (галочка «Мимо корзины» на странице очистки)");
        _chkPermanentDefault.Margin = new Padding(0, 3, 0, 3);
        _chkPermanentDefault.Checked = _settings.PermanentDeleteByDefault;
        _chkPermanentDefault.CheckedChanged += (_, _) =>
        {
            if (_syncingPermanentDefault) return;
            _syncingPermanentDefault = true;
            try
            {
                _settings.PermanentDeleteByDefault = _chkPermanentDefault.Checked;
                _chkPermanent.Checked = _settings.PermanentDeleteByDefault;
                _quickPermanent.Checked = _settings.PermanentDeleteByDefault;
                SaveSettings();
            }
            finally { _syncingPermanentDefault = false; }
        };
        prefsStack.Controls.Add(_chkPermanentDefault);

        _chkAuditFullPaths.Text = Loc.Tr("Записывать полные пути удалённых файлов в журнал аудита (хранятся открытым текстом; для диагностики)");
        _chkAuditFullPaths.Margin = new Padding(0, 3, 0, 3);
        _chkAuditFullPaths.Checked = _settings.IncludeFullPathsInAudit;
        _chkAuditFullPaths.Visible = _settings.AdvancedMode;
        _chkAuditFullPaths.CheckedChanged += (_, _) =>
        {
            _settings.IncludeFullPathsInAudit = _chkAuditFullPaths.Checked;
            SaveSettings();
        };
        prefsStack.Controls.Add(_chkAuditFullPaths);

        _chkTray.Text = Loc.Tr("Сворачивать окно в трей при закрытии (выход — в меню значка)");
        _chkTray.Margin = new Padding(0, 3, 0, 3);
        _chkTray.Checked = _settings.MinimizeToTray;
        _chkTray.CheckedChanged += (_, _) =>
        {
            _settings.MinimizeToTray = _chkTray.Checked;
            SaveSettings();
            LogS(_chkTray.Checked
                ? Loc.Tr("закрытие окна теперь сворачивает OptiBox в трей")
                : Loc.Tr("закрытие окна теперь завершает приложение"));
        };
        prefsStack.Controls.Add(_chkTray);

        _chkWidget.Text = Loc.Tr("Показывать виджет нагрузки (OptiBox Pulse: ОЗУ, ЦП, диск)");
        _chkWidget.Margin = new Padding(0, 3, 0, 3);
        _chkWidget.Checked = _settings.Widget.Enabled;
        _chkWidget.CheckedChanged += (_, _) => SetWidgetEnabled(_chkWidget.Checked);
        prefsStack.Controls.Add(_chkWidget);
        _cmbWidgetMode.Width = 180;
        _cmbWidgetMode.AccessibleName = Loc.Tr("Размер виджета");
        _cmbWidgetMode.Items.AddRange([Loc.Tr("Мини"), Loc.Tr("Компактный"), Loc.Tr("Расширенный")]);
        _cmbWidgetMode.SelectedIndex = _settings.Widget.Mode switch { "mini" => 0, "expanded" => 2, _ => 1 };
        _cmbWidgetMode.SelectedIndexChanged += (_, _) =>
        {
            _settings.Widget.Mode = _cmbWidgetMode.SelectedIndex switch { 0 => "mini", 2 => "expanded", _ => "compact" };
            SaveSettings();
            _widget?.ApplyMode(_settings.Widget.Mode);
        };
        var widgetRow = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.LeftToRight,
            BackColor = UiTheme.Panel, Margin = new Padding(0, 2, 0, 4), WrapContents = true,
        };
        widgetRow.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Размер виджета:"), AutoSize = true, Margin = new Padding(0, 7, 8, 0) }, 0, 0));
        widgetRow.Controls.Add(_cmbWidgetMode);
        _cmbWidgetOpacity.Width = 90;
        _cmbWidgetOpacity.AccessibleName = Loc.Tr("Прозрачность виджета, %");
        foreach (var p in new[] { 60, 75, 85, 92, 100 }) _cmbWidgetOpacity.Items.Add(p);
        _cmbWidgetOpacity.SelectedItem = new[] { 60, 75, 85, 92, 100 }.FirstOrDefault(p => p >= _settings.Widget.Opacity, 100);
        _cmbWidgetOpacity.SelectedIndexChanged += (_, _) =>
        {
            if (_cmbWidgetOpacity.SelectedItem is not int p) return;
            _settings.Widget.Opacity = p;
            SaveSettings();
            _widget?.ApplySettings(_settings.Widget);
        };
        widgetRow.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Прозрачность:"), AutoSize = true, Margin = new Padding(12, 7, 8, 0) }, 0, 0));
        widgetRow.Controls.Add(_cmbWidgetOpacity);
        _cmbWidgetHotkey.Width = 130;
        _cmbWidgetHotkey.AccessibleName = Loc.Tr("Горячая клавиша виджета");
        foreach (var h in Wc.Core.Status.WidgetHotkeys.Choices) _cmbWidgetHotkey.Items.Add(h == Wc.Core.Status.WidgetHotkeys.None ? Loc.Tr("Нет") : h);
        _cmbWidgetHotkey.SelectedIndex = Math.Max(0, Wc.Core.Status.WidgetHotkeys.Choices.ToList().IndexOf(Wc.Core.Status.WidgetHotkeys.Normalize(_settings.Widget.Hotkey)));
        _cmbWidgetHotkey.SelectedIndexChanged += (_, _) =>
        {
            var idx = _cmbWidgetHotkey.SelectedIndex;
            if ((uint)idx >= (uint)Wc.Core.Status.WidgetHotkeys.Choices.Count) return;
            _settings.Widget.Hotkey = Wc.Core.Status.WidgetHotkeys.Choices[idx];
            SaveSettings();
            _widget?.ApplySettings(_settings.Widget);
        };
        widgetRow.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Клавиша:"), AutoSize = true, Margin = new Padding(12, 7, 8, 0) }, 0, 0));
        widgetRow.Controls.Add(_cmbWidgetHotkey);
        _chkWidgetTopMost.Text = Loc.Tr("Поверх всех окон");
        _chkWidgetTopMost.AutoSize = true;
        _chkWidgetTopMost.Margin = new Padding(12, 5, 0, 0);
        _chkWidgetTopMost.Checked = _settings.Widget.TopMost;
        _chkWidgetTopMost.CheckedChanged += (_, _) =>
        {
            _settings.Widget.TopMost = _chkWidgetTopMost.Checked;
            SaveSettings();
            _widget?.ApplySettings(_settings.Widget);
        };
        widgetRow.Controls.Add(_chkWidgetTopMost);
        _chkWidgetFullscreen.Text = Loc.Tr("Скрывать в полноэкранных приложениях");
        _chkWidgetFullscreen.AutoSize = true;
        _chkWidgetFullscreen.Margin = new Padding(12, 5, 0, 0);
        _chkWidgetFullscreen.Checked = _settings.Widget.HideFullscreen;
        _chkWidgetFullscreen.CheckedChanged += (_, _) =>
        {
            _settings.Widget.HideFullscreen = _chkWidgetFullscreen.Checked;
            SaveSettings();
            _widget?.ApplySettings(_settings.Widget);
        };
        widgetRow.Controls.Add(_chkWidgetFullscreen);
        prefsStack.Controls.Add(widgetRow);

        _chkAutoStart.Text = Loc.Tr("Запускать с Windows");
        _chkAutoStart.Margin = new Padding(0, 3, 0, 3);
        _chkAutoStart.Checked = AutoStart.IsEnabled(_agentPath);
        _chkAutoStart.CheckedChanged += (_, _) =>
        {
            if (_chkAutoStart.Checked != AutoStart.IsEnabled(_agentPath)) SetAutoStart(_chkAutoStart.Checked);
        };
        prefsStack.Controls.Add(_chkAutoStart);

        var picksGrid = new TableLayoutPanel
        {
            AutoSize = true,
            ColumnCount = 3,
            RowCount = 2,
            BackColor = UiTheme.Panel,
            Margin = new Padding(0, 6, 0, 4),
        };
        picksGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        picksGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        picksGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        picksGrid.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Напоминать об обслуживании:"),
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 12, 6),
        }, 0, 0), 0, 0);
        _cmbReminder.Width = 200;
        foreach (var label in ReminderLabels) _cmbReminder.Items.Add(label);
        var currentIndex = Array.IndexOf(ReminderChoices, MaintenanceReminder.NormalizeDays(_settings.ReminderDays));
        _cmbReminder.SelectedIndex = currentIndex >= 0 ? currentIndex : Array.IndexOf(ReminderChoices, MaintenanceReminder.DefaultDays);
        _cmbReminder.SelectedIndexChanged += (_, _) =>
        {
            if (_cmbReminder.SelectedIndex < 0) return;
            _settings.ReminderDays = ReminderChoices[_cmbReminder.SelectedIndex];
            SaveSettings();
            UpdateMaintenanceReminder();
            LogS(_settings.ReminderDays == 0
                ? Loc.Tr("напоминание об обслуживании отключено")
                : Loc.Tr($"напоминание об обслуживании: каждые {_settings.ReminderDays} дн."));
        };
        picksGrid.Controls.Add(_cmbReminder, 1, 0);

        picksGrid.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Язык интерфейса:"),
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 12, 6),
        }, 0, 0), 0, 1);
        _cmbLanguage.Width = 200;
        foreach (var language in LanguageChoices) _cmbLanguage.Items.Add(Loc.Name(language));
        var languageIndex = Array.IndexOf(LanguageChoices, Loc.Parse(_settings.Language));
        _cmbLanguage.SelectedIndex = languageIndex >= 0 ? languageIndex : 0;
        _cmbLanguage.SelectedIndexChanged += (_, _) =>
        {
            if (_cmbLanguage.SelectedIndex < 0) return;
            var chosen = LanguageChoices[_cmbLanguage.SelectedIndex];
            if (Loc.Code(chosen) == _settings.Language) return;
            _settings.Language = Loc.Code(chosen);
            SaveSettings();
            LogS(Loc.Tr($"язык интерфейса: {Loc.Name(chosen)} — применится после перезапуска"));
        };
        picksGrid.Controls.Add(_cmbLanguage, 1, 1);
        picksGrid.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("применится после перезапуска"),
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = UiTheme.Small,
            Margin = new Padding(8, 6, 0, 6),
        }, 0, 0), 2, 1);
        prefsStack.Controls.Add(picksGrid);
        prefsStack.Controls.Add(BuildLanguagePackToolRow());

        var binSec = BinarySecurity.DescribeBinarySecurity(Environment.ProcessPath);
        prefsStack.Controls.Add(new Label
        {
            Text = Loc.Tr($"установка: {binSec.Summary}"),
            AutoSize = true,
            Font = UiTheme.Small,
            ForeColor = binSec.InstalledInProgramFiles && binSec.AdminOnlyWriteAcl ? UiTheme.Success : UiTheme.Warning,
            Margin = new Padding(0, 4, 0, 0),
        });
        prefsCard.Controls.Add(prefsStack);
        body.Controls.Add(prefsCard, 0, 0);

        // Bottom card: exclusions list (sized nicely with explanation above)
        var exclCard = new WcSurfaceCard
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 12, 16, 12),
            Margin = Padding.Empty,
        };
        var exclLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
        };
        exclLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        exclLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        exclLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        exclLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        exclLayout.Controls.Add(new Label
        {
            Text = Loc.Tr("Исключения очистки"),
            Font = UiTheme.SectionHeading,
            ForeColor = UiTheme.Text,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4),
        }, 0, 0);

        var exclHint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(900, 0),
            Font = UiTheme.Small,
            ForeColor = UiTheme.Muted,
            Margin = new Padding(0, 0, 0, 8),
            Text = Loc.Tr("Исключения действуют только на очистку файлов (кэши, временные файлы). Настройки реестра, службы, задачи и приложения список не ограничивает: у них своя проверка каталога."),
        };
        exclLayout.Controls.Add(exclHint, 0, 1);
        exclLayout.SizeChanged += (_, _) => exclHint.MaximumSize = new Size(Math.Max(280, exclLayout.ClientSize.Width - 10), 0);

        _settingsExclusions.Dock = DockStyle.Fill;
        _settingsExclusions.SelectionMode = SelectionMode.MultiExtended;
        exclLayout.Controls.Add(_settingsExclusions, 0, 2);
        exclCard.Controls.Add(exclLayout);
        body.Controls.Add(exclCard, 0, 1);

        _tracesCard = BuildLocalTracesCard();
        _tracesCard.Visible = _settings.AdvancedMode;
        body.Controls.Add(_tracesCard, 0, 2);
        AddToTlp(tlp, body, 1);

        var btnAddFolder = MakeAction(Loc.Tr("ДОБАВИТЬ ПАПКУ..."), accent: true, icon: WcIconKind.Apps);
        btnAddFolder.Click += (_, _) => AddExclusionFolder();
        var btnAddPath = MakeAction(Loc.Tr("ДОБАВИТЬ ПУТЬ..."), accent: false);
        btnAddPath.Click += (_, _) => AddExclusionPath();
        var btnRemove = MakeAction(Loc.Tr("УБРАТЬ ИЗ СПИСКА"), accent: false, icon: WcIconKind.RecycleBin);
        btnRemove.Click += (_, _) => RemoveSelectedExclusions();
        var btnOpenData = MakeAction(Loc.Tr("ОТКРЫТЬ ПАПКУ ДАННЫХ"), accent: false);
        btnOpenData.Click += (_, _) => OpenDataFolder();
        AddToTlp(tlp, MakeButtonRow(btnAddFolder, btnAddPath, btnRemove, btnOpenData), 2);

        AddToTlp(tlp, _logSettings, 3);
        return page;
    }

    private WcSurfaceCard BuildLocalTracesCard()
    {
        var card = new WcSurfaceCard
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 10, 16, 10),
            Margin = new Padding(0, 10, 0, 0),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            RowCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label
        {
            Text = Loc.Tr("Локальные следы OptiBox"),
            Font = UiTheme.SectionHeading,
            ForeColor = UiTheme.Text,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 3),
        }, 0, 0);
        var hint = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(920, 0),
            Font = UiTheme.Small,
            ForeColor = UiTheme.Muted,
            Margin = new Padding(0, 0, 0, 6),
            Text = Loc.Tr("Удаляются только планы сканирования, аудит удалений и диагностические логи. Журнал отката, настройки и .reg-бэкапы НЕ затрагиваются."),
        };
        layout.Controls.Add(hint, 0, 1);
        layout.SizeChanged += (_, _) => hint.MaximumSize = new Size(Math.Max(280, layout.ClientSize.Width - 10), 0);

        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            RowCount = 1,
            Height = 112,
            BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _tracesList.Dock = DockStyle.Fill;
        row.Controls.Add(_tracesList, 0, 0);

        var btnClearTraces = MakeAction(Loc.Tr("Очистить следы"), accent: false, icon: WcIconKind.Clean);
        btnClearTraces.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnClearTraces.Margin = new Padding(10, 0, 0, 0);
        btnClearTraces.Click += (_, _) =>
        {
            if (!ConfirmHomeAction(Loc.Tr("Удалить планы сканирования, аудит удалений и диагностические логи? Журнал отката, настройки и .reg-бэкапы сохранятся.")))
                return;
            var res = LocalTracesService.ClearDeletableTraces();
            LogS(Loc.Tr($"Удалено файлов следов: {res.DeletedFiles} ({ByteSize.Format(res.FreedBytes)}), ошибок: {res.FailedFiles}."));
            RefreshLocalTraces();
        };
        row.Controls.Add(btnClearTraces, 1, 0);
        layout.Controls.Add(row, 0, 2);
        card.Controls.Add(layout);
        RefreshLocalTraces();
        return card;
    }

    private void RefreshLocalTraces()
    {
        _tracesList.Items.Clear();
        foreach (var item in LocalTracesService.Inspect())
            _tracesList.Items.Add($"{item.Title} — {ByteSize.Format(item.Bytes)} ({item.Files}) · {item.Description}");
    }

    private void UpdateAdvancedSettingsVisibility(bool advanced)
    {
        _chkAuditFullPaths.Visible = advanced;
        if (_tracesCard is not null)
        {
            _tracesCard.Visible = advanced;
            if (advanced) RefreshLocalTraces();
        }
    }

    private void LogS(string text) => AppendLog(_logSettings, text);

    private void SaveSettings()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex)
        {
            LogS(Loc.Tr("[ОШИБКА] настройки не сохранены: ") + ex.Message);
        }
    }

    internal static bool IsLowRiskCleanRule(CleanRule rule) =>
        string.Equals(rule.Risk, "low", StringComparison.OrdinalIgnoreCase);

    internal static string[] SelectBulkCleanRuleIds(IEnumerable<CleanRule> visible) =>
        visible.Where(IsLowRiskCleanRule).Select(r => r.Id).Distinct(StringComparer.Ordinal).ToArray();

    internal static string[] FilterRememberedCleanRuleIds(IEnumerable<string> savedIds, IEnumerable<CleanRule> allRules)
    {
        var lowIds = allRules.Where(IsLowRiskCleanRule).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        return savedIds.Where(lowIds.Contains).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static CleanRule[] GetElevatedRiskCleanRules(IEnumerable<string> ruleIds, IEnumerable<CleanRule> allRules)
    {
        var idSet = ruleIds.ToHashSet(StringComparer.Ordinal);
        return allRules.Where(r => idSet.Contains(r.Id) && !IsLowRiskCleanRule(r)).ToArray();
    }

    internal static string FormatElevatedRiskCleanWarning(IReadOnlyList<CleanRule> elevatedRules, bool permanent)
    {
        var lines = new List<string>
        {
            permanent
                ? Loc.Tr("В план входят правила повышенного риска (удаление мимо корзины, точка восстановления эти файлы не вернёт):")
                : Loc.Tr("В план входят правила повышенного риска:")
        };
        foreach (var r in elevatedRules)
            lines.Add($"• {CatalogText.Title(r)} [{r.Risk}]");
        lines.Add("");
        lines.Add(Loc.Tr("Последствия: возможна потеря офлайн-данных, истории или длительная перекачка/пересборка кэшей и пакетов. Продолжить?"));
        return string.Join(Environment.NewLine, lines);
    }

    private void SaveRememberedCleanRules()
    {
        _settings.RememberedCleanRules = FilterRememberedCleanRuleIds(SelectedCleanRuleIds(), _cleanRules);
        SaveSettings();
    }

    private void RefreshSettingsList()
    {
        _settingsExclusions.Items.Clear();
        foreach (var path in _settings.Exclusions) _settingsExclusions.Items.Add(path);
        LogS(Loc.Tr($"исключений: {_settings.Exclusions.Length}; файл: {SettingsStore.FilePath()}"));
        if (_settings.Exclusions.Length == 0)
            LogS(Loc.Tr("список пуст — очистка работает без ограничений (как раньше)."));
    }

    private void AddExclusionFolder()
    {
        try
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = Loc.Tr("Папка, которую очистка не должна трогать"),
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false,
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            AddExclusion(dlg.SelectedPath);
        }
        catch (Exception ex) { LogS(Loc.Tr("[ОШИБКА] ") + ex.Message); }
    }

    private void AddExclusionPath()
    {
        try
        {
            var path = PromptText(Loc.Tr("Путь-исключение"),
                Loc.Tr("Полный путь к папке (например, D:\\Мои кэши). Переменные окружения не раскрываются — движок сравнивает пути как есть."));
            if (!string.IsNullOrWhiteSpace(path)) AddExclusion(path);
        }
        catch (Exception ex) { LogS(Loc.Tr("[ОШИБКА] ") + ex.Message); }
    }

    private void AddExclusion(string path)
    {
        if (_busy)
        {
            MessageBox.Show(this, Loc.Tr("Уже выполняется операция — дождитесь её завершения."),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        path = path.Trim();
        if (path.Length > 3 && (path.EndsWith('\\') || path.EndsWith('/')))
            path = path.TrimEnd('\\', '/');
        if (path.Length == 0) return;
        if (_settings.Exclusions.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            LogS(Loc.Tr("уже в списке: ") + path);
            return;
        }
        _settings.Exclusions = _settings.Exclusions.Append(path).ToArray();
        InvalidatePendingScan();
        ResetQuickPlan();
        SaveSettings();
        RefreshSettingsList();
        LogS(Loc.Tr("добавлено: ") + path);
    }

    private void RemoveSelectedExclusions()
    {
        if (_busy)
        {
            MessageBox.Show(this, Loc.Tr("Уже выполняется операция — дождитесь её завершения."),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var selected = _settingsExclusions.SelectedItems.Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0) { LogS(Loc.Tr("ничего не выбрано.")); return; }
        _settings.Exclusions = _settings.Exclusions.Where(p => !selected.Contains(p)).ToArray();
        InvalidatePendingScan();
        ResetQuickPlan();
        SaveSettings();
        RefreshSettingsList();
        LogS(Loc.Tr("удалено из списка: ") + selected.Count);
    }

    private string? PromptText(string title, string hint)
    {
        using var dlg = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ClientSize = new Size(640, 165),
            BackColor = UiTheme.Bg,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            Padding = new Padding(12),
        };
        UiTheme.ApplyTitleBar(dlg);
        var box = new TextBox
        {
            Dock = DockStyle.Top,
            Font = UiTheme.Body,
            BackColor = UiTheme.Surface,
            ForeColor = UiTheme.Text,
            BorderStyle = BorderStyle.FixedSingle,
        };
        var lbl = UiTheme.StyleMuted(new Label { Text = hint, Dock = DockStyle.Top, Height = 52 }, 0, 0);
        var ok = MakeAction(Loc.Tr("ОК"), accent: true);
        ok.DialogResult = DialogResult.OK;
        var cancel = MakeAction(Loc.Tr("ОТМЕНА"), accent: false);
        cancel.DialogResult = DialogResult.Cancel;
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 46,
            FlowDirection = FlowDirection.RightToLeft,
            BackColor = UiTheme.Bg,
        };
        row.Controls.Add(cancel);
        row.Controls.Add(ok);
        dlg.Controls.Add(box);
        dlg.Controls.Add(row);
        dlg.Controls.Add(lbl);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        return dlg.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : null;
    }

    // ---------------- Restore points (P1-4) ----------------

    private Panel BuildRestorePage()
    {
        var (tlp, page) = MakePage(Loc.Tr("ТОЧКИ ВОССТАНОВЛЕНИЯ"),
            Loc.Tr("Точки можно просматривать и создавать. Удаление из OptiBox отключено."));

        AddToTlp(tlp, _restoreList, 1);

        var btnRefresh = MakeAction(Loc.Tr("ОБНОВИТЬ СПИСОК"), accent: false, icon: WcIconKind.Refresh);
        btnRefresh.Click += (_, _) => ConfirmThenRun(
            Loc.Tr("Прочитать список точек восстановления? Потребуется подтверждение UAC."), RefreshRestoreList);

        var btnCreate = MakeAction(Loc.Tr("СОЗДАТЬ ТОЧКУ"), accent: true, icon: WcIconKind.Restore);
        btnCreate.Click += (_, _) => ConfirmThenRun(
            Loc.Tr("Создать точку восстановления сейчас? Это может занять несколько минут."),
            CreateRestorePointFromUi);

        AddToTlp(tlp, MakeButtonRow(btnRefresh, btnCreate), 2);
        AddToTlp(tlp, _logRestore, 3);

        _restoreList.Items.Add(Loc.Tr("нажмите «ОБНОВИТЬ СПИСОК», чтобы увидеть точки (одно подтверждение UAC)"));
        LogR(Loc.Tr("Точки можно просматривать и создавать. Удаление из OptiBox отключено."));
        return page;
    }

    private void RefreshRestoreList()
    {
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RestorePoints, "{}"));
        if (!result.Ok) { LogR(Loc.Tr($"[ОТКАЗ] {result.Error}")); return; }
        var dto = BrokerResponse.Parse<BrokerJobs.RestorePointsResultDto>(result.ResultJson);
        if (dto is null) { LogR(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        ApplyRestorePoints(dto.Points);
        LogR(dto.Detail);
    }

    private void CreateRestorePointFromUi()
    {
        var result = RunBroker(
            new BrokerJobRunner.JobRequest(WcCapability.CreateRestorePoint, "{}"),
            new BrokerJobRunner.JobRequest(WcCapability.RestorePoints, "{}"));
        if (!result.Ok && result.AllResults.Count == 0) { LogR(Loc.Tr($"[ОТКАЗ] {result.Error}")); return; }
        if (!result.Ok) LogR(Loc.Tr("[ОШИБКА] ") + result.Error);
        var created = BrokerResponse.ParseAt<BrokerJobs.RestorePointResultDto>(result, 0);
        var list = BrokerResponse.ParseAt<BrokerJobs.RestorePointsResultDto>(result, 1);
        if (created is null && list is null) { LogR(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        if (created is not null) LogR(Loc.Tr($"точка восстановления: {created.Result} — {created.Detail}"));
        if (list is not null) ApplyRestorePoints(list.Points);
    }

    private void ApplyRestorePoints(BrokerJobs.RestorePointDto[] points)
    {
        _restorePoints = points;
        OnUi(() =>
        {
            _restoreList.Items.Clear();
            foreach (var p in points)
            {
                var kind = p.Own ? AppInfo.Name : Loc.Tr("не наша");
                _restoreList.Items.Add(Loc.Tr($"{p.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {kind} · {p.Description ?? Loc.Tr("(без описания)")} · №{p.SequenceNumber}"));
            }
            if (points.Length == 0)
                _restoreList.Items.Add(Loc.Tr("точек нет (защита системы выключена или точки ещё не создавались)"));
        });
    }

    private void LogR(string text) => AppendLog(_logRestore, text);

    // ---------------- Diagnostics page ----------------

    private Panel BuildDiagnosticsPage()
    {
        var (tlp, page) = MakePage(Loc.Tr("ДИАГНОСТИКА И О ПРОГРАММЕ"),
            Loc.Tr($"Версия {AppInfo.Version}, сборка Windows, папка данных, журнал, точки восстановления, хвост лога. Отчёт только читает; «ПОЧИНИТЬ ЖУРНАЛ» выносит недоверенный ключ и сессии в карантин."));

        _diagText.Multiline = true;
        _diagText.ReadOnly = true;
        _diagText.ScrollBars = ScrollBars.Vertical;
        _diagText.WordWrap = true;
        _diagText.Text = Loc.Tr("Нажмите «ОБНОВИТЬ», чтобы собрать отчёт.");
        AddToTlp(tlp, _diagText, 1);

        var btnRefresh = MakeAction(Loc.Tr("ОБНОВИТЬ"), accent: true, icon: WcIconKind.Refresh);
        btnRefresh.Click += (_, _) => RefreshDiagnostics();
        var btnCopy = MakeAction(Loc.Tr("СКОПИРОВАТЬ ОТЧЁТ"), accent: false, icon: WcIconKind.Journal);
        btnCopy.Click += (_, _) => CopyDiagnostics();
        var btnOpen = MakeAction(Loc.Tr("ОТКРЫТЬ ПАПКУ ДАННЫХ"), accent: false);
        btnOpen.Click += (_, _) => OpenDataFolder();
        var btnProbe = MakeAction(Loc.Tr("ПРОВЕРИТЬ АГЕНТА (UAC)"), accent: false, icon: WcIconKind.Diagnostics);
        btnProbe.Click += (_, _) => ProbeAgent();
        var btnIntegrity = MakeAction(Loc.Tr("ЦЕЛОСТНОСТЬ ЖУРНАЛА (UAC)"), accent: false, icon: WcIconKind.Privacy);
        btnIntegrity.Click += (_, _) => StartConfirmedOperation(CheckJournalIntegrity);
        var btnRepair = MakeAction(Loc.Tr("ПОЧИНИТЬ ЖУРНАЛ (UAC)"), accent: false, icon: WcIconKind.Warning);
        btnRepair.Click += (_, _) => RepairJournalConfirmed();

        var btnReliability7 = MakeAction(Loc.Tr("Анализ сбоев за 7 дней"), accent: false, icon: WcIconKind.Diagnostics);
        btnReliability7.Click += (_, _) => { using var d = new ReliabilitySummaryDialog(); d.ShowDialog(this); };
        AddToTlp(tlp, MakeButtonRow(btnRefresh, btnCopy, btnOpen, btnProbe, btnIntegrity, btnRepair, btnReliability7), 2);
        AddToTlp(tlp, _logDiag, 3);
        return page;
    }

    private void LogD(string text) => AppendLog(_logDiag, text);

    private void RefreshDiagnostics()
    {
        _diagText.Text = Loc.Tr("Собираю отчёт (журнал, точки восстановления, логи)...");
        LogD(Loc.Tr("сбор диагностики..."));
        Task.Run(() => Wc.Core.Status.SelfCheck.Collect())
            .ContinueWith(t => OnUi(() =>
            {
                if (IsDisposed) return 0;
                if (t.IsFaulted)
                {
                    _diagText.Text = Loc.Tr("Ошибка сбора: ") + t.Exception?.GetBaseException().Message;
                    return 0;
                }
                _diagText.Text = t.Result.ToPlainText();
                LogD(Loc.Tr("отчёт собран: ") + t.Result.CollectedUtc.ToString("HH:mm:ss", Loc.Culture));
                return 0;
            }), TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void CopyDiagnostics()
    {
        try
        {
            if (_diagText.TextLength > 0) Clipboard.SetText(_diagText.Text);
            LogD(Loc.Tr("отчёт скопирован в буфер обмена"));
        }
        catch (Exception ex)
        {
            LogD(Loc.Tr("[ОШИБКА] буфер обмена недоступен: ") + ex.Message);
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            Wc.Core.Platform.SafeFileOps.EnsureSafeDirectory(WcPaths.DefaultRoot);
            Process.Start(new ProcessStartInfo(WcPaths.DefaultRoot) { UseShellExecute = true })?.Dispose();
            LogD(Loc.Tr("папка данных: ") + WcPaths.DefaultRoot);
            LogS(Loc.Tr("папка данных: ") + WcPaths.DefaultRoot);
        }
        catch (Exception ex)
        {
            LogD(Loc.Tr("[ОШИБКА] не удалось открыть папку данных: ") + ex.Message);
        }
    }

    private void CheckJournalIntegrity()
    {
        LogD(Loc.Tr("проверка целостности журнала через брокер (один UAC)..."));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.JournalIntegrity, "{}"));
        if (!result.Ok) { LogD(Loc.Tr("[ОТКАЗ] ") + result.Error); return; }
        var dto = BrokerResponse.Parse<BrokerJobs.JournalIntegrityDto>(result.ResultJson);
        if (dto is null) { LogD(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        LogD(Loc.Tr($"состояние: {dto.State} · сессий: {dto.Sessions}"));
        LogD("   " + dto.Detail);
        if (dto.QuarantineFolders.Length > 0)
            foreach (var q in dto.QuarantineFolders) LogD(Loc.Tr("   карантин: ") + q);
        if (dto.NeedsRepair)
            LogD(Loc.Tr("   Нажмите «ПОЧИНИТЬ ЖУРНАЛ (UAC)»: файлы не удаляются, а переносятся в карантин; старые сессии после этого не откатываются."));

    }

    private void RepairJournalConfirmed() => ConfirmThenRun(
        Loc.Tr("Починить целостность журнала отката?") + Environment.NewLine + Environment.NewLine +
        Loc.Tr("Что произойдёт: недоверенный ключ, индекс и ВСЕ старые сессии журнала будут ПЕРЕНЕСЕНЫ в папку ") +
        Loc.Tr("карантина (ничего не удаляется), затем создастся новый ключ и начнётся новая эпоха журнала.") +
        Environment.NewLine +
        Loc.Tr("Если у машинной папки журнала неверный владелец или права, папка будет перенесена целиком.") +
        Environment.NewLine + Environment.NewLine +
        Loc.Tr("Цена: старые сессии после этого НЕЛЬЗЯ откатить из приложения — их подписи доверять нельзя. ") +
        Loc.Tr("Файлы останутся как доказательство.") + Environment.NewLine + Environment.NewLine +
        Loc.Tr("Делайте это только если уверены, что ключ не подменял злоумышленник (например, папку данных ") +
        Loc.Tr("переносили с другого компьютера или ключ испортился). Продолжить?"),
        RepairJournalNow);

    private void RepairJournalNow()
    {
        LogD(Loc.Tr("починка журнала: перенос недоверенных файлов в карантин (один UAC)..."));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RepairJournal, "{}"));
        if (!result.Ok) { LogD(Loc.Tr("[ОТКАЗ] ") + result.Error); return; }
        var dto = BrokerResponse.Parse<BrokerJobs.RepairJournalResultDto>(result.ResultJson);
        if (dto is null) { LogD(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        LogD(dto.Repaired ? Loc.Tr("ПОЧИНКА ВЫПОЛНЕНА.")
            : dto.Before.NeedsRepair ? Loc.Tr("Починку завершить не удалось.") : Loc.Tr("Починка не выполнялась."));
        LogD(Loc.Tr("   было: ") + dto.Before.State + " — " + dto.Before.Detail);
        LogD(Loc.Tr("   стало: ") + dto.After.State + " — " + dto.After.Detail);
        LogD(Loc.Tr("   новый ключ: ") + (string.IsNullOrEmpty(dto.KeyState) ? Loc.Tr("не создавался") : dto.KeyState));
        if (dto.QuarantineFolder is { Length: > 0 } folder)
        {
            LogD(Loc.Tr("   карантин: ") + folder);
            LogD(Loc.Tr("   в нём ПРОЧТИ_МЕНЯ.txt: что перенесено, почему и что можно сделать вручную."));
        }
        LogD("   " + dto.Detail);
        if (dto.After.NeedsRepair)
            LogD(Loc.Tr("   [ВНИМАНИЕ] журнал всё ещё не в порядке — повторите проверку целостности."));
        OnUi(() =>
        {
            RefreshJournalListAsync();
            CheckJournalHealth();
            return 0;
        });
    }

    private void ProbeAgent()
    {
        var entryId = _privacyEntries.FirstOrDefault()?.Id;
        if (entryId is null) { LogD(Loc.Tr("нет записей каталога для пробы")); return; }
        ConfirmThenRun(
            Loc.Tr("Проверить связку брокер -> агент?\n\nЗапустится elevated агент (один запрос UAC) и выполнит ТОЛЬКО чтение: ") +
            Loc.Tr("план одной записи каталога, без единого изменения."),
            () =>
            {
                var payload = JsonSerializer.Serialize(new BrokerJobs.ApplyPayload(entryId));
                var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.PlanCatalogEntry, payload));
                OnUi(() =>
                {
                    AppendLog(_logDiag, result.Ok
                        ? Loc.Tr($"агент отвечает: план получен ({result.ResultJson?.Length ?? 0} символов), pid {result.ChildPid}")
                        : Loc.Tr($"[ОТКАЗ] {(result.Cancelled ? Loc.Tr("запрос UAC отклонён") : result.Error)}"));
                    return 0;
                });
            });
    }

    // ---------------- shared ----------------

    private void Log(string text) => AppendLog(_log, text);

    private void BuildProgressStrip()
    {
        var topLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = UiTheme.SubtleBorder };
        _progressStrip.Controls.Add(topLine);

        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, BackColor = UiTheme.Panel };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 280));
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));

        _progressLabel = UiTheme.StyleMuted(new Label
        {
            Text = "", Dock = DockStyle.Fill, AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
        }, 0, 0);
        _progressBar = new WcProgressBar
        {
            Dock = DockStyle.Fill,
            Style = ProgressBarStyle.Marquee,
            Margin = new Padding(10, 12, 10, 12),
        };
        _btnCancelOp = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("ОТМЕНА"), Dock = DockStyle.Fill, Margin = new Padding(4, 4, 0, 4) }, accent: false);
        _btnCancelOp.Click += (_, _) => RequestCancelOperation();

        tlp.Controls.Add(_progressLabel, 0, 0);
        tlp.Controls.Add(_progressBar, 1, 0);
        tlp.Controls.Add(_btnCancelOp, 2, 0);
        _progressStrip.Controls.Add(tlp);
        _progressTimer.Tick += (_, _) => UpdateProgressUi();
    }

    private void BeginOperationUi()
    {
        if (IsDisposed || Disposing) return;
        _operationSessionDir = null;
        _operationCancelRequested = false;
        _btnCancelOp.Enabled = true;
        _btnCancelOp.Text = Loc.Tr("ОТМЕНА");
        _progressBar.Style = ProgressBarStyle.Marquee;
        _progressLabel.Text = Loc.Tr("ожидание подтверждения UAC…");
        _progressStrip.Visible = true;
        _progressTimer.Start();
    }

    private void EndOperationUi()
    {
        if (IsDisposed || Disposing) return;
        _progressTimer.Stop();
        _progressStrip.Visible = false;
        _operationSessionDir = null;
        _operationCancelRequested = false;
    }

    private void UpdateProgressUi()
    {
        var dir = _operationSessionDir;
        if (dir is null)
        {
            SetProgressText(Loc.Tr("ожидание подтверждения UAC… (агент ещё не запущен)"), -1);
            return;
        }
        var st = ProgressFile.Read(dir);
        if (st is null)
        {
            SetProgressText(Loc.Tr("агент запускается…"), -1);
            return;
        }
        var cap = CapabilityTitle(st.Current);
        string text;
        if (st.Cancelled)
            text = Loc.Tr($"{cap}: отмена — дожидаюсь остановки…");
        else if (st.Phase.Length > 0 && st.StepTotal > 0)
            text = Loc.Tr($"{cap} · {st.Phase}: {st.StepDone} из {st.StepTotal}");
        else if (st.Phase.Length > 0)
            text = $"{cap} · {st.Phase}";
        else if (st.Current.Length > 0)
            text = Loc.Tr($"{cap} · шаг {Math.Min(st.Done + 1, st.Total)} из {st.Total}");
        else
            text = Loc.Tr("подготовка…");
        SetProgressText($"{st.Done}/{st.Total} · {text}", st.Percent);
    }

    internal event Action<string, int>? OperationProgressChanged;

    private void SetProgressText(string text, int percent)
    {
        _progressLabel.Text = text;
        _progressBar.SetProgress(percent);
        OperationProgressChanged?.Invoke(text, percent);
    }

    private void RequestCancelOperation()
    {
        _operationCancelRequested = true;
        var dir = _operationSessionDir;
        _btnCancelOp.Enabled = false;
        _btnCancelOp.Text = Loc.Tr("ОТМЕНА…");
        if (dir is not null && !ProgressFile.SessionActive(dir))
        {
            _progressLabel.Text = Loc.Tr("операция уже завершилась");
            return;
        }
        if (dir is null)
        {
            Log(Loc.Tr("Отмена запрошена. Задания не будут отправлены агенту."));
            return;
        }
        if (ProgressFile.RequestCancel(dir))
        {
            Log(Loc.Tr("ОТМЕНА: запрос отправлен агенту — он остановится на ближайшей безопасной границе."));
            _progressLabel.Text = Loc.Tr("отмена запрошена — дожидаюсь остановки…");
        }
        else
        {
            Log(Loc.Tr("[ОШИБКА] не удалось записать запрос отмены в папку сессии."));
            _btnCancelOp.Enabled = true;
            _btnCancelOp.Text = Loc.Tr("ОТМЕНА");
        }
    }

    private static string CapabilityTitle(string cap) => cap switch
    {
        nameof(WcCapability.CleanAnalyze) => Loc.Tr("сканирование мусора"),
        nameof(WcCapability.CleanExecute) => Loc.Tr("удаление мусора"),
        nameof(WcCapability.ApplyCatalogEntry) => Loc.Tr("применение настройки"),
        nameof(WcCapability.ApplyCatalogBatch) => Loc.Tr("пакет настроек"),
        nameof(WcCapability.PlanCatalogEntry) => Loc.Tr("план изменений"),
        nameof(WcCapability.RevertLastSession) => Loc.Tr("откат последней сессии"),
        nameof(WcCapability.RevertSession) => Loc.Tr("откат сессии"),
        nameof(WcCapability.ListBloatware) => Loc.Tr("список приложений"),
        nameof(WcCapability.RemoveBloatware) => Loc.Tr("удаление приложений"),
        nameof(WcCapability.CreateRestorePoint) => Loc.Tr("точка восстановления"),
        nameof(WcCapability.EmptyRecycleBin) => Loc.Tr("очистка корзины"),
        nameof(WcCapability.FlushDns) => Loc.Tr("сброс DNS"),
        nameof(WcCapability.SetStartupEntry) => Loc.Tr("автозапуск"),
        nameof(WcCapability.RestorePoints) => Loc.Tr("точки восстановления"),
        nameof(WcCapability.DeleteRestorePoint) => Loc.Tr("удаление точки"),
        nameof(WcCapability.JournalIntegrity) => Loc.Tr("проверка журнала"),
        nameof(WcCapability.RepairJournal) => Loc.Tr("починка журнала"),
        nameof(WcCapability.ComponentCleanup) => Loc.Tr("сжатие WinSxS"),
        nameof(WcCapability.EnableDefenderRealtime) or nameof(WcCapability.DisableDefenderRealtime) => "Microsoft Defender",
        nameof(WcCapability.InstallDriverUpdates) => Loc.Tr("установка драйверов"),
        nameof(WcCapability.SetDns) => Loc.Tr("настройка DNS"),
        nameof(WcCapability.EditHosts) => Loc.Tr("файл hosts"),
        nameof(WcCapability.SetStartupTask) => Loc.Tr("задача планировщика"),
        nameof(WcCapability.ApplyCustomizations) => Loc.Tr("персонализация Windows"),
        nameof(WcCapability.WslUpdate) => Loc.Tr("обновление WSL"),
        nameof(WcCapability.ForceEjectDrive) => Loc.Tr("принудительное извлечение USB"),
        nameof(WcCapability.ExportDrivers) => Loc.Tr("резервная копия драйверов"),
        nameof(WcCapability.DeleteDriverPackage) => Loc.Tr("удаление пакета драйвера"),
        nameof(WcCapability.RunOsRepair) => Loc.Tr("ремонт Windows"),
        nameof(WcCapability.SetPowerPlan) => Loc.Tr("схема питания"),
        nameof(WcCapability.SetServiceStartup) => Loc.Tr("тип запуска службы"),
        nameof(WcCapability.InstallWindowsUpdates) => Loc.Tr("установка обновлений Windows"),
        nameof(WcCapability.ConfigureWindowsUpdate) => Loc.Tr("настройка Windows Update"),
        nameof(WcCapability.SecureWipe) => Loc.Tr("безвозвратное затирание"),
        nameof(WcCapability.RestoreDriverPackage) => Loc.Tr("восстановление драйверов"),
        nameof(WcCapability.ManageOptionalFeatures) => Loc.Tr("компоненты Windows"),
        nameof(WcCapability.ApplyContextMenu) => Loc.Tr("контекстное меню"),
        nameof(WcCapability.SetUserPath) => Loc.Tr("пользовательский PATH"),
        nameof(WcCapability.SetDoh) => Loc.Tr("DNS-over-HTTPS"),
        nameof(WcCapability.ResetNetwork) => Loc.Tr("сброс сети"),
        nameof(WcCapability.ReadOptionalFeatures) => Loc.Tr("список компонентов Windows"),
        nameof(WcCapability.RunSysprep) => Loc.Tr("Sysprep (режим аудита)"),
        nameof(WcCapability.RelocateUserFolder) => Loc.Tr("перенос папки профиля"),
        nameof(WcCapability.SetDesktopWallpaper) => Loc.Tr("смена обоев"),
        _ => cap,
    };

    private void AppendLog(TextBox box, string text)
    {
        if (IsDisposed || Disposing) return;
        var line = $"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}";
        if (box.InvokeRequired)
        {
            try { if (!IsDisposed && box.IsHandleCreated) box.BeginInvoke(() => { if (!box.IsDisposed) box.AppendText(line); }); }
            catch { /* form closing */ }
        }
        else if (!box.IsDisposed)
        {
            box.AppendText(line);
        }
    }

    private T OnUi<T>(Func<T> f)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return default!;
        try { return InvokeRequired ? (T)Invoke(f) : f(); }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException && (IsDisposed || Disposing || !IsHandleCreated))
        {
            return default!;
        }
    }

    private void OnUi(Action f)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try
        {
            if (InvokeRequired) Invoke(f);
            else f();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException && (IsDisposed || Disposing || !IsHandleCreated))
        {
            // Form closed while background work completed.
        }
    }

    private BrokerResult RunBroker(params BrokerJobRunner.JobRequest[] jobs)
    {
        var result = BrokerJobRunner.RunJobs(_agentPath, jobs,
            sessionStarted: dir =>
            {
                _operationSessionDir = dir;
                if (_operationCancelRequested) ProgressFile.RequestCancel(dir);
            });
        if (result.Ok && jobs.Any(j =>
            !WcCapabilityPolicy.Categories.TryGetValue(j.Capability, out var cat)
            || cat is not (WcCapabilityCategory.ReadOnly or WcCapabilityCategory.Protective)))
        {
            _sessionModifiedSystem = true;
        }
        return result;
    }

    private void RunWithUi(Action action)
    {
        try { action(); }
        catch (Exception ex) { Log(Loc.Tr($"[ОШИБКА] {ex.Message}")); }
    }

    private void ConfirmThenRun(string question, Action action)
    {
        if (_busy)
        {
            MessageBox.Show(this, Loc.Tr("Уже выполняется операция — дождитесь её завершения."), AppInfo.Name,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var answer = MessageBox.Show(this, question, AppInfo.Name,
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer == DialogResult.Yes) StartConfirmedOperation(action);
    }

    private async void StartConfirmedOperation(Action action)
    {
        if (_busy || IsDisposed || Disposing) return;
        _busy = true;
        UseWaitCursor = true;
        BeginOperationUi();
        try
        {
            await Task.Run(action);
        }
        catch (Exception ex)
        {
            Log(Loc.Tr($"[ОШИБКА] {ex.Message}"));
        }
        finally
        {
            _busy = false;
            if (!IsDisposed && !Disposing)
            {
                EndOperationUi();
                UseWaitCursor = false;
            }
        }
    }
}
