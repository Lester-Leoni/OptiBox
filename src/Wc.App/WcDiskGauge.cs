using System.Drawing.Drawing2D;

namespace Wc.App;

internal sealed class WcDiskGauge : Control
{
    private readonly string _freeSpace;
    private readonly double _fractionFree;

    public WcDiskGauge(string freeSpace, double fractionFree)
    {
        _freeSpace = freeSpace;
        _fractionFree = fractionFree;
        TabStop = false;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiTheme.Ink);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var stroke = LogicalToDeviceUnits(12);
        var diameter = Math.Min(Width, Height + LogicalToDeviceUnits(14)) - 2 * stroke;
        if (diameter <= stroke) return;
        var arc = new Rectangle((Width - diameter) / 2, stroke, diameter, diameter);
        const float start = 150;
        const float sweep = 240;
        using var track = new Pen(UiTheme.InkTrack, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(track, arc, start, sweep);

        if (_fractionFree > 0)
        {
            using var gradient = new LinearGradientBrush(Rectangle.Inflate(arc, stroke, 0),
                UiTheme.Mint, UiTheme.Peach, LinearGradientMode.Horizontal)
            {
                InterpolationColors = new ColorBlend
                {
                    Colors = [UiTheme.Mint, UiTheme.Lavender, UiTheme.Peach],
                    Positions = [0, 0.58f, 1],
                },
            };
            using var fill = new Pen(gradient, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(fill, arc, start, (float)(sweep * _fractionFree));
        }

        var label = Rectangle.Inflate(arc, -stroke / 2, 0);
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var font = TextRenderer.MeasureText(g, _freeSpace, UiTheme.GaugeValue,
            new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width <= label.Width
            ? UiTheme.GaugeValue : UiTheme.CardValue;
        TextRenderer.DrawText(g, _freeSpace, font, label, UiTheme.InkText, flags);
    }
}
