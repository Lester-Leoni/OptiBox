using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;

namespace Wc.App;

/// <summary>W1: OptiBox Pulse - a small always-on-top widget with RAM / CPU / disk / network
/// gauges so the user does not have to open Task Manager. Three layouts (mini, compact,
/// expanded with 60 s history), 1 s sampling through <see cref="SystemLoadSampler"/>, no "boost"
/// buttons: it only shows facts. Hides itself while a full-screen app is in front (optional),
/// snaps to screen edges, movable with the keyboard, configurable hotkey.</summary>
public sealed class SystemLoadWidget : Form
{
    private readonly SystemLoadSampler _sampler = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly ContextMenuStrip _menu = new();
    private readonly Queue<double> _historyCpu = new();
    private readonly Queue<double> _historyRam = new();
    private const int HistorySeconds = 60;
    private SystemLoadSnapshot _snapshot = new(0, 0, 0, 0, 0, 0, 0, 0, 0, DateTime.MinValue);
    private IReadOnlyList<ProcessRow> _top = [];
    private bool _dragging;
    private Point _dragOffset;
    private int _tick;
    private bool _hiddenForFullscreen;
    private bool _hideFullscreen = true;
    private WidgetHotkey? _hotkey;
    private double _opacity = 0.92;
    private bool _showCommitBar = true;
    private int _topSampling;
    private long _topRequestSeq;

    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    /// <summary>Test seam for the process list provider (never runs on the UI thread).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<int, IReadOnlyList<ProcessRow>> TopProcessesProvider { get; set; } =
        max => ProcessService.List(max);

    internal IReadOnlyList<ProcessRow> TopProcessesSnapshot => _top;
    internal int ActiveTopSamplings => Volatile.Read(ref _topSampling);
    internal bool HasNoActivateStyle => (CreateParams.ExStyle & WS_EX_NOACTIVATE) != 0;
    internal bool HasToolWindowStyle => (CreateParams.ExStyle & WS_EX_TOOLWINDOW) != 0;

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

    public string Mode { get; private set; }
    public bool TopMostEnabled { get; private set; }
    public string HotkeyText => _hotkey?.Text ?? Loc.Tr("Нет");

    private const int HotkeyId = 0x4F42;

    public SystemLoadWidget(WidgetSettings settings)
    {
        Mode = settings.Mode;
        TopMostEnabled = settings.TopMost;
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
        AccessibleDescription = Loc.Tr("Показывает заполнение оперативной памяти, загрузку процессора и свободное место на системном диске.");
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
        Invalidate();
    }

    public void ApplySettings(WidgetSettings settings)
    {
        _opacity = Math.Clamp(settings.Opacity, 40, 100) / 100.0;
        Opacity = _opacity;
        TopMostEnabled = settings.TopMost;
        TopMost = settings.TopMost;
        _hideFullscreen = settings.HideFullscreen;
        var nextHotkey = WidgetHotkeys.Parse(settings.Hotkey);
        if (nextHotkey?.Text != _hotkey?.Text)
        {
            _hotkey = nextHotkey;
            if (IsHandleCreated) RegisterWidgetHotkey();
        }
        ApplyMode(settings.Mode);
        AccessibleDescription = Loc.Tr("Показывает заполнение оперативной памяти, загрузку процессора и свободное место на системном диске.") + " " + HotkeyText;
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

    private void ApplyModeSize()
    {
        Size = WidgetLayout.PreferredSize(Mode, _showCommitBar, CurrentDpiScale);
    }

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
        _menu.Items.Add(Loc.Tr("Открыть OptiBox"), null, (_, _) => OpenRequested?.Invoke());
        _menu.Items.Add(Loc.Tr("Скрыть виджет"), null, (_, _) => Hide());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Loc.Tr("Переместить с клавиатуры (фокус)"), null, (_, _) =>
        {
            Show();
            Activate();
            _ = Focus();
        });
    }

    private void RebuildMenuChecks()
    {
        var index = Mode switch { "mini" => 0, "expanded" => 2, _ => 1 };
        for (var i = 0; i < 3 && i < _menu.Items.Count; i++)
            if (_menu.Items[i] is ToolStripMenuItem item) item.Checked = i == index;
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
        // Never Focus()/Activate() on mouse down: WS_EX_NOACTIVATE keeps foreground focus where it was.
    }

    private void OnMouseMove(object? sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var screen = PointToScreen(e.Location);
        Location = new Point(screen.X - _dragOffset.X, screen.Y - _dragOffset.Y);
    }

    private void OnMouseUp(object? sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        SnapToEdge();
        PositionChanged?.Invoke(Left, Top);
    }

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
        try
        {
            _snapshot = _sampler.Sample();
            _tick++;
            _historyCpu.Enqueue(_snapshot.CpuPercent);
            _historyRam.Enqueue(_snapshot.RamUsedPercent);
            while (_historyCpu.Count > HistorySeconds) _historyCpu.Dequeue();
            while (_historyRam.Count > HistorySeconds) _historyRam.Dequeue();
            if ((_tick % 2 == 0 || _top.Count == 0))
                RequestTopIfNeeded(Visible && !_hiddenForFullscreen);
            UpdateFullscreenVisibility();
            Invalidate();
        }
        catch
        {
            // A failed sample must never take the widget down; the next tick retries.
        }
    }

    /// <summary>Starts a single-flight background process list refresh when (and only when) the
    /// widget is visible in expanded mode. When hidden for fullscreen the 1 s timer stays alive to
    /// detect exit from fullscreen, but no process enumeration runs.</summary>
    internal void RequestTopIfNeeded(bool visible)
    {
        if (!visible || Mode != "expanded") return;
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
        if (!_hideFullscreen) return;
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
    /// (desktop/taskbar) or the widget itself.</summary>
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
            return rect.Left <= bounds.Left + tolerance && rect.Top <= bounds.Top + tolerance
                && rect.Right >= bounds.Right - tolerance && rect.Bottom >= bounds.Bottom - tolerance;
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
        Invalidate();
    }

    internal string DescribeForAccessibility() => Describe(_snapshot);

    internal static string Describe(SystemLoadSnapshot s)
    {
        if (s.TotalRamBytes == 0) return Loc.Tr("Нет данных о нагрузке.");
        var free = s.TotalRamBytes > s.AvailableRamBytes ? s.AvailableRamBytes : 0;
        return Loc.Tr($"ОЗУ: занято {Fmt(s.UsedRamBytes)} из {Fmt(s.TotalRamBytes)} ({s.RamUsedPercent:F0}%), свободно {Fmt(free)}; ЦП: {s.CpuPercent:F0}%; диск: {DiskText(s)}; сеть: {NetText(s)}.");
    }

    private static string Fmt(ulong bytes) => ByteSize.Format((long)Math.Min(bytes, (ulong)long.MaxValue));

    private static string DiskText(SystemLoadSnapshot s) => s.DiskBusyPercent is { } d ? $"{d:F0}%" : Loc.Tr("н/д");

    private static string NetText(SystemLoadSnapshot s) => s.NetworkBytesPerSec > 0
        ? ByteSize.Format((long)s.NetworkBytesPerSec) + "/s"
        : "0 " + Loc.Tr("Б/с");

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
        var layout = WidgetLayout.Compute(Mode, ClientSize.Width, ClientSize.Height, CurrentDpiScale, _showCommitBar);
        var pad = Math.Max(0, layout.HeaderLeftRect.X);

        if (s.TotalRamBytes == 0)
        {
            TextRenderer.DrawText(g, Loc.Tr("Считываем нагрузку…"), UiTheme.Body,
                new Rectangle(pad, pad, Math.Max(0, ClientSize.Width - 2 * pad), layout.HeaderLeftRect.Height),
                UiTheme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return;
        }

        TextRenderer.DrawText(g, Loc.Tr($"ОЗУ {s.RamUsedPercent:F0}%"), UiTheme.BodyBold,
            layout.HeaderLeftRect, UiTheme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        var freeText = Loc.Tr($"свободно {Fmt(s.AvailableRamBytes)} из {Fmt(s.TotalRamBytes)}");
        TextRenderer.DrawText(g, freeText, UiTheme.Body,
            layout.FreeRamTextRect, UiTheme.Muted, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        DrawGauge(g, layout.RamGaugeRect, s.RamUsedPercent, UiTheme.Accent);

        if (Mode == "mini")
        {
            TextRenderer.DrawText(g, Loc.Tr($"ЦП {s.CpuPercent:F0}% · диск {FreeText(s)}"), UiTheme.Body,
                layout.CpuLineRect, UiTheme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            return;
        }

        var commitPct = s.CommitLimitBytes > 0 ? s.CommitTotalBytes * 100.0 / s.CommitLimitBytes : 0;
        if (layout.CommitLineRect.Width > 0)
        {
            var limitText = s.CommitLimitBytes > 0 ? Fmt(s.CommitLimitBytes) : Loc.Tr("н/д");
            var commitText = Loc.Tr($"Выделено памяти: {Fmt(s.CommitTotalBytes)} из {limitText}");
            TextRenderer.DrawText(g, commitText, UiTheme.Body, layout.CommitLineRect, UiTheme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            DrawGauge(g, layout.CommitGaugeRect, commitPct, commitPct > 90 ? UiTheme.Warning : UiTheme.Accent);
        }

        TextRenderer.DrawText(g, Loc.Tr($"ЦП {s.CpuPercent:F0}% · диск {DiskText(s)} · сеть {NetText(s)}"), UiTheme.Body,
            layout.CpuLineRect, UiTheme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        DrawGauge(g, layout.CpuGaugeRect, s.CpuPercent, UiTheme.Success);

        TextRenderer.DrawText(g, Loc.Tr($"Системный диск: свободно {FreeText(s)}"), UiTheme.Body,
            layout.DiskLineRect, UiTheme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        var diskUsed = s.SystemDriveTotalBytes > 0 ? 100.0 * (s.SystemDriveTotalBytes - s.SystemDriveFreeBytes) / s.SystemDriveTotalBytes : 0;
        DrawGauge(g, layout.DiskGaugeRect, diskUsed, diskUsed > 90 ? UiTheme.Danger : UiTheme.Warning);

        if (Mode != "expanded") return;

        DrawHistory(g, layout.History1LabelRect, layout.History1PlotRect, _historyRam, UiTheme.Accent, Loc.Tr("ОЗУ, 60 с"));
        DrawHistory(g, layout.History2LabelRect, layout.History2PlotRect, _historyCpu, UiTheme.Success, Loc.Tr("ЦП, 60 с"));
        TextRenderer.DrawText(g, Loc.Tr("Топ процессов по рабочему набору:"), UiTheme.BodyBold,
            layout.TopHeaderRect, UiTheme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        var rows = _top.Take(layout.TopRowRects.Count).ToArray();
        for (var i = 0; i < rows.Length && i < layout.TopRowRects.Count; i++)
        {
            DrawTopRow(g, layout.TopRowRects[i], $"{rows[i].Name} ({rows[i].Pid})", ByteSize.Format(rows[i].WorkingSetBytes));
        }
        if (rows.Length == 0 && layout.TopRowRects.Count > 0)
        {
            TextRenderer.DrawText(g, Loc.Tr("данные появятся через секунду"), UiTheme.Body,
                layout.TopRowRects[0], UiTheme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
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

    private static void DrawHistory(Graphics g, Rectangle labelRect, Rectangle plotRect, IEnumerable<double> values, Color color, string label)
    {
        if (labelRect.Width > 0 && labelRect.Height > 0)
            TextRenderer.DrawText(g, label, UiTheme.Body, labelRect, UiTheme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (plotRect.Width <= 0 || plotRect.Height <= 0) return;

        using var track = new SolidBrush(UiTheme.Button);
        g.FillRectangle(track, plotRect);
        var list = values.ToArray();
        if (list.Length < 2) return;
        var points = new PointF[list.Length];
        var step = plotRect.Width / (float)(list.Length - 1);
        for (var i = 0; i < list.Length; i++)
        {
            var v = Math.Clamp(list[i], 0, 100);
            points[i] = new PointF(plotRect.X + i * step, plotRect.Bottom - (float)(v / 100.0 * plotRect.Height));
        }
        using var pen = new Pen(color, 1.5f);
        g.DrawLines(pen, points);
    }

    private static string FreeText(SystemLoadSnapshot s) => s.SystemDriveTotalBytes > 0
        ? $"{ByteSize.Format(s.SystemDriveFreeBytes)} ({s.SystemDriveFreeBytes * 100.0 / s.SystemDriveTotalBytes:F0}%)"
        : Loc.Tr("н/д");

    private static void DrawGauge(Graphics g, Rectangle rect, double percent, Color fill)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        percent = double.IsNaN(percent) ? 0 : Math.Clamp(percent, 0, 100);
        using var track = new SolidBrush(UiTheme.Button);
        g.FillRectangle(track, rect);
        var fillWidth = (int)Math.Round(rect.Width * percent / 100.0);
        if (fillWidth > 0)
        {
            using var brush = new SolidBrush(fill);
            g.FillRectangle(brush, new Rectangle(rect.X, rect.Y, Math.Min(rect.Width, fillWidth), rect.Height));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _topRequestSeq);
            _timer.Stop();
            _timer.Dispose();
            _menu.Dispose();
            _sampler.Dispose();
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder className, int maxCount);
}
