using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Wc.App;

/// <summary>
/// Clickable dashboard summary with a semantic status pill.
/// </summary>
public sealed class UiStatusCard : Button
{
    private bool _hover;

    [DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Caption { get; set; } = "";

    [DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Value { get; set; } = "—";

    [DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Subtitle { get; set; } = "";

    [DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Badge { get; set; } = "";

    [DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color Dot { get; set; } = UiTheme.Muted;

    [DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public WcIconKind IconKind { get; set; } = WcIconKind.None;

    public UiStatusCard(string caption, WcIconKind icon = WcIconKind.None, string subtitle = "")
    {
        BackColor = UiTheme.Panel;
        FlatStyle = FlatStyle.Flat;
        UseMnemonic = false;
        Caption = caption;
        Text = caption;
        AccessibleDescription = subtitle;
        IconKind = icon;
        Subtitle = subtitle;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? UiTheme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        int Px(int value) => LogicalToDeviceUnits(value);
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        var radius = Px(UiTheme.RadiusCard);
        UiTheme.FillRoundedRect(g, bounds, radius, _hover ? UiTheme.SurfaceHover : UiTheme.Panel,
            Focused ? UiTheme.Accent : _hover ? UiTheme.Border : UiTheme.SubtleBorder, Focused ? Px(2) : 1);
        if (!Focused && !_hover && bounds.Width > 8 && bounds.Height > 8)
            UiTheme.FillRoundedRect(g, Rectangle.Inflate(bounds, -1, -1), Math.Max(4, radius - 1),
                Color.Transparent, UiTheme.EdgeHighlight);

        var dot = UiTheme.CurrentColor(Dot);
        var tone = dot == UiTheme.Success ? UiTheme.Mint : dot == UiTheme.Warning ? UiTheme.Butter
            : dot == UiTheme.Danger ? UiTheme.Rose : dot == UiTheme.Accent ? UiTheme.Lavender : UiTheme.Button;
        const TextFormatFlags line = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var pad = Px(14);
        WcIcons.Draw(g, IconKind, new Rectangle(pad, Px(14), Px(17), Px(17)), dot);
        var titleX = pad + Px(25);
        TextRenderer.DrawText(g, Caption, UiTheme.BodyBold,
            new Rectangle(titleX, Px(11), Math.Max(1, Width - titleX - pad), Px(22)), UiTheme.Text, line);

        var valueWidth = TextRenderer.MeasureText(g, Value, UiTheme.BodyBold,
            new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
        var pill = new Rectangle(pad, Px(37), Math.Max(1, Math.Min(Width - 2 * pad, valueWidth + Px(20))), Px(24));
        UiTheme.FillRoundedRect(g, pill, pill.Height / 2, tone);
        TextRenderer.DrawText(g, Value, UiTheme.BodyBold, Rectangle.Inflate(pill, -Px(8), 0),
            tone == UiTheme.Button ? UiTheme.Text : UiTheme.PastelText, line);

        if (!string.IsNullOrWhiteSpace(Subtitle))
        {
            var subRect = Rectangle.FromLTRB(pad, Px(68), Math.Max(pad + 1, Width - pad), Math.Max(Px(69), Height - Px(7)));
            TextRenderer.DrawText(g, Subtitle, UiTheme.Small, subRect, UiTheme.Muted,
                TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
    }
}
