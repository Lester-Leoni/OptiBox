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
    private bool _hoverRam;
    private Rectangle _ramHitRect;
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
        MouseLeave += (_, _) => { if (_hoverRam) { _hoverRam = false; _toolTip.SetToolTip(this, ""); } };
        ApplySettings(settings);
    }

    public void ApplyMode(string mode)
    {
        Mode = mode is "mini" or "compact" or "expanded" ? mode : "compact";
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
        _dragging = true;
        _dragOffset = e.Location;
        _downPoint = e.Location;
        _downOnRam = IsRamPoint(e.Location);
        // Never Focus()/Activate() on mouse down: WS_EX_NOACTIVATE keeps foreground focus where it was.
    }

    private void OnMouseMove(object? sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            var overRam = IsRamPoint(e.Location);
            if (overRam != _hoverRam)
            {
                _hoverRam = overRam;
                _toolTip.SetToolTip(this, overRam ? BuildRamTooltip(_snapshot) : "");
            }
            return;
        }
        var screen = PointToScreen(e.Location);
        Location = new Point(screen.X - _dragOffset.X, screen.Y - _dragOffset.Y);
    }

    private void OnMouseUp(object? sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        var smallMove = Math.Abs(e.Location.X - _downPoint.X) <= 4 && Math.Abs(e.Location.Y - _downPoint.Y) <= 4;
        var clickRam = smallMove && _downOnRam && IsRamPoint(e.Location) && Mode != "mini";
        SnapToEdge();
        PositionChanged?.Invoke(Left, Top);
        if (clickRam) OpenRamConsumers();
    }

    private bool IsRamPoint(Point point) =>
        _ramHitRect.Width > 0 && _ramHitRect.Height > 0 && _ramHitRect.Contains(point);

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
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var border = new Pen(UiTheme.SubtleBorder, 1f);
        g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        var s = _snapshot;
        var layout = WidgetLayout.Compute(Mode, ClientSize.Width, ClientSize.Height, CurrentDpiScale,
            _showCommitBar, _ramStyle);
        var pad = Math.Max(0, layout.HeaderLeftRect.X);

        _ramHitRect = UnionNonEmpty(layout.RamGaugeRect, layout.RamDonutRect, layout.RamSummaryRect);
        var comp = RamDisplayModel.RamComposition(s.UsedRamBytes, s.AvailableRamBytes, s.TotalRamBytes);
        var ramColor = ColorForSeverity(RamDisplayModel.RamSeverity(comp.UsedPct));

        if (s.TotalRamBytes == 0)
        {
            TextRenderer.DrawText(g, Loc.Tr("Считываем нагрузку…"), UiTheme.Body,
                new Rectangle(pad, pad, Math.Max(0, ClientSize.Width - 2 * pad), Math.Max(layout.HeaderLeftRect.Height, 20)),
                UiTheme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (layout.RamDonutRect.Width > 0)
                DrawDonut(g, layout.RamDonutRect, 0, UiTheme.Button, "—");
            return;
        }

        TextRenderer.DrawText(g, Loc.Tr($"ОЗУ: {FmtGb1(Math.Min(s.UsedRamBytes, s.TotalRamBytes))} ({FmtNum(comp.UsedPct)}%)"),
            UiTheme.BodyBold, layout.HeaderLeftRect, UiTheme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        var freeBytes = Math.Min(s.AvailableRamBytes, s.TotalRamBytes);
        var freeText = Loc.Tr($"осталось {FmtGb1(freeBytes)} из {FmtGb1(s.TotalRamBytes)}");
        TextRenderer.DrawText(g, freeText, UiTheme.Body,
            layout.FreeRamTextRect, UiTheme.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        if (layout.RamDonutRect.Width > 0)
        {
            DrawDonut(g, layout.RamDonutRect, comp.UsedPct, ramColor, $"{FmtNum(comp.UsedPct)}%");
            if (layout.RamSummaryRect.Width > 0)
            {
                var summary = Loc.Tr($"{FmtGb1(s.UsedRamBytes)} / {FmtGb1(s.TotalRamBytes)} · свободно {FmtGb1(freeBytes)}");
                TextRenderer.DrawText(g, summary, UiTheme.Body, layout.RamSummaryRect, UiTheme.Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
        else
        {
            DrawTwoSegmentRamBar(g, layout.RamGaugeRect, comp.UsedPct, ramColor);
        }

        if (Mode == "mini")
        {
            TextRenderer.DrawText(g, Loc.Tr($"ЦП {FmtNum(s.CpuPercent)}% · диск {FreeText(s)}"), UiTheme.Body,
                layout.CpuLineRect, UiTheme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return;
        }

        var commitPct = RamDisplayModel.CommitPercent(s);
        if (layout.CommitLineRect.Width > 0)
        {
            var limitText = s.CommitLimitBytes > 0 ? Fmt(s.CommitLimitBytes) : Loc.Tr("н/д");
            var commitText = Loc.Tr($"Память (commit): {Fmt(s.CommitTotalBytes)} из {limitText}");
            TextRenderer.DrawText(g, commitText, UiTheme.Body, layout.CommitLineRect, UiTheme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            var commitColor = commitPct.HasValue ? ColorForSeverity(RamDisplayModel.CommitSeverity(commitPct)) : UiTheme.Muted;
            DrawGauge(g, layout.CommitGaugeRect, commitPct ?? 0, commitColor);
        }

        TextRenderer.DrawText(g, Loc.Tr($"ЦП {FmtNum(s.CpuPercent)}% · диск {DiskText(s)} · сеть {NetText(s)}"), UiTheme.Body,
            layout.CpuLineRect, UiTheme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        DrawGauge(g, layout.CpuGaugeRect, s.CpuPercent, UiTheme.Success);

        TextRenderer.DrawText(g, Loc.Tr($"Системный диск: свободно {FreeText(s)}"), UiTheme.Body,
            layout.DiskLineRect, UiTheme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        var diskUsed = s.SystemDriveTotalBytes > 0
            ? Math.Clamp(100.0 * (s.SystemDriveTotalBytes - s.SystemDriveFreeBytes) / s.SystemDriveTotalBytes, 0, 100)
            : 0;
        DrawGauge(g, layout.DiskGaugeRect, diskUsed, diskUsed > 90 ? UiTheme.Danger : UiTheme.Warning);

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
        using (var track = new SolidBrush(UiTheme.Button))
            g.FillRectangle(track, rect);
        var fillWidth = (int)Math.Round(rect.Width * RamDisplayModel.ClampPercent(usedPct) / 100.0);
        if (fillWidth > 0)
        {
            using var used = new SolidBrush(usedColor);
            g.FillRectangle(used, new Rectangle(rect.X, rect.Y, Math.Min(rect.Width, fillWidth), rect.Height));
        }
        using var border = new Pen(UiTheme.SubtleBorder, 1f);
        g.DrawRectangle(border, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
    }

    private static void DrawDonut(Graphics g, Rectangle rect, double usedPct, Color color, string centerText)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        var side = Math.Max(8, Math.Min(rect.Width, rect.Height));
        var box = new Rectangle(rect.X + (rect.Width - side) / 2, rect.Y + (rect.Height - side) / 2, side, side);
        using (var track = new SolidBrush(UiTheme.Button))
            g.FillEllipse(track, box);
        var sweep = (float)(RamDisplayModel.ClampPercent(usedPct) * 3.6);
        if (sweep > 0.01f && sweep < 360f)
        {
            using var brush = new SolidBrush(color);
            g.FillPie(brush, box, -90f, sweep);
        }
        else if (sweep >= 360f)
        {
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, box);
        }
        var innerSide = Math.Max(4, (int)Math.Round(side * 0.60));
        var inner = new Rectangle(box.X + (side - innerSide) / 2, box.Y + (side - innerSide) / 2, innerSide, innerSide);
        using (var hole = new SolidBrush(UiTheme.Panel))
            g.FillEllipse(hole, inner);
        using var border = new Pen(UiTheme.SubtleBorder, 1f);
        g.DrawEllipse(border, box);
        var font = innerSide >= 40 ? UiTheme.BodyBold : UiTheme.Small;
        TextRenderer.DrawText(g, centerText, font, box, UiTheme.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    private static void DrawTopRow(Graphics g, Rectangle rowRect, string name, string value)
    {
        var valueWidth = Math.Min(rowRect.Width / 2, Math.Max(20, (int)Math.Round(80 * rowRect.Height / 18f)));
        var nameRect = new Rectangle(rowRect.X, rowRect.Y, Math.Max(0, rowRect.Width - valueWidth - 4), rowRect.Height);
        var valueRect = new Rectangle(nameRect.Right, rowRect.Y, Math.Max(0, rowRect.Right - nameRect.Right), rowRect.Height);
        TextRenderer.DrawText(g, name, UiTheme.Body, nameRect, UiTheme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, value, UiTheme.Body, valueRect, UiTheme.Muted,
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
                TextRenderer.DrawText(g, Loc.Tr($"пик {FmtNum(peak)}%"), UiTheme.Small, labelRect, UiTheme.Muted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
        if (plotRect.Width <= 1 || plotRect.Height <= 1) return;

        using (var track = new SolidBrush(UiTheme.Button))
            g.FillRectangle(track, plotRect);

        using (var thresholdPen = new Pen(UiTheme.Muted, 1f) { DashStyle = DashStyle.Dash })
        {
            var y85 = plotRect.Bottom - (float)(RamDisplayModel.RamWarningPercent / 100.0 * plotRect.Height);
            g.DrawLine(thresholdPen, plotRect.Left, y85, plotRect.Right, y85);
        }

        if (list.Length == 0)
        {
            TextRenderer.DrawText(g, Loc.Tr("собираем историю…"), UiTheme.Small, plotRect, UiTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        var left = plotRect.Left + 1f;
        var right = Math.Max(left, plotRect.Right - 2f);
        var span = right - left;
        var points = new PointF[list.Length];
        for (var i = 0; i < list.Length; i++)
        {
            var x = list.Length == 1 ? (left + right) / 2f : left + i * (span / (list.Length - 1));
            var y = plotRect.Bottom - 1f - (float)(list[i] / 100.0 * (plotRect.Height - 2));
            points[i] = new PointF(x, Math.Clamp(y, plotRect.Top + 1f, plotRect.Bottom - 1f));
        }

        if (points.Length >= 2)
        {
            using var area = new GraphicsPath();
            area.StartFigure();
            area.AddLine(new PointF(points[0].X, plotRect.Bottom - 1f), points[0]);
            for (var i = 1; i < points.Length; i++) area.AddLine(points[i - 1], points[i]);
            area.AddLine(points[^1], new PointF(points[^1].X, plotRect.Bottom - 1f));
            area.CloseFigure();
            using var fill = new SolidBrush(Color.FromArgb(40, color.R, color.G, color.B));
            g.FillPath(fill, area);
        }
        else
        {
            using var dot = new SolidBrush(color);
            g.FillEllipse(dot, points[0].X - 2f, points[0].Y - 2f, 4f, 4f);
        }

        using var pen = new Pen(color, 1.5f);
        if (points.Length >= 2) g.DrawLines(pen, points);
    }

    private static string FreeText(SystemLoadSnapshot s) => s.SystemDriveTotalBytes > 0
        ? $"{ByteSize.Format(Math.Clamp(s.SystemDriveFreeBytes, 0, s.SystemDriveTotalBytes))} ({FmtNum(100.0 * s.SystemDriveFreeBytes / s.SystemDriveTotalBytes)}%)"
        : Loc.Tr("н/д");

    private static void DrawGauge(Graphics g, Rectangle rect, double percent, Color fill)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        percent = RamDisplayModel.ClampPercent(percent);
        using var track = new SolidBrush(UiTheme.Button);
        g.FillRectangle(track, rect);
        var fillWidth = (int)Math.Round(rect.Width * percent / 100.0);
        if (fillWidth > 0)
        {
            using var brush = new SolidBrush(fill);
            g.FillRectangle(brush, new Rectangle(rect.X, rect.Y, Math.Min(rect.Width, fillWidth), rect.Height));
        }
        using var border = new Pen(UiTheme.SubtleBorder, 1f);
        g.DrawRectangle(border, rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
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
