using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;

namespace Wc.App;

/// <summary>W1 / Plan v3 S1–S2: OptiBox Pulse — non-activating always-on-top widget showing
/// two-segment RAM (used + available; cache lives inside available memory and is only explained
/// in the tooltip), Commit Charge, bar/donut styles, area history (60 s or 10 min), top-5 by
/// private bytes and click-to-open RAM consumers drill-down. Never calls Kill.</summary>
public sealed class SystemLoadWidget : Form
{
    private const int MaxHistoryPoints = 600;

    private readonly SystemLoadSampler _sampler = new();
    private Task<SystemLoadSnapshot>? _sampleTask;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolTip _toolTip = new() { InitialDelay = 400, ReshowDelay = 100, AutoPopDelay = 12000 };
    private readonly Queue<LoadHistoryPoint> _history = new();
    private readonly ThresholdAlertTracker _alerts = new();
    private SystemLoadSnapshot _snapshot = new(0, 0, 0, 0, 0, 0, 0, 0, 0, DateTime.MinValue);
    private IReadOnlyList<ProcessRow> _top = [];
    private bool _dragging;
    private Point _dragOffset;
    private Point _downPoint;
    private bool _downOnRam;
    private bool _downOnCommit;
    private bool _downOnCpu;
    private bool _hoverRam;
    private bool _hoverCommit;
    private bool _hoverCpu;
    private bool _downOnHide;
    private bool _hoverHide;
    private bool _downOnClose;
    private bool _hoverClose;
    private string _restoreMode = "compact";
    private Rectangle _ramHitRect;
    private Rectangle _commitHitRect;
    private Rectangle _cpuHitRect;
    private Rectangle _hideHitRect;
    private Rectangle _closeHitRect;
    private int _tick;
    private bool _hiddenForFullscreen;
    private bool _hideFullscreen = true;
    private string[] _hideWhitelist = [];
    private WidgetHotkey? _hotkey;
    private double _opacity = 0.92;
    private bool _showCommitBar = true;
    private string _ramStyle = "bar";
    private int _historyWindowSeconds = 60;
    private int _topSampling;
    private long _topRequestSeq;
    private WidgetSettings _widgetSettings = new();
    private RamConsumersDialog? _consumersDialog;

    private ToolStripMenuItem _styleBarItem = null!;
    private ToolStripMenuItem _styleDonutItem = null!;
    private ToolStripMenuItem _history60Item = null!;
    private ToolStripMenuItem _history600Item = null!;
    private ToolStripMenuItem _notifyItem = null!;

    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    /// <summary>Test seam for the process list provider (never runs on the UI thread).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<int, IReadOnlyList<ProcessRow>> TopProcessesProvider { get; set; } =
        max => ProcessService.List(max, ProcessSortOrder.PrivateBytes);

    internal IReadOnlyList<ProcessRow> TopProcessesSnapshot => _top;
    internal int ActiveTopSamplings => Volatile.Read(ref _topSampling);
    internal bool HasNoActivateStyle => (CreateParams.ExStyle & WS_EX_NOACTIVATE) != 0;
    internal bool HasToolWindowStyle => (CreateParams.ExStyle & WS_EX_TOOLWINDOW) != 0;
    internal int HistoryPointCount => _history.Count;
    internal IReadOnlyList<LoadHistoryPoint> WindowHistory => VisibleWindowPoints().ToArray();

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    public event Action<string>? ModeChanged;
    public event Action<int, int>? PositionChanged;
    public event Action? OpenRequested;
    public event Action? SystemRequested;
    public event Action? CloseRequested;
    public event Action<WidgetSettings>? SettingsChanged;
    public event Action<string>? HighMemoryAlert;

    public string Mode { get; private set; }
    public bool TopMostEnabled { get; private set; }
    public string HotkeyText => _hotkey?.Text ?? Loc.Tr("Нет");

    private const int HotkeyId = 0x4F42;

    public SystemLoadWidget(WidgetSettings settings)
    {
        settings = (settings ?? new WidgetSettings()).Normalized();
        _widgetSettings = settings;
        Mode = settings.Mode;
        TopMostEnabled = settings.TopMost;
        _showCommitBar = settings.ShowCommitBar;
        _ramStyle = settings.RamStyle;
        _historyWindowSeconds = settings.HistoryWindowSeconds;
        _hideWhitelist = settings.HideFullscreenWhitelist;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = UiTheme.Panel;
        TopMost = settings.TopMost;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        TabStop = true;
        AccessibleRole = AccessibleRole.Indicator;
        AccessibleName = Loc.Tr("Виджет нагрузки OptiBox Pulse");
        ApplyModeSize();
        BuildMenu();
        ContextMenuStrip = _menu;
        _timer.Tick += (_, _) => RefreshSample();
        VisibleChanged += (_, _) =>
        {
            if (Visible) { RefreshSample(); _timer.Start(); }
            else
            {
                Interlocked.Increment(ref _topRequestSeq);
                if (!_hiddenForFullscreen) _timer.Stop();
            }
        };
        DoubleClick += (_, _) => OpenRequested?.Invoke();
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        MouseLeave += (_, _) =>
        {
            var needRepaint = _hoverHide || _hoverClose || _hoverRam || _hoverCommit || _hoverCpu;
            _hoverRam = _hoverCommit = _hoverCpu = _hoverHide = _hoverClose = false;
            Cursor = Cursors.Default;
            _toolTip.SetToolTip(this, "");
            if (needRepaint) Invalidate();
        };
        ApplyTheme();
        ApplySettings(settings);
    }

    /// <summary>Synchronizes the floating widget palette whenever the main app toggles Light/Dark mode.</summary>
    internal void ApplyTheme()
    {
        BackColor = UiTheme.Panel;
        ForeColor = UiTheme.Text;
        _menu.BackColor = UiTheme.Panel;
        _menu.ForeColor = UiTheme.Text;
        _menu.Renderer = new ToolStripProfessionalRenderer(new PulseMenuColors());
        Invalidate();
    }

    private sealed class PulseMenuColors : ProfessionalColorTable
    {
        public override Color MenuBorder => UiTheme.SubtleBorder;
        public override Color MenuItemBorder => UiTheme.Accent;
        public override Color MenuItemSelected => UiTheme.ActiveSection;
        public override Color MenuStripGradientBegin => UiTheme.Panel;
        public override Color MenuStripGradientEnd => UiTheme.Panel;
        public override Color ToolStripDropDownBackground => UiTheme.Panel;
        public override Color ImageMarginGradientBegin => UiTheme.Panel;
        public override Color ImageMarginGradientMiddle => UiTheme.Panel;
        public override Color ImageMarginGradientEnd => UiTheme.Panel;
        public override Color SeparatorDark => UiTheme.SubtleBorder;
        public override Color SeparatorLight => UiTheme.Panel;
    }

    public void ApplyMode(string mode)
    {
        var next = mode is "mini" or "compact" or "expanded" ? mode : "compact";
        if (next != "mini") _restoreMode = next;
        Mode = next;
        ApplyModeSize();
        KeepWithinWorkingArea();
        if (Mode != "expanded")
        {
            _top = [];
            Interlocked.Increment(ref _topRequestSeq);
        }
        RebuildMenuChecks();
        UpdateAccessibleText();
        Invalidate();
    }

    public void ApplySettings(WidgetSettings settings)
    {
        settings = (settings ?? new WidgetSettings()).Normalized();
        _widgetSettings = settings;
        _opacity = Math.Clamp(settings.Opacity, 40, 100) / 100.0;
        Opacity = _opacity;
        TopMostEnabled = settings.TopMost;
        TopMost = settings.TopMost;
        _hideFullscreen = settings.HideFullscreen;
        _showCommitBar = settings.ShowCommitBar;
        _ramStyle = settings.RamStyle;
        _historyWindowSeconds = settings.HistoryWindowSeconds;
        _hideWhitelist = settings.HideFullscreenWhitelist;
        var nextHotkey = WidgetHotkeys.Parse(settings.Hotkey);
        if (nextHotkey?.Text != _hotkey?.Text)
        {
            _hotkey = nextHotkey;
            if (IsHandleCreated) RegisterWidgetHotkey();
        }
        ApplyMode(settings.Mode);
        RebuildMenuChecks();
        UpdateAccessibleText();
    }

    public void PlaceAt(int x, int y)
    {
        var best = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        var candidate = new Rectangle(x, y, Width, Height);
        foreach (var screen in Screen.AllScreens)
        {
            var inter = Rectangle.Intersect(screen.WorkingArea, candidate);
            if (inter.Width > 0 && inter.Height > 0 && inter.Width * inter.Height > Rectangle.Intersect(best, candidate).Width * Rectangle.Intersect(best, candidate).Height)
                best = screen.WorkingArea;
        }
        if (x < 0 || y < 0 || !best.Contains(new Point(x + 20, y + 20)))
        {
            x = best.Right - Width - 24;
            y = best.Bottom - Height - 24;
        }
        Location = new Point(x, y);
    }

    private float CurrentDpiScale => IsHandleCreated ? DeviceDpi / 96f : (float)(DeviceDpi > 0 ? DeviceDpi : 96) / 96f;

    private void ApplyModeSize() =>
        Size = WidgetLayout.PreferredSize(Mode, _showCommitBar, CurrentDpiScale, _ramStyle);

    private void KeepWithinWorkingArea()
    {
        // Screen.FromRectangle avoids creating a window handle before the widget is shown.
        var area = Screen.FromRectangle(new Rectangle(Left, Top, Math.Max(1, Width), Math.Max(1, Height))).WorkingArea;
        var x = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
        var y = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
        if (x != Left || y != Top) Location = new Point(x, y);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyModeSize();
        KeepWithinWorkingArea();
        Invalidate();
    }

    private void BuildMenu()
    {
        _menu.Items.Add(Loc.Tr("Мини"), null, (_, _) => { ApplyMode("mini"); ModeChanged?.Invoke(Mode); });
        _menu.Items.Add(Loc.Tr("Компактный"), null, (_, _) => { ApplyMode("compact"); ModeChanged?.Invoke(Mode); });
        _menu.Items.Add(Loc.Tr("Расширенный"), null, (_, _) => { ApplyMode("expanded"); ModeChanged?.Invoke(Mode); });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Loc.Tr("Кто съедает память…"), null, (_, _) => OpenRamConsumers());

        var styleMenu = new ToolStripMenuItem(Loc.Tr("Стиль ОЗУ"));
        _styleBarItem = new ToolStripMenuItem(Loc.Tr("Полоса (занято / доступно)"), null, (_, _) => MutateSettings(s => s.RamStyle = "bar"));
        _styleDonutItem = new ToolStripMenuItem(Loc.Tr("Кольцо (donut)"), null, (_, _) => MutateSettings(s => s.RamStyle = "donut"));
        styleMenu.DropDownItems.AddRange([_styleBarItem, _styleDonutItem]);
        _menu.Items.Add(styleMenu);

        var historyMenu = new ToolStripMenuItem(Loc.Tr("Окно истории"));
        _history60Item = new ToolStripMenuItem(Loc.Tr("История: 60 с"), null, (_, _) => MutateSettings(s => s.HistoryWindowSeconds = 60));
        _history600Item = new ToolStripMenuItem(Loc.Tr("История: 10 мин"), null, (_, _) => MutateSettings(s => s.HistoryWindowSeconds = 600));
        historyMenu.DropDownItems.AddRange([_history60Item, _history600Item]);
        _menu.Items.Add(historyMenu);

        var profileMenu = new ToolStripMenuItem(Loc.Tr("Профиль"));
        profileMenu.DropDownItems.Add(Loc.Tr("Баланс"), null, (_, _) => ApplyPreset(WidgetDisplayPresets.Balance));
        profileMenu.DropDownItems.Add(Loc.Tr("Память и commit"), null, (_, _) => ApplyPreset(WidgetDisplayPresets.Memory));
        profileMenu.DropDownItems.Add(Loc.Tr("Полный контроль"), null, (_, _) => ApplyPreset(WidgetDisplayPresets.Full));
        _menu.Items.Add(profileMenu);

        _notifyItem = new ToolStripMenuItem(Loc.Tr("Уведомлять о высокой памяти"), null,
            (_, _) => MutateSettings(s => s.NotifyHighMemory = !s.NotifyHighMemory));
        _menu.Items.Add(_notifyItem);
        _menu.Items.Add(Loc.Tr("Белый список полноэкранных приложений…"), null, (_, _) => EditWhitelist());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Loc.Tr("Открыть OptiBox"), null, (_, _) => OpenRequested?.Invoke());
        _menu.Items.Add(Loc.Tr("Скрыть виджет"), null, (_, _) => Hide());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Loc.Tr("Переместить с клавиатуры (фокус)"), null, (_, _) =>
        {
            Show();
            Activate();
            _ = Focus();
        });
        RebuildMenuChecks();
    }

    private void MutateSettings(Action<WidgetSettings> mutate)
    {
        var copy = _widgetSettings.Normalized();
        mutate(copy);
        ApplyAndPublishSettings(copy);
    }

    private void ApplyPreset(string preset)
    {
        var next = WidgetDisplayPresets.Apply(preset, _widgetSettings);
        ApplyAndPublishSettings(next);
        ModeChanged?.Invoke(Mode);
    }

    private void ApplyAndPublishSettings(WidgetSettings next)
    {
        ApplySettings(next);
        SettingsChanged?.Invoke(_widgetSettings.Normalized());
    }

    private void RebuildMenuChecks()
    {
        var index = Mode switch { "mini" => 0, "expanded" => 2, _ => 1 };
        for (var i = 0; i < 3 && i < _menu.Items.Count; i++)
            if (_menu.Items[i] is ToolStripMenuItem item) item.Checked = i == index;
        if (_styleBarItem is not null)
        {
            _styleBarItem.Checked = _ramStyle != "donut";
            _styleDonutItem.Checked = _ramStyle == "donut";
            _history60Item.Checked = _historyWindowSeconds != 600;
            _history600Item.Checked = _historyWindowSeconds == 600;
            _notifyItem.Checked = _widgetSettings.NotifyHighMemory;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterWidgetHotkey();
        WindowBackdrop.ApplyRoundedCorners(this);
    }

    private void RegisterWidgetHotkey()
    {
        UnregisterHotKey(Handle, HotkeyId);
        if (_hotkey is { } hk)
            RegisterHotKey(Handle, HotkeyId, hk.Modifiers, hk.VirtualKey);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotKey(Handle, HotkeyId);
        base.OnHandleDestroyed(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        CloseConsumersDialog();
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam.ToInt32() == HotkeyId)
        {
            // WS_EX_NOACTIVATE: toggling visibility must never steal focus from a game/app.
            if (Visible) Hide(); else Show();
            return;
        }
        base.WndProc(ref m);
    }

    private void OnMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        _downPoint = e.Location;
        _downOnClose = IsClosePoint(e.Location);
        _downOnHide = !_downOnClose && IsHidePoint(e.Location);
        if (_downOnClose || _downOnHide) return;
        _dragging = true;
        _dragOffset = e.Location;
        _downOnRam = IsRamPoint(e.Location);
        _downOnCommit = IsCommitPoint(e.Location);
        _downOnCpu = IsCpuPoint(e.Location);
        // Never Focus()/Activate() on mouse down: WS_EX_NOACTIVATE keeps foreground focus where it was.
    }

    private void OnMouseMove(object? sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            var overClose = IsClosePoint(e.Location);
            var overHide = !overClose && IsHidePoint(e.Location);
            var overRam = !overClose && !overHide && IsRamPoint(e.Location);
            var overCommit = !overClose && !overHide && !overRam && IsCommitPoint(e.Location);
            var overCpu = !overClose && !overHide && !overRam && !overCommit && IsCpuPoint(e.Location);

            if (overClose != _hoverClose || overHide != _hoverHide || overRam != _hoverRam || overCommit != _hoverCommit || overCpu != _hoverCpu)
            {
                _hoverClose = overClose;
                _hoverHide = overHide;
                _hoverRam = overRam;
                _hoverCommit = overCommit;
                _hoverCpu = overCpu;
                Cursor = (overClose || overHide || overRam || overCommit || overCpu) ? Cursors.Hand : Cursors.Default;
                _toolTip.SetToolTip(this, overClose ? Loc.Tr("Закрыть виджет")
                    : overHide ? (Mode == "mini" ? Loc.Tr("Развернуть виджет") : Loc.Tr("Свернуть в мини-режим"))
                    : overRam ? BuildRamTooltip(_snapshot)
                    : overCommit ? Loc.Tr("Нажмите, чтобы открыть Диспетчер задач")
                    : overCpu ? Loc.Tr("Нажмите, чтобы открыть раздел «Система»")
                    : "");
                Invalidate();
            }
            return;
        }
        var screen = PointToScreen(e.Location);
        Location = new Point(screen.X - _dragOffset.X, screen.Y - _dragOffset.Y);
    }

    private void OnMouseUp(object? sender, MouseEventArgs e)
    {
        if (_downOnClose)
        {
            _downOnClose = false;
            if (IsClosePoint(e.Location))
            {
                Hide();
                CloseRequested?.Invoke();
            }
            return;
        }
        if (_downOnHide)
        {
            _downOnHide = false;
            if (IsHidePoint(e.Location))
            {
                var nextMode = Mode == "mini" ? _restoreMode : "mini";
                ApplyMode(nextMode);
                ModeChanged?.Invoke(Mode);
            }
            return;
        }
        if (!_dragging) return;
        _dragging = false;
        var smallMove = Math.Abs(e.Location.X - _downPoint.X) <= 4 && Math.Abs(e.Location.Y - _downPoint.Y) <= 4;
        var clickRam = smallMove && _downOnRam && IsRamPoint(e.Location);
        var clickCommit = smallMove && _downOnCommit && IsCommitPoint(e.Location);
        var clickCpu = smallMove && _downOnCpu && IsCpuPoint(e.Location);
        _downOnRam = _downOnCommit = _downOnCpu = false;
        SnapToEdge();
        PositionChanged?.Invoke(Left, Top);
        if (clickRam) OpenRamConsumers();
        else if (clickCommit) OpenTaskManager();
        else if (clickCpu) SystemRequested?.Invoke();
    }

    private bool IsRamPoint(Point point) =>
        _ramHitRect.Width > 0 && _ramHitRect.Height > 0 && _ramHitRect.Contains(point);

    private bool IsCommitPoint(Point point) =>
        _commitHitRect.Width > 0 && _commitHitRect.Height > 0 && _commitHitRect.Contains(point);

    private bool IsCpuPoint(Point point) =>
        _cpuHitRect.Width > 0 && _cpuHitRect.Height > 0 && _cpuHitRect.Contains(point);

    private bool IsHidePoint(Point point) =>
        _hideHitRect.Width > 0 && _hideHitRect.Height > 0 && _hideHitRect.Contains(point);

    private bool IsClosePoint(Point point) =>
        _closeHitRect.Width > 0 && _closeHitRect.Height > 0 && _closeHitRect.Contains(point);

    /// <summary>Snaps the widget to the nearest working-area edge when it is within 16 px.</summary>
    internal void SnapToEdge()
    {
        const int snap = 16;
        var area = Screen.FromControl(this).WorkingArea;
        var x = Left;
        var y = Top;
        if (Math.Abs(x - area.Left) <= snap) x = area.Left;
        else if (Math.Abs(area.Right - (x + Width)) <= snap) x = area.Right - Width;
        if (Math.Abs(y - area.Top) <= snap) y = area.Top;
        else if (Math.Abs(area.Bottom - (y + Height)) <= snap) y = area.Bottom - Height;
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - Width));
        y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - Height));
        if (x != Left || y != Top) Location = new Point(x, y);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        const int step = 8;
        switch (e.KeyCode)
        {
            case Keys.Escape:
                Hide();
                e.Handled = true;
                break;
            case Keys.Enter:
                OpenRequested?.Invoke();
                e.Handled = true;
                break;
            case Keys.Left:
                Location = new Point(Left - step, Top);
                PositionChanged?.Invoke(Left, Top);
                e.Handled = true;
                break;
            case Keys.Right:
                Location = new Point(Left + step, Top);
                PositionChanged?.Invoke(Left, Top);
                e.Handled = true;
                break;
            case Keys.Up:
                Location = new Point(Left, Top - step);
                PositionChanged?.Invoke(Left, Top);
                e.Handled = true;
                break;
            case Keys.Down:
                Location = new Point(Left, Top + step);
                PositionChanged?.Invoke(Left, Top);
                e.Handled = true;
                break;
        }
    }

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        if (!_dragging) PositionChanged?.Invoke(Left, Top);
    }

    public void RefreshSample()
    {
        if (_sampleTask is not null || IsDisposed || Disposing) return;
        _ = RefreshSampleAsync();
    }

    private async Task RefreshSampleAsync()
    {
        try
        {
            _sampleTask = Task.Run(_sampler.Sample);
            var snapshot = await _sampleTask;
            if (IsDisposed || Disposing || (!Visible && !_hiddenForFullscreen)) return;
            _snapshot = snapshot;
            _tick++;
            PushHistory(_snapshot);
            if ((_tick % 2 == 0 || _top.Count == 0))
                RequestTopIfNeeded(Visible && !_hiddenForFullscreen);
            UpdateFullscreenVisibility();
            EvaluateAlerts(_snapshot);
            UpdateAccessibleText();
            Invalidate();
        }
        catch
        {
            // A failed sample must never take the widget down; the next tick retries.
        }
        finally { _sampleTask = null; }
    }

    private void PushHistory(SystemLoadSnapshot s)
    {
        var ram = RamDisplayModel.RamComposition(s.UsedRamBytes, s.AvailableRamBytes, s.TotalRamBytes);
        var point = new LoadHistoryPoint(ram.UsedPct, RamDisplayModel.CommitPercent(s),
            RamDisplayModel.ClampPercent(s.CpuPercent), s.SampledUtc);
        _history.Enqueue(point);
        while (_history.Count > MaxHistoryPoints) _history.Dequeue();
    }

    private IEnumerable<LoadHistoryPoint> VisibleWindowPoints() =>
        _history.Skip(Math.Max(0, _history.Count - _historyWindowSeconds));

    internal void SeedHistoryForTest(IEnumerable<LoadHistoryPoint> points)
    {
        _history.Clear();
        foreach (var p in points) _history.Enqueue(p);
        while (_history.Count > MaxHistoryPoints) _history.Dequeue();
        Invalidate();
    }

    private void EvaluateAlerts(SystemLoadSnapshot s)
    {
        var ramPct = RamDisplayModel.RamComposition(s.UsedRamBytes, s.AvailableRamBytes, s.TotalRamBytes).UsedPct;
        var commitPct = RamDisplayModel.CommitPercent(s);
        if (!_alerts.Update(DateTime.UtcNow, ramPct, commitPct,
                _widgetSettings.HighRamNotifyPercent, _widgetSettings.HighCommitNotifyPercent,
                _widgetSettings.NotifyHighMemory)) return;
        var commitText = commitPct is { } c ? $"{FmtNum(c)}%" : Loc.Tr("н/д");
        HighMemoryAlert?.Invoke(Loc.Tr($"ОЗУ {FmtNum(ramPct)}%, commit {commitText}. Откройте «Кто съедает память», чтобы посмотреть потребителей."));
    }

    private static void OpenTaskManager()
    {
        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "taskmgr.exe");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
        }
        catch { /* taskmgr may be blocked by policy */ }
    }

    private void OpenRamConsumers()
    {
        if (_consumersDialog is { IsDisposed: false })
        {
            if (!_consumersDialog.Visible) _consumersDialog.Show();
            _consumersDialog.Activate();
            return;
        }
        var current = _snapshot;
        _consumersDialog = new RamConsumersDialog(current, () => _snapshot);
        _consumersDialog.FormClosed += (_, _) =>
        {
            if (_consumersDialog is { } d) { d.Dispose(); _consumersDialog = null; }
        };
        _consumersDialog.Show();
    }

    private void CloseConsumersDialog()
    {
        if (_consumersDialog is null) return;
        var d = _consumersDialog;
        _consumersDialog = null;
        try { if (!d.IsDisposed) { d.Close(); d.Dispose(); } } catch { }
    }

    private void EditWhitelist()
    {
        using var dialog = new Form
        {
            Text = Loc.Tr("Белый список полноэкранных приложений"),
            StartPosition = FormStartPosition.CenterScreen,
            Size = new Size(460, 380),
            MinimumSize = new Size(380, 300),
            BackColor = UiTheme.Bg,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            ShowInTaskbar = false,
            MinimizeBox = false,
            MaximizeBox = false,
        };
        UiTheme.ApplyTitleBar(dialog);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(14) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var hint = UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("По одному имени процесса в строке (например, game.exe). Эти приложения не будут скрывать Pulse в полноэкранном режиме."),
            AutoSize = true,
            MaximumSize = new Size(410, 0),
            UseMnemonic = false,
        }, 0, 0);
        var box = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            BackColor = UiTheme.Surface,
            ForeColor = UiTheme.Text,
            BorderStyle = BorderStyle.FixedSingle,
            Text = string.Join(Environment.NewLine, _hideWhitelist),
        };
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var ok = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("ОК"), AutoSize = true, MinimumSize = new Size(0, 36) }, true);
        var cancel = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Отмена"), AutoSize = true, MinimumSize = new Size(0, 36) }, false);
        cancel.DialogResult = DialogResult.Cancel;
        ok.DialogResult = DialogResult.OK;
        row.Controls.Add(ok);
        row.Controls.Add(cancel);
        layout.Controls.Add(hint, 0, 0);
        layout.Controls.Add(box, 0, 1);
        layout.Controls.Add(row, 0, 2);
        dialog.Controls.Add(layout);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            var names = box.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            MutateSettings(s => s.HideFullscreenWhitelist = names);
        }
    }

    /// <summary>Starts a single-flight background process list refresh when (and only when) the
    /// widget is visible in expanded mode. When hidden for fullscreen the 1 s timer stays alive to
    /// detect exit from fullscreen, but no process enumeration runs.</summary>
    internal void RequestTopIfNeeded(bool visible)
    {
        if (!visible || Mode != "expanded" || _hiddenForFullscreen) return;
        if (Interlocked.CompareExchange(ref _topSampling, 1, 0) != 0) return;
        var seq = Interlocked.Increment(ref _topRequestSeq);
        _ = SampleTopProcessesCoreAsync(seq);
    }

    private async Task SampleTopProcessesCoreAsync(long seq)
    {
        var scheduledToUi = false;
        try
        {
            var provider = TopProcessesProvider;
            var rows = await Task.Run(() => provider(5)).ConfigureAwait(false);
            if (IsDisposed || Disposing || seq != Interlocked.Read(ref _topRequestSeq)) return;

            if (IsHandleCreated)
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (!IsDisposed && seq == Interlocked.Read(ref _topRequestSeq))
                            {
                                _top = rows;
                                Invalidate();
                            }
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _topSampling, 0);
                        }
                    }));
                    scheduledToUi = true;
                }
                catch (InvalidOperationException)
                {
                    // Handle was torn down between check and BeginInvoke.
                }
            }
            else
            {
                // Unshown form: reference assignment of an immutable array is atomic.
                _top = rows;
            }
        }
        catch
        {
            // Process enumeration failures leave the previous list in place; never crash the widget.
        }
        finally
        {
            if (!scheduledToUi) Interlocked.Exchange(ref _topSampling, 0);
        }
    }

    private void UpdateFullscreenVisibility()
    {
        if (!_hideFullscreen)
        {
            if (_hiddenForFullscreen) { _hiddenForFullscreen = false; Show(); }
            return;
        }
        var fullscreen = IsFullscreenAppActive();
        if (fullscreen && !_hiddenForFullscreen && Visible)
        {
            _hiddenForFullscreen = true;
            Hide();
        }
        else if (!fullscreen && _hiddenForFullscreen)
        {
            _hiddenForFullscreen = false;
            Show();
        }
    }

    /// <summary>True when the foreground window covers its whole screen and is not the shell
    /// (desktop/taskbar), the widget itself or an image in HideFullscreenWhitelist.</summary>
    internal bool IsFullscreenAppActive()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || hwnd == Handle) return false;
            var cls = new StringBuilder(64);
            GetClassNameW(hwnd, cls, cls.Capacity);
            var name = cls.ToString();
            if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
            if (!GetWindowRect(hwnd, out var rect)) return false;
            var bounds = Screen.FromHandle(hwnd).Bounds;
            const int tolerance = 2;
            var coversScreen = rect.Left <= bounds.Left + tolerance && rect.Top <= bounds.Top + tolerance
                && rect.Right >= bounds.Right - tolerance && rect.Bottom >= bounds.Bottom - tolerance;
            if (!coversScreen) return false;

            if (_hideWhitelist.Length > 0 && GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid != 0)
            {
                Process? proc = null;
                try
                {
                    proc = Process.GetProcessById((int)pid);
                    var image = proc.ProcessName + ".exe";
                    if (RamDisplayModel.IsWhitelistedFullscreenProcess(image, _hideWhitelist)) return false;
                }
                catch { /* protected or exited process: keep fullscreen protection active */ }
                finally { proc?.Dispose(); }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Test seam: paints the current snapshot without waiting for the timer.</summary>
    internal void ShowSnapshot(SystemLoadSnapshot snapshot, IReadOnlyList<ProcessRow>? top = null)
    {
        _snapshot = snapshot;
        if (top is not null) _top = top;
        UpdateAccessibleText();
        Invalidate();
    }

    internal string DescribeForAccessibility() => Describe(_snapshot);

    private void UpdateAccessibleText() => AccessibleDescription = Describe(_snapshot);

    internal static string Describe(SystemLoadSnapshot s)
    {
        if (s.TotalRamBytes == 0) return Loc.Tr("Нет данных о нагрузке.");
        var free = s.AvailableRamBytes <= s.TotalRamBytes ? s.AvailableRamBytes : s.TotalRamBytes;
        var commit = RamDisplayModel.CommitPercent(s) is { } c ? $"{FmtNum(c)}%" : Loc.Tr("н/д");
        return Loc.Tr($"ОЗУ: занято {Fmt(s.UsedRamBytes)} из {Fmt(s.TotalRamBytes)} ({FmtNum(s.RamUsedPercent)}%), доступно {Fmt(free)}; commit {commit}; ЦП: {FmtNum(s.CpuPercent)}%; диск: {DiskText(s)}; сеть: {NetText(s)}.");
    }

    private static string Fmt(ulong bytes) => ByteSize.Format((long)Math.Min(bytes, (ulong)long.MaxValue));
    private static string FmtNum(double value) => RamDisplayModel.ClampPercent(value).ToString("F0", Loc.Culture);
    private static string FmtGb1(ulong bytes) =>
        ((double)Math.Min(bytes, (ulong)long.MaxValue) / 1073741824.0).ToString("F1", Loc.Culture) + " " + Loc.Tr("ГБ");

    private static string DiskText(SystemLoadSnapshot s) => s.DiskBusyPercent is { } d ? $"{d:F0}%" : Loc.Tr("н/д");

    private static string NetText(SystemLoadSnapshot s) => s.NetworkBytesPerSec > 0
        ? ByteSize.Format((long)s.NetworkBytesPerSec) + "/s"
        : "0 " + Loc.Tr("Б/с");

    private static string BuildRamTooltip(SystemLoadSnapshot s)
    {
        var comp = RamDisplayModel.RamComposition(s.UsedRamBytes, s.AvailableRamBytes, s.TotalRamBytes);
        if (!comp.HasData) return Loc.Tr("Нет данных о нагрузке.");
        var free = s.AvailableRamBytes <= s.TotalRamBytes ? s.AvailableRamBytes : s.TotalRamBytes;
        var commit = RamDisplayModel.CommitPercent(s) is { } c ? $"{FmtNum(c)}%" : Loc.Tr("н/д");
        return string.Join(Environment.NewLine, new[]
        {
            Loc.Tr($"ОЗУ: занято {Fmt(s.UsedRamBytes)} из {Fmt(s.TotalRamBytes)} ({FmtNum(comp.UsedPct)}%), доступно {Fmt(free)}"),
            Loc.Tr($"Commit: {Fmt(s.CommitTotalBytes)} из {Fmt(s.CommitLimitBytes)} ({commit})"),
            Loc.Tr("В доступной памяти Windows учитывает кэш и standby — система освобождает его сама"),
            Loc.Tr("Нажмите на диаграмму ОЗУ, чтобы открыть потребителей памяти"),
        });
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Render(e.Graphics);
    }

    /// <summary>Paints the current state into <paramref name="g"/>. Kept separate from OnPaint so
    /// unit tests can render to a Bitmap without ever showing a window on the desktop.</summary>
    internal void Render(Graphics g)
    {
        var panelBg = UiTheme.Panel;
        if (BackColor != panelBg) BackColor = panelBg;
        g.Clear(panelBg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var border = new Pen(UiTheme.SubtleBorder, 1f))
            g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        if (Width > 4 && Height > 4)
        {
            using var rim = new Pen(UiTheme.EdgeHighlight, 1f);
            g.DrawRectangle(rim, 1, 1, Width - 3, Height - 3);
        }

        var s = _snapshot;
        var layout = WidgetLayout.Compute(Mode, ClientSize.Width, ClientSize.Height, CurrentDpiScale,
            _showCommitBar, _ramStyle);
        var pad = Math.Max(0, layout.HeaderLeftRect.X);

        // Sleek Pulse title bar + interactive Hide (—) and Close (×) buttons.
        _closeHitRect = layout.CloseButtonRect;
        _hideHitRect = new Rectangle(
            Math.Max(pad, layout.CloseButtonRect.Left - layout.CloseButtonRect.Width - 2),
            layout.CloseButtonRect.Y,
            layout.CloseButtonRect.Width,
            layout.CloseButtonRect.Height);
        var titleTextRect = new Rectangle(
            layout.TitleBarRect.X,
            layout.TitleBarRect.Y,
            Math.Max(0, _hideHitRect.Left - layout.TitleBarRect.X - 4),
            layout.TitleBarRect.Height);
        DrawTitleBar(g, titleTextRect, _hideHitRect, layout.CloseButtonRect, _hoverHide, _hoverClose, isMini: Mode == "mini");

        _ramHitRect = UnionNonEmpty(layout.RamGaugeRect, layout.RamDonutRect, layout.RamSummaryRect);
        var comp = RamDisplayModel.RamComposition(s.UsedRamBytes, s.AvailableRamBytes, s.TotalRamBytes);
        var ramColor = ColorForSeverity(RamDisplayModel.RamSeverity(comp.UsedPct));
        var cpuPct = RamDisplayModel.ClampPercent(s.CpuPercent);
        var cpuColor = cpuPct >= 90 ? UiTheme.Danger : cpuPct >= 75 ? UiTheme.Warning : UiTheme.Success;
        var commitPctVal = RamDisplayModel.CommitPercent(s);
        var commitCol = commitPctVal is { } cv
            ? ColorForSeverity(RamDisplayModel.CommitSeverity(cv)) : UiTheme.Muted;

        // Render the 3 dashboard-style segmented circular ring cards (RAM | Commit | CPU)
        // in the upper telemetry band across Mini, Compact, and Expanded modes.
        var ringBandTop = layout.HeaderLeftRect.Y;
        var ringBandBottom = Mode == "mini"
            ? layout.CpuLineRect.Bottom
            : Math.Max(layout.DiskGaugeRect.Bottom, layout.RamDonutRect.Bottom > 0 ? layout.RamSummaryRect.Bottom : layout.DiskGaugeRect.Bottom);
        var ringBandH = Math.Max(70, ringBandBottom - ringBandTop);
        var gap = Math.Max(4, (int)Math.Round(6 * CurrentDpiScale));
        var totalW = Math.Max(90, ClientSize.Width - 2 * pad);
        var cardW = Math.Max(28, (totalW - 2 * gap) / 3);
        var ramCard = new Rectangle(pad, ringBandTop, cardW, ringBandH);
        var commitCard = new Rectangle(ramCard.Right + gap, ringBandTop, cardW, ringBandH);
        var cpuCard = new Rectangle(commitCard.Right + gap, ringBandTop, Math.Max(28, ClientSize.Width - pad - (commitCard.Right + gap)), ringBandH);
        _ramHitRect = ramCard;
        _commitHitRect = commitCard;
        _cpuHitRect = cpuCard;

        var hasData = s.TotalRamBytes > 0;
        var ramSub = !hasData ? Loc.Tr("н/д") : Mode == "mini"
            ? $"{FmtGb1(s.UsedRamBytes)}"
            : $"{FmtGb1(Math.Min(s.UsedRamBytes, s.TotalRamBytes))} / {FmtGb1(s.TotalRamBytes)}";
        var commitSub = hasData && commitPctVal.HasValue
            ? (Mode == "mini" ? FmtGb1(s.CommitTotalBytes) : $"{FmtGb1(s.CommitTotalBytes)} / {FmtGb1(s.CommitLimitBytes)}")
            : Loc.Tr("н/д");
        var cpuSub = hasData ? $"{Loc.Tr("Диск")} {DiskText(s)}" : Loc.Tr("н/д");

        DrawKpiRingCard(g, ramCard, Loc.Tr("ОЗУ"), hasData ? comp.UsedPct : 0, hasData ? ramColor : UiTheme.Muted,
            hasData ? $"{FmtNum(comp.UsedPct)}%" : "—", ramSub, _hoverRam);
        DrawKpiRingCard(g, commitCard, "Commit", hasData ? (commitPctVal ?? 0) : 0, hasData ? commitCol : UiTheme.Muted,
            hasData && commitPctVal is { } cp ? $"{FmtNum(cp)}%" : "—", commitSub, _hoverCommit);
        DrawKpiRingCard(g, cpuCard, Loc.Tr("ЦП"), hasData ? cpuPct : 0, hasData ? cpuColor : UiTheme.Muted,
            hasData ? $"{FmtNum(cpuPct)}%" : "—", cpuSub, _hoverCpu);

        if (Mode != "expanded") return;

        var window = VisibleWindowPoints().ToArray();
        DrawHistory(g, layout.History1LabelRect, layout.History1PlotRect,
            window.Select(p => p.RamPct).ToArray(), UiTheme.Accent,
            _historyWindowSeconds == 600 ? Loc.Tr("ОЗУ, 10 мин") : Loc.Tr("ОЗУ, 60 с"));
        DrawHistory(g, layout.History2LabelRect, layout.History2PlotRect,
            window.Select(p => p.CpuPct).ToArray(), UiTheme.Success,
            _historyWindowSeconds == 600 ? Loc.Tr("ЦП, 10 мин") : Loc.Tr("ЦП, 60 с"));
        TextRenderer.DrawText(g, Loc.Tr("Топ процессов по частной памяти:"), UiTheme.BodyBold,
            layout.TopHeaderRect, UiTheme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        var rows = _top.Take(layout.TopRowRects.Count).ToArray();
        for (var i = 0; i < rows.Length && i < layout.TopRowRects.Count; i++)
        {
            DrawTopRow(g, layout.TopRowRects[i], $"{rows[i].Name} ({rows[i].Pid})", ByteSize.Format(Math.Max(0, rows[i].PrivateBytes)));
        }
        if (rows.Length == 0 && layout.TopRowRects.Count > 0)
        {
            TextRenderer.DrawText(g, Loc.Tr("данные появятся через секунду"), UiTheme.Body,
                layout.TopRowRects[0], UiTheme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    private static void DrawKpiRingCard(Graphics g, Rectangle card, string title, double percent, Color accent, string centerText, string subText, bool hover = false)
    {
        if (card.Width < 24 || card.Height < 40) return;
        UiTheme.FillRoundedRect(g, card, 10, hover ? UiTheme.SurfaceHover : UiTheme.Surface, hover ? UiTheme.Border : UiTheme.SubtleBorder);
        var pad = Math.Max(4, Math.Min(8, card.Width / 16));
        var titleH = Math.Max(14, Math.Min(18, card.Height / 5));
        var subH = Math.Max(13, Math.Min(16, card.Height / 5));
        var titleRect = new Rectangle(card.X + pad, card.Y + 4, Math.Max(8, card.Width - 2 * pad), titleH);
        TextRenderer.DrawText(g, title, UiTheme.Small, titleRect, UiTheme.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var subRect = new Rectangle(card.X + 3, card.Bottom - subH - 4, Math.Max(8, card.Width - 6), subH);
        TextRenderer.DrawText(g, subText, UiTheme.Small, subRect, UiTheme.Muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        var ringAvailH = Math.Max(20, subRect.Top - titleRect.Bottom - 2);
        var ringAvailW = Math.Max(20, card.Width - 2 * pad);
        var side = Math.Min(ringAvailW, ringAvailH);
        var ringRect = new Rectangle(card.X + (card.Width - side) / 2, titleRect.Bottom + 1 + (ringAvailH - side) / 2, side, side);
        WcRingGauge.DrawSegmentedRing(g, ringRect, percent, accent, UiTheme.Button,
            null, accent, centerText, "", UiTheme.Text, UiTheme.Muted,
            segments: side < 56 ? 28 : 40);
    }

    private static void DrawTitleBar(Graphics g, Rectangle titleRect, Rectangle hideRect, Rectangle closeRect, bool hoverHide, bool hoverClose, bool isMini)
    {
        if (titleRect.Width > 0 && titleRect.Height > 0)
        {
            var dotSide = Math.Max(6, Math.Min(8, titleRect.Height / 3));
            var dotRect = new Rectangle(titleRect.X, titleRect.Y + (titleRect.Height - dotSide) / 2, dotSide, dotSide);
            using (var dotBrush = new SolidBrush(UiTheme.Accent))
                g.FillEllipse(dotBrush, dotRect);
            var textRect = new Rectangle(dotRect.Right + 6, titleRect.Y, Math.Max(0, titleRect.Width - dotSide - 6), titleRect.Height);
            TextRenderer.DrawText(g, "OptiBox Pulse", UiTheme.BodyBold, textRect, UiTheme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            using var sep = new Pen(UiTheme.SubtleBorder, 1f);
            g.DrawLine(sep, titleRect.X, titleRect.Bottom, closeRect.Right, titleRect.Bottom);
        }

        if (hideRect.Width > 0 && hideRect.Height > 0)
        {
            if (hoverHide)
                UiTheme.FillRoundedRect(g, hideRect, 6, UiTheme.SurfaceHover);
            var pad = Math.Max(5, hideRect.Width / 3);
            using var pen = new Pen(hoverHide ? UiTheme.Text : UiTheme.Muted, 1.5f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (isMini)
            {
                // Restore icon (small square) when collapsed to Mini.
                var boxSide = Math.Max(7, hideRect.Width - 2 * pad);
                g.DrawRectangle(pen, hideRect.Left + (hideRect.Width - boxSide) / 2,
                    hideRect.Top + (hideRect.Height - boxSide) / 2, boxSide, boxSide);
            }
            else
            {
                // Collapse to Mini icon (dash).
                var midY = hideRect.Y + hideRect.Height / 2 + 1;
                g.DrawLine(pen, hideRect.Left + pad, midY, hideRect.Right - pad, midY);
            }
        }

        if (closeRect.Width > 0 && closeRect.Height > 0)
        {
            if (hoverClose)
                UiTheme.FillRoundedRect(g, closeRect, 6, Color.FromArgb(40, UiTheme.Danger.R, UiTheme.Danger.G, UiTheme.Danger.B));
            var pad = Math.Max(5, closeRect.Width / 3);
            using var pen = new Pen(hoverClose ? UiTheme.Danger : UiTheme.Muted, 1.6f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(pen, closeRect.Left + pad, closeRect.Top + pad, closeRect.Right - pad, closeRect.Bottom - pad);
            g.DrawLine(pen, closeRect.Right - pad, closeRect.Top + pad, closeRect.Left + pad, closeRect.Bottom - pad);
        }
    }

    private static Rectangle UnionNonEmpty(params Rectangle[] rects)
    {
        Rectangle? union = null;
        foreach (var r in rects)
        {
            if (r.Width <= 0 || r.Height <= 0) continue;
            union = union.HasValue ? Rectangle.Union(union.Value, r) : r;
        }
        return union ?? Rectangle.Empty;
    }

    private static Color ColorForSeverity(MetricSeverity severity) => severity switch
    {
        MetricSeverity.Warning => UiTheme.Warning,
        MetricSeverity.Danger => UiTheme.Danger,
        _ => UiTheme.Accent,
    };

    private static void DrawTwoSegmentRamBar(Graphics g, Rectangle rect, double usedPct, Color usedColor)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        var radius = Math.Max(3, rect.Height / 2);
        UiTheme.FillRoundedRect(g, rect, radius, UiTheme.Button, UiTheme.SubtleBorder);
        var fillWidth = (int)Math.Round(Math.Max(0, rect.Width - 2) * RamDisplayModel.ClampPercent(usedPct) / 100.0);
        if (fillWidth > 0)
        {
            var inner = new Rectangle(rect.X + 1, rect.Y + 1, Math.Min(rect.Width - 2, fillWidth), Math.Max(2, rect.Height - 2));
            UiTheme.FillRoundedRect(g, inner, Math.Max(2, inner.Height / 2), usedColor);
        }
    }

    private static void DrawDonut(Graphics g, Rectangle rect, double usedPct, Color color, string centerText,
        double? innerPct = null, Color innerColor = default, string subText = "")
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        WcRingGauge.DrawSegmentedRing(g, rect, usedPct, color, UiTheme.Button,
            innerPct, innerColor.IsEmpty ? color : innerColor,
            centerText, subText, UiTheme.Text, UiTheme.Muted,
            segments: Math.Min(rect.Width, rect.Height) < 56 ? 28 : 44);
    }

    private static void DrawTopRow(Graphics g, Rectangle rowRect, string name, string value)
    {
        var valueWidth = Math.Min(rowRect.Width / 2, Math.Max(20, (int)Math.Round(80 * rowRect.Height / 18f)));
        var nameRect = new Rectangle(rowRect.X, rowRect.Y, Math.Max(0, rowRect.Width - valueWidth - 4), rowRect.Height);
        var valueRect = new Rectangle(nameRect.Right, rowRect.Y, Math.Max(0, rowRect.Right - nameRect.Right), rowRect.Height);
        TextRenderer.DrawText(g, name, UiTheme.Mono, nameRect, UiTheme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, value, UiTheme.Mono, valueRect, UiTheme.Muted,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    private static void DrawHistory(Graphics g, Rectangle labelRect, Rectangle plotRect,
        IReadOnlyList<double> values, Color color, string label)
    {
        var list = values.Select(RamDisplayModel.ClampPercent).ToArray();
        if (labelRect.Width > 0 && labelRect.Height > 0)
        {
            TextRenderer.DrawText(g, label, UiTheme.Body, labelRect, UiTheme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (list.Length > 0)
            {
                var peak = list.Max();
                var peakText = Loc.Tr($"пик {FmtNum(peak)}%");
                var measured = TextRenderer.MeasureText(g, peakText, UiTheme.Badge,
                    new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                var pillW = Math.Min(labelRect.Width / 2, measured.Width + 10);
                var pillH = Math.Max(12, labelRect.Height - 1);
                var pillRect = new Rectangle(labelRect.Right - pillW, labelRect.Y + (labelRect.Height - pillH) / 2, pillW, pillH);
                UiTheme.FillRoundedRect(g, pillRect, pillH / 2, Color.FromArgb(32, color.R, color.G, color.B));
                TextRenderer.DrawText(g, peakText, UiTheme.Badge, pillRect, color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            }
        }
        if (plotRect.Width <= 1 || plotRect.Height <= 1) return;

        UiTheme.FillRoundedRect(g, plotRect, 6, UiTheme.Surface, UiTheme.SubtleBorder);

        using (var thresholdPen = new Pen(Color.FromArgb(145, UiTheme.Warning.R, UiTheme.Warning.G, UiTheme.Warning.B), 1f) { DashStyle = DashStyle.Dash })
        {
            var y85 = plotRect.Bottom - (float)(RamDisplayModel.RamWarningPercent / 100.0 * plotRect.Height);
            g.DrawLine(thresholdPen, plotRect.Left + 2, y85, plotRect.Right - 2, y85);
        }

        if (list.Length == 0)
        {
            TextRenderer.DrawText(g, Loc.Tr("собираем историю…"), UiTheme.Small, plotRect, UiTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        var left = plotRect.Left + 2f;
        var right = Math.Max(left, plotRect.Right - 3f);
        var span = right - left;
        var points = new PointF[list.Length];
        for (var i = 0; i < list.Length; i++)
        {
            var x = list.Length == 1 ? (left + right) / 2f : left + i * (span / (list.Length - 1));
            var y = plotRect.Bottom - 2f - (float)(list[i] / 100.0 * Math.Max(1, plotRect.Height - 4));
            points[i] = new PointF(x, Math.Clamp(y, plotRect.Top + 2f, plotRect.Bottom - 2f));
        }

        if (points.Length >= 2)
        {
            using var area = new GraphicsPath();
            area.StartFigure();
            area.AddLine(new PointF(points[0].X, plotRect.Bottom - 2f), points[0]);
            for (var i = 1; i < points.Length; i++) area.AddLine(points[i - 1], points[i]);
            area.AddLine(points[^1], new PointF(points[^1].X, plotRect.Bottom - 2f));
            area.CloseFigure();
            using var fill = new LinearGradientBrush(plotRect,
                Color.FromArgb(64, color.R, color.G, color.B),
                Color.FromArgb(4, color.R, color.G, color.B),
                LinearGradientMode.Vertical);
            g.FillPath(fill, area);
        }
        else
        {
            using var dot = new SolidBrush(color);
            g.FillEllipse(dot, points[0].X - 2f, points[0].Y - 2f, 4f, 4f);
        }

        using var pen = new Pen(color, 1.75f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        if (points.Length >= 2) g.DrawLines(pen, points);
    }

    private static string FreeText(SystemLoadSnapshot s) => s.SystemDriveTotalBytes > 0
        ? $"{ByteSize.Format(Math.Clamp(s.SystemDriveFreeBytes, 0, s.SystemDriveTotalBytes))} ({FmtNum(100.0 * s.SystemDriveFreeBytes / s.SystemDriveTotalBytes)}%)"
        : Loc.Tr("н/д");

    private static void DrawGauge(Graphics g, Rectangle rect, double percent, Color fill)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        percent = RamDisplayModel.ClampPercent(percent);
        var radius = Math.Max(3, rect.Height / 2);
        UiTheme.FillRoundedRect(g, rect, radius, UiTheme.Button, UiTheme.SubtleBorder);
        var fillWidth = (int)Math.Round(Math.Max(0, rect.Width - 2) * percent / 100.0);
        if (fillWidth > 0)
        {
            var inner = new Rectangle(rect.X + 1, rect.Y + 1, Math.Min(rect.Width - 2, fillWidth), Math.Max(2, rect.Height - 2));
            UiTheme.FillRoundedRect(g, inner, Math.Max(2, inner.Height / 2), fill);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _topRequestSeq);
            CloseConsumersDialog();
            _timer.Stop();
            _timer.Dispose();
            _menu.Dispose();
            _toolTip.Dispose();
            if (_sampleTask is { IsCompleted: false } active)
                _ = active.ContinueWith(_ => _sampler.Dispose(), TaskScheduler.Default);
            else _sampler.Dispose();
        }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder className, int maxCount);
}
