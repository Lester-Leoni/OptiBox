using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Wc.App;

internal enum WcRingStyle
{
    Segmented360,
    Arc240,
}

/// <summary>
/// Unified GDI+ circular telemetry gauge (segmented 360° ring with optional concentric inner ring
/// and rounded 240° disk arc) with optional 260 ms ease-out animation that stops at 0% CPU when idle.
/// Shared by the dashboard KPI cards, storage overview, and OptiBox Pulse widget.
/// </summary>
internal sealed class WcRingGauge : Control
{
    private double _targetPercent;
    private double _displayPercent;
    private double _startPercent;
    private double? _innerPercent;
    private string _centerText = "0%";
    private string _subText = "";
    private WcRingStyle _style = WcRingStyle.Segmented360;
    private Color? _fillColor;
    private Color? _innerColor;
    private bool _onDarkCard;
    private int _animTick;
    private const int AnimTicks = 16; // ~260 ms @ 16 ms
    private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 16 };

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public WcRingStyle RingStyle
    {
        get => _style;
        set { _style = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Animate { get; set; } = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool OnDarkCard
    {
        get => _onDarkCard;
        set { _onDarkCard = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? FillColor
    {
        get => _fillColor;
        set { _fillColor = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? InnerColor
    {
        get => _innerColor;
        set { _innerColor = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double? InnerPercent
    {
        get => _innerPercent;
        set { _innerPercent = value is { } v ? Clamp01(v) : null; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string CenterText
    {
        get => _centerText;
        set { _centerText = value ?? ""; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string SubText
    {
        get => _subText;
        set { _subText = value ?? ""; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Percent
    {
        get => _targetPercent;
        set => SetValue(value, _centerText, _subText, _innerPercent);
    }

    public WcRingGauge()
    {
        TabStop = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _animTimer.Tick += (_, _) =>
        {
            _animTick++;
            if (_animTick >= AnimTicks)
            {
                _displayPercent = _targetPercent;
                _animTimer.Stop();
            }
            else
            {
                var t = _animTick / (double)AnimTicks;
                var eased = 1.0 - Math.Pow(1.0 - t, 3.0); // ease-out cubic
                _displayPercent = _startPercent + (_targetPercent - _startPercent) * eased;
            }
            Invalidate();
        };
    }

    public void SetValue(double percent, string centerText, string subText = "", double? innerPercent = null)
    {
        var clamped = Clamp01(percent);
        _centerText = centerText ?? "";
        _subText = subText ?? "";
        _innerPercent = innerPercent is { } iv ? Clamp01(iv) : null;

        if (!Animate || !Visible || !IsHandleCreated || Math.Abs(clamped - _displayPercent) < 0.25)
        {
            _startPercent = clamped;
            _displayPercent = clamped;
            _targetPercent = clamped;
            _animTimer.Stop();
            Invalidate();
            return;
        }

        _startPercent = _displayPercent;
        _targetPercent = clamped;
        _animTick = 0;
        if (!_animTimer.Enabled) _animTimer.Start();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible && _animTimer.Enabled)
        {
            _animTimer.Stop();
            _displayPercent = _targetPercent;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _animTimer.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var bg = BackColor.A > 0 && BackColor != Color.Transparent ? BackColor : (Parent?.BackColor ?? UiTheme.Panel);
        g.Clear(bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var accent = UiTheme.CurrentColor(_fillColor ?? UiTheme.Accent);
        var textCol = _onDarkCard ? UiTheme.InkText : UiTheme.Text;
        var subCol = _onDarkCard ? UiTheme.InkMuted : UiTheme.Muted;
        var trackCol = _onDarkCard ? UiTheme.InkTrack : UiTheme.Button;

        if (_style == WcRingStyle.Arc240)
            DrawArc240(g, ClientRectangle, _displayPercent, accent, trackCol, _centerText, _subText, textCol, subCol);
        else
            DrawSegmentedRing(g, ClientRectangle, _displayPercent, accent, trackCol,
                _innerPercent, UiTheme.CurrentColor(_innerColor ?? accent), _centerText, _subText, textCol, subCol);
    }

    internal static void DrawSegmentedRing(
        Graphics g,
        Rectangle bounds,
        double percent,
        Color fillColor,
        Color trackColor,
        double? innerPercent,
        Color innerColor,
        string centerText,
        string subText,
        Color textColor,
        Color subColor,
        int segments = 44)
    {
        if (bounds.Width < 16 || bounds.Height < 16) return;
        percent = Clamp01(percent);

        var side = Math.Min(bounds.Width, bounds.Height);
        var stroke = Math.Max(4f, side * 0.088f);
        var inset = stroke * 0.9f + 2f;
        var diameter = side - 2f * inset;
        if (diameter <= stroke) return;

        var cx = bounds.X + bounds.Width / 2f;
        var cy = bounds.Y + bounds.Height / 2f;
        var arcRect = new RectangleF(cx - diameter / 2f, cy - diameter / 2f, diameter, diameter);

        // Localized soft ambient halo behind active arc (subtle, never loud neon).
        if (percent > 0.5 && side >= 64)
        {
            using var glowPen = new Pen(Color.FromArgb(30, fillColor.R, fillColor.G, fillColor.B), stroke * 1.9f);
            var sweep = (float)(percent * 3.6);
            g.DrawArc(glowPen, arcRect, -90f, sweep);
        }

        // Micro-segmented 360° ring starting at 12 o'clock (-90°).
        segments = Math.Clamp(segments, 16, 60);
        var step = 360f / segments;
        var gap = Math.Min(2.4f, step * 0.30f);
        var segSweep = Math.Max(1.2f, step - gap);
        var activeCount = (int)Math.Round(percent / 100.0 * segments);

        using var trackPen = new Pen(trackColor, stroke) { StartCap = LineCap.Flat, EndCap = LineCap.Flat };
        using var activePen = new Pen(fillColor, stroke) { StartCap = LineCap.Flat, EndCap = LineCap.Flat };

        for (var i = 0; i < segments; i++)
        {
            var start = -90f + i * step + gap * 0.5f;
            g.DrawArc(i < activeCount ? activePen : trackPen, arcRect, start, segSweep);
        }

        // Optional thin concentric inner ring (e.g., Commit Charge inside RAM ring).
        if (innerPercent is { } ip && side >= 72)
        {
            var innerStroke = Math.Max(2f, stroke * 0.30f);
            var innerGap = stroke * 0.72f + innerStroke + 2f;
            var innerDiam = diameter - 2f * innerGap;
            if (innerDiam > innerStroke * 3f)
            {
                var innerRect = new RectangleF(cx - innerDiam / 2f, cy - innerDiam / 2f, innerDiam, innerDiam);
                using var innerTrackPen = new Pen(Color.FromArgb(110, trackColor.R, trackColor.G, trackColor.B), innerStroke)
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(innerTrackPen, innerRect, 0, 360);
                var innerSweep = (float)(Clamp01(ip) * 3.6);
                if (innerSweep > 0.5f)
                {
                    using var innerFillPen = new Pen(Color.FromArgb(200, innerColor.R, innerColor.G, innerColor.B), innerStroke)
                    { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawArc(innerFillPen, innerRect, -90f, innerSweep);
                }
            }
        }

        DrawCenterLabels(g, bounds, side, centerText, subText, textColor, subColor);
    }

    internal static void DrawArc240(
        Graphics g,
        Rectangle bounds,
        double percent,
        Color fillColor,
        Color trackColor,
        string centerText,
        string subText,
        Color textColor,
        Color subColor)
    {
        if (bounds.Width < 16 || bounds.Height < 16) return;
        percent = Clamp01(percent);

        var side = Math.Min(bounds.Width, bounds.Height);
        var stroke = Math.Max(6f, side * 0.085f);
        var inset = stroke * 0.7f + 2f;
        var diameter = side - 2f * inset;
        if (diameter <= stroke) return;

        var cx = bounds.X + bounds.Width / 2f;
        var cy = bounds.Y + bounds.Height / 2f + side * 0.03f;
        var arcRect = new RectangleF(cx - diameter / 2f, cy - diameter / 2f, diameter, diameter);
        const float start = 150f;
        const float totalSweep = 240f;

        using var trackPen = new Pen(trackColor, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(trackPen, arcRect, start, totalSweep);

        if (percent > 0.3)
        {
            var sweep = (float)(percent / 100.0 * totalSweep);
            using var glowPen = new Pen(Color.FromArgb(30, fillColor.R, fillColor.G, fillColor.B), stroke * 1.75f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(glowPen, arcRect, start, sweep);

            using var activePen = new Pen(fillColor, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(activePen, arcRect, start, sweep);
        }

        DrawCenterLabels(g, bounds, side, centerText, subText, textColor, subColor);
    }

    private static void DrawCenterLabels(
        Graphics g,
        Rectangle bounds,
        int side,
        string centerText,
        string subText,
        Color textColor,
        Color subColor)
    {
        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                                      TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var hasSub = !string.IsNullOrWhiteSpace(subText) && side >= 76;
        var mainFont = side >= 120 ? UiTheme.GaugeValue
            : side >= 82 ? UiTheme.CardValue
            : side >= 54 ? UiTheme.BodyBold
            : UiTheme.Small;
        var innerW = Math.Max(12, (int)(side * 0.62));
        var cx = bounds.X + (bounds.Width - innerW) / 2;

        if (!hasSub)
        {
            TextRenderer.DrawText(g, centerText, mainFont,
                new Rectangle(cx, bounds.Y, innerW, bounds.Height), textColor, flags);
            return;
        }

        var mainH = (int)(side * 0.28);
        var subH = (int)(side * 0.16);
        var topY = bounds.Y + (bounds.Height - (mainH + subH)) / 2;
        TextRenderer.DrawText(g, centerText, mainFont,
            new Rectangle(cx, topY, innerW, mainH), textColor, flags);
        TextRenderer.DrawText(g, subText, UiTheme.Small,
            new Rectangle(cx, topY + mainH - 1, innerW, subH), subColor, flags | TextFormatFlags.EndEllipsis);
    }

    private static double Clamp01(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) ? 0 : Math.Clamp(value, 0, 100);
}
