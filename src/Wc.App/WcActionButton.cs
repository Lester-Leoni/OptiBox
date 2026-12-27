using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Wc.App;

/// <summary>Paints a pill while retaining WinForms button input and accessibility.</summary>
internal sealed class WcActionButton : Button
{
    private const TextFormatFlags TextFlags = TextFormatFlags.SingleLine |
        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
    private bool _hover;
    private bool _pressed;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Accent { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal WcIconKind IconKind { get; set; }

    public WcActionButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        UseMnemonic = false;
    }

    private int Px(int value) => LogicalToDeviceUnits(value);

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFlags);
        var iconSpace = IconKind == WcIconKind.None ? 0 : Px(26);
        return new Size(
            Math.Max(MinimumSize.Width, text.Width + iconSpace + Padding.Horizontal + Px(12)),
            Math.Max(MinimumSize.Height, text.Height + Padding.Vertical + Px(16)));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var background = Parent?.BackColor ?? UiTheme.Bg;
        g.Clear(background);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var onInk = background == UiTheme.Ink;
        var fill = !Enabled ? (onInk ? UiTheme.InkHover : UiTheme.SurfaceHover)
            : Accent ? (_hover && !_pressed ? UiTheme.AccentHover : UiTheme.Accent)
            : onInk ? (_hover && !_pressed ? UiTheme.InkTrack : UiTheme.InkHover)
            : _hover && !_pressed ? UiTheme.ButtonHover : UiTheme.Button;
        var color = !Enabled ? (onInk ? UiTheme.InkMuted : UiTheme.DisabledText)
            : Accent ? UiTheme.AccentText : onInk ? UiTheme.InkText : UiTheme.Text;
        var border = Focused ? (Accent ? UiTheme.CheckMark : onInk ? UiTheme.Mint : UiTheme.Accent)
            : !Accent && Enabled ? (onInk ? UiTheme.InkTrack : _hover ? UiTheme.Border : UiTheme.SubtleBorder) : (Color?)null;
        var inset = Focused ? Px(2) : 1;
        var bounds = Rectangle.Inflate(ClientRectangle, -inset, -inset);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        UiTheme.FillRoundedRect(g, bounds, Px(UiTheme.RadiusControl), fill, border, Focused ? Px(2) : 1);

        var iconSize = IconKind == WcIconKind.None ? 0 : Px(16);
        var gap = iconSize == 0 ? 0 : Px(8);
        var available = Math.Max(0, Width - Padding.Horizontal - Px(8));
        var textWidth = Math.Min(Math.Max(0, available - iconSize - gap),
            TextRenderer.MeasureText(g, Text, Font, Size.Empty, TextFlags).Width);
        var x = (Width - textWidth - gap - iconSize) / 2;
        if (iconSize > 0)
            WcIcons.Draw(g, IconKind, new Rectangle(x, (Height - iconSize) / 2, iconSize, iconSize), color);
        var textBounds = new Rectangle(x + iconSize + gap, 0, textWidth, Height);
        TextRenderer.DrawText(g, Text, Font, textBounds, color,
            TextFlags | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        _pressed = e.Button == MouseButtons.Left;
        Invalidate();
        base.OnMouseDown(e);
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) _pressed = false;
        Invalidate();
        base.OnMouseCaptureChanged(e);
    }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
}
