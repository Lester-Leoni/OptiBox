using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace Wc.App;

/// <summary>
/// Dark-themed custom checkbox preserving UIA accessibility, Space toggle, and
/// exact DPI-scaled glyph geometry verified by UiControlsTests.
/// </summary>
public sealed class WcCheckBox : CheckBox
{
    internal readonly struct Glyph
    {
        public Glyph(int box, int gap, int pad, float stroke)
        {
            Box = box;
            Gap = gap;
            Pad = pad;
            Stroke = stroke;
        }

        public int Box { get; }
        public int Gap { get; }
        public int Pad { get; }
        public float Stroke { get; }
    }

    internal static Glyph GlyphFor(int dpi)
    {
        var k = dpi <= 0 ? 1.0 : dpi / 96.0;
        return new Glyph(Scale(14, k), Scale(8, k), Scale(2, k), (float)Math.Round(2 * k, 2));

        static int Scale(int pixels, double k) =>
            (int)Math.Round(pixels * k, MidpointRounding.AwayFromZero);
    }

    internal Glyph GlyphMetrics => GlyphFor(DeviceDpi);

    private bool _hover;

    public WcCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        BackColor = UiTheme.Panel;
        ForeColor = UiTheme.Muted;
        Font = UiTheme.Body;
        Cursor = Cursors.Hand;
    }

    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var m = GlyphMetrics;
        var text = TextRenderer.MeasureText(Text ?? string.Empty, Font,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        var height = Math.Max(m.Box + 2 * m.Pad, text.Height + 2 * m.Pad);
        return new Size(m.Pad + m.Box + m.Gap + text.Width + m.Pad, height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var pageBg = Parent is { BackColor.A: > 0 } p && p.BackColor != Color.Transparent ? p.BackColor : UiTheme.Panel;
        g.Clear(pageBg);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var m = GlyphMetrics;
        var box = new Rectangle(m.Pad, (Height - m.Box) / 2, m.Box, m.Box);
        var highlighted = Enabled && (Focused || _hover);
        var onInk = pageBg == UiTheme.Ink;
        var radius = Math.Max(3, m.Box / 3);
        var fillCol = CheckState != CheckState.Unchecked ? UiTheme.Lavender : onInk ? UiTheme.InkHover : UiTheme.Panel;
        var borderCol = onInk ? (highlighted ? UiTheme.Mint : UiTheme.InkMuted)
            : Checked || highlighted ? UiTheme.Accent : UiTheme.Border;
        UiTheme.FillRoundedRect(g, new Rectangle(box.X, box.Y, box.Width + 1, box.Height + 1), radius, fillCol, borderCol);

        if (Checked)
        {
            using var check = new Pen(UiTheme.CheckMark, m.Stroke)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            g.DrawLines(check,
            [
                OnBox(box, 0.22, 0.52),
                OnBox(box, 0.43, 0.72),
                OnBox(box, 0.78, 0.30),
            ]);
        }
        else if (CheckState == CheckState.Indeterminate)
        {
            using var dash = new Pen(UiTheme.CheckMark, m.Stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(dash, OnBox(box, 0.29, 0.50), OnBox(box, 0.71, 0.50));
        }

        var textRect = new Rectangle(box.Right + m.Gap, 0, Math.Max(0, Width - box.Right - m.Gap - m.Pad), Height);
        TextRenderer.DrawText(g, Text ?? string.Empty, Font, textRect,
            Enabled ? ForeColor : onInk ? UiTheme.InkMuted : UiTheme.DisabledText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(box, 1, 1), ForeColor, pageBg);
    }

    private static Point OnBox(Rectangle box, double fx, double fy) =>
        new(box.Left + (int)Math.Round(box.Width * fx), box.Top + (int)Math.Round(box.Height * fy));

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
}

/// <summary>Dark owner-drawn DropDownList ComboBox.</summary>
public sealed class WcComboBox : ComboBox
{
    private const int ArrowWidth = 26;
    private const int WmPaint = 0x000F;

    public WcComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        FlatStyle = FlatStyle.Flat;
        DrawMode = DrawMode.OwnerDrawFixed;
        BackColor = UiTheme.Surface;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ItemHeight = 20;
        Cursor = Cursors.Hand;
        UiTheme.ApplyDarkScrollbars(this);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        if ((e.State & DrawItemState.ComboBoxEdit) != 0) return;

        var selected = (e.State & DrawItemState.Selected) != 0;
        using (var bg = new SolidBrush(selected ? UiTheme.ActiveSection : UiTheme.Surface))
            e.Graphics.FillRectangle(bg, e.Bounds);

        TextRenderer.DrawText(e.Graphics, Items[e.Index]?.ToString() ?? string.Empty, Font,
            new Rectangle(e.Bounds.X + 8, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 10), e.Bounds.Height),
            selected ? UiTheme.Accent : UiTheme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == WmPaint) PaintClosedBox();
    }

    private void PaintClosedBox()
    {
        if (!IsHandleCreated || DropDownStyle != ComboBoxStyle.DropDownList) return;
        try
        {
            using var g = Graphics.FromHwnd(Handle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = ClientRectangle;
            using (var bg = new SolidBrush(UiTheme.Panel)) g.FillRectangle(bg, r);

            var active = Enabled && (Focused || DroppedDown);
            var border = !Enabled ? UiTheme.Button : active ? UiTheme.Accent : UiTheme.SubtleBorder;
            UiTheme.FillRoundedRect(g, r, LogicalToDeviceUnits(UiTheme.RadiusControl), UiTheme.Surface, border);

            TextRenderer.DrawText(g, Text ?? string.Empty, Font,
                new Rectangle(10, 0, Math.Max(0, r.Width - ArrowWidth - 10), r.Height),
                Enabled ? UiTheme.Text : UiTheme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

            var cx = r.Width - ArrowWidth / 2 - 2;
            var cy = r.Height / 2;
            using var pen = new Pen(!Enabled ? UiTheme.Button : active ? UiTheme.Accent : UiTheme.Muted, 1.6f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            g.DrawLines(pen, [new Point(cx - 4, cy - 2), new Point(cx, cy + 2), new Point(cx + 4, cy - 2)]);
        }
        catch { /* fallback */ }
    }

    protected override void OnDropDown(EventArgs e) { Invalidate(); base.OnDropDown(e); }
    protected override void OnDropDownClosed(EventArgs e) { Invalidate(); base.OnDropDownClosed(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnSelectedIndexChanged(EventArgs e) { Invalidate(); base.OnSelectedIndexChanged(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
}

/// <summary>
/// Sidebar navigation button with native vector icon rendering, rounded pill selection,
/// and left accent indicator. Avoids ugly space-padding hacks and mixed sprite .ico files.
/// </summary>
public sealed class WcNavButton : Control
{
    private bool _active;
    private bool _hover;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public WcIconKind IconKind { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            AccessibleDescription = value ? Loc.Tr("Текущий раздел") : null;
            if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
            Invalidate();
        }
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new NavigationAccessibleObject(this);

    private sealed class NavigationAccessibleObject(WcNavButton owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleStates State => base.State | (owner.Active ? AccessibleStates.Selected : AccessibleStates.None);
        public override string DefaultAction => Loc.Tr("Открыть раздел");
        public override void DoDefaultAction()
        {
            if (owner.CanSelect && !owner.IsDisposed) owner.OnClick(EventArgs.Empty);
        }
    }

    public WcNavButton(string text, WcIconKind icon)
    {
        Text = text;
        AccessibleName = text;
        TabStop = true;
        IconKind = icon;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable, true);
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.PushButton;
        BackColor = UiTheme.Sidebar;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var canvas = Parent?.BackColor ?? UiTheme.Sidebar;
        g.Clear(canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (Width < 8 || Height < 8) return;
        var inset = LogicalToDeviceUnits(2);
        var bounds = Rectangle.Inflate(ClientRectangle, -inset, -inset);
        var radius = LogicalToDeviceUnits(UiTheme.RadiusControl);
        var bg = _active ? UiTheme.ActiveSection : _hover ? UiTheme.SurfaceHover : canvas;
        UiTheme.FillRoundedRect(g, bounds, radius, bg,
            Focused ? UiTheme.Accent : null, LogicalToDeviceUnits(2));

        // Crisp 2.5px left accent marker + bold label for active navigation item.
        if (_active)
        {
            var marker = new Rectangle(bounds.Left + LogicalToDeviceUnits(4), Height / 2 - LogicalToDeviceUnits(8),
                Math.Max(2, LogicalToDeviceUnits(3)), LogicalToDeviceUnits(16));
            UiTheme.FillRoundedRect(g, marker, LogicalToDeviceUnits(1), UiTheme.Accent);
        }
        var iconSize = LogicalToDeviceUnits(16);
        var iconX = bounds.X + LogicalToDeviceUnits(14);
        var iconY = bounds.Y + (bounds.Height - iconSize) / 2;
        WcIcons.Draw(g, IconKind, new Rectangle(iconX, iconY, iconSize, iconSize), _active ? UiTheme.Accent : UiTheme.Muted);

        var textLeft = iconX + iconSize + LogicalToDeviceUnits(10);
        var textRect = new Rectangle(textLeft, bounds.Y, Math.Max(10, bounds.Right - textLeft - LogicalToDeviceUnits(8)), bounds.Height);
        var font = _active ? UiTheme.BodyBold : UiTheme.Body;
        var textColor = UiTheme.Text;
        TextRenderer.DrawText(g, Text ?? string.Empty, font, textRect, textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Modifiers == Keys.None && e.KeyCode is Keys.Enter or Keys.Space)
        {
            e.SuppressKeyPress = true;
            OnClick(EventArgs.Empty);
        }
        base.OnKeyDown(e);
    }
}

public sealed record WcCheckListItem(
    string Title,
    string? Badge = null,
    Color BadgeColor = default,
    string? RightHint = null,
    Color RightHintColor = default,
    string? Subtitle = null)
{
    public Color BadgeFill { get; init; }

    // ListBox exposes the native row text to assistive technology. Do not rely
    // solely on the owner-drawn glyph or conflate focus with checked state.
    internal bool Checked { get; init; }

    public override string ToString()
    {
        var title = string.IsNullOrWhiteSpace(Badge) ? Title : $"[{Badge}] {Title}";
        var state = Checked ? Loc.Tr("Флажок установлен") : Loc.Tr("Флажок снят");
        return string.Join(" · ", new[] { title, state, Subtitle, RightHint }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }
}

/// <summary>
/// Owner-drawn dark checklist replacing native WinForms CheckedListBox (which forcibly paints
/// bright white 13x13 system checkboxes on top of dark surfaces). Supports custom badges,
/// hover tracking, Space/Click toggling, and dark Windows scrollbars.
/// </summary>
public sealed class WcCheckList : ListBox
{
    private readonly List<WcCheckListItem> _items = [];
    private int _hoverIndex = -1;

    public event EventHandler<ItemCheckEventArgs>? ItemCheck;
    /// <summary>Raised after ItemCheck has accepted a change and the new state is readable.</summary>
    public event EventHandler? ChecksChanged;

    public WcCheckList()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        BackColor = UiTheme.Surface;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        BorderStyle = BorderStyle.FixedSingle;
        IntegralHeight = false;
        SelectionMode = SelectionMode.One;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        UpdateScaledHeight();
        UiTheme.ApplyDarkScrollbars(this);
    }

    public int ItemCount => _items.Count;

    public IReadOnlyList<WcCheckListItem> Entries => _items;

    public void ClearItems()
    {
        _items.Clear();
        _hoverIndex = -1;
        Items.Clear();
    }

    public void AddItem(WcCheckListItem item, bool isChecked = false)
    {
        var row = item with { Checked = isChecked };
        _items.Add(row);
        Items.Add(row);
    }

    public bool GetItemChecked(int index) => (uint)index < (uint)_items.Count && _items[index].Checked;

    public void SetItemChecked(int index, bool value, bool raiseEvent = true)
    {
        if (index < 0 || index >= _items.Count) return;
        var current = _items[index].Checked;
        if (current == value) return;

        var args = new ItemCheckEventArgs(index, value ? CheckState.Checked : CheckState.Unchecked,
            current ? CheckState.Checked : CheckState.Unchecked);
        if (raiseEvent) ItemCheck?.Invoke(this, args);

        var next = args.NewValue == CheckState.Checked;
        if (current == next) return;
        var row = _items[index] with { Checked = next };
        _items[index] = row;
        Items[index] = row;
        InvalidateRow(index);
        if (IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.NameChange, index);
        if (raiseEvent) ChecksChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleItem(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        SetItemChecked(index, !GetItemChecked(index));
    }

    private void UpdateScaledHeight()
    {
        var k = (DeviceDpi > 0 ? DeviceDpi : 96) / 96.0;
        ItemHeight = Math.Max(28, (int)Math.Round(32 * k));
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateScaledHeight();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var idx = IndexFromPoint(e.Location);
        if (idx >= _items.Count) idx = -1;
        if (idx != _hoverIndex)
        {
            var prev = _hoverIndex;
            _hoverIndex = idx;
            InvalidateRow(prev);
            InvalidateRow(_hoverIndex);
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        var prev = _hoverIndex;
        _hoverIndex = -1;
        InvalidateRow(prev);
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            var idx = IndexFromPoint(e.Location);
            if (idx >= 0 && idx < _items.Count)
                ToggleItem(idx);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space && SelectedIndex >= 0 && SelectedIndex < _items.Count)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            ToggleItem(SelectedIndex);
            return;
        }
        base.OnKeyDown(e);
    }

    private void InvalidateRow(int index)
    {
        if (index < 0 || index >= _items.Count || !IsHandleCreated) return;
        try { Invalidate(GetItemRectangle(index)); } catch { }
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _items.Count) return;
        var g = e.Graphics;

        var item = _items[e.Index];
        var isChecked = item.Checked;
        var isSelected = (e.State & DrawItemState.Selected) != 0;
        var isHover = e.Index == _hoverIndex;

        var rowBg = isSelected ? UiTheme.ActiveSection
            : isHover ? UiTheme.SurfaceHover
            : (e.Index % 2 == 1 ? UiTheme.AlternateRow : UiTheme.Surface);
        using (var bgBrush = new SolidBrush(rowBg))
            g.FillRectangle(bgBrush, e.Bounds);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var sep = new Pen(Color.FromArgb(30, UiTheme.Border)))
            g.DrawLine(sep, e.Bounds.Left + 8, e.Bounds.Bottom - 1, e.Bounds.Right - 8, e.Bounds.Bottom - 1);

        var k = (DeviceDpi > 0 ? DeviceDpi : 96) / 96f;
        var boxSize = Math.Max(14, (int)Math.Round(15 * k));
        var padX = (int)Math.Round(12 * k);
        var boxY = e.Bounds.Y + (e.Bounds.Height - boxSize) / 2;
        var boxRect = new Rectangle(e.Bounds.X + padX, boxY, boxSize, boxSize);

        var fillCol = isChecked ? UiTheme.Lavender : UiTheme.Panel;
        var borderCol = isChecked ? UiTheme.Accent : isHover || isSelected ? UiTheme.Muted : UiTheme.Border;
        UiTheme.FillRoundedRect(g, boxRect, Math.Max(3, boxSize / 3), fillCol, borderCol);

        if (isChecked)
        {
            using var checkPen = new Pen(UiTheme.CheckMark, Math.Max(1.6f, 2f * k))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            g.DrawLines(checkPen,
            [
                new PointF(boxRect.Left + boxRect.Width * 0.22f, boxRect.Top + boxRect.Height * 0.52f),
                new PointF(boxRect.Left + boxRect.Width * 0.43f, boxRect.Top + boxRect.Height * 0.72f),
                new PointF(boxRect.Left + boxRect.Width * 0.78f, boxRect.Top + boxRect.Height * 0.30f),
            ]);
        }

        var cursorX = boxRect.Right + (int)Math.Round(10 * k);

        // Optional leading badge pill (group / risk / ON-OFF / junk)
        if (!string.IsNullOrWhiteSpace(item.Badge))
        {
            var badgeColor = item.BadgeColor.IsEmpty ? UiTheme.Accent : UiTheme.CurrentColor(item.BadgeColor);
            var badgeFill = UiTheme.CurrentColor(item.BadgeFill);
            var measured = TextRenderer.MeasureText(g, item.Badge, UiTheme.Badge,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            var padH = (int)Math.Round(7 * k);
            var pillW = measured.Width + padH * 2;
            var pillH = Math.Max(16, (int)Math.Round(20 * k));
            var pillRect = new Rectangle(cursorX, e.Bounds.Y + (e.Bounds.Height - pillH) / 2, pillW, pillH);
            UiTheme.FillRoundedRect(g, pillRect, pillRect.Height / 2,
                badgeFill.IsEmpty ? Color.FromArgb(30, badgeColor) : badgeFill,
                badgeFill.IsEmpty ? Color.FromArgb(110, badgeColor) : null);
            var badgeText = badgeFill == UiTheme.Mint || badgeFill == UiTheme.Peach ||
                badgeFill == UiTheme.Rose || badgeFill == UiTheme.Lavender || badgeFill == UiTheme.Butter
                ? UiTheme.PastelText : badgeColor;
            TextRenderer.DrawText(g, item.Badge, UiTheme.Badge, pillRect, badgeText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            cursorX = pillRect.Right + (int)Math.Round(10 * k);
        }

        // Optional right-aligned hint (size / source)
        var rightReserve = (int)Math.Round(10 * k);
        if (!string.IsNullOrWhiteSpace(item.RightHint))
        {
            var hintSize = TextRenderer.MeasureText(g, item.RightHint, UiTheme.Small,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            var hintW = Math.Min(hintSize.Width + (int)Math.Round(12 * k), e.Bounds.Width / 3);
            var hintRect = new Rectangle(e.Bounds.Right - rightReserve - hintW, e.Bounds.Y, hintW, e.Bounds.Height);
            var hintColor = item.RightHintColor.IsEmpty ? UiTheme.Muted : UiTheme.CurrentColor(item.RightHintColor);
            TextRenderer.DrawText(g, item.RightHint, UiTheme.Small, hintRect, hintColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            rightReserve += hintW + (int)Math.Round(8 * k);
        }

        // Title (+ muted inline subtitle if provided)
        var availW = Math.Max(20, e.Bounds.Right - rightReserve - cursorX);
        var titleText = string.IsNullOrWhiteSpace(item.Subtitle)
            ? item.Title
            : $"{item.Title}  ·  {item.Subtitle}";
        var titleRect = new Rectangle(cursorX, e.Bounds.Y, availW, e.Bounds.Height);
        TextRenderer.DrawText(g, titleText, isSelected ? UiTheme.BodyBold : UiTheme.Body, titleRect, UiTheme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}

/// <summary>Dark owner-drawn plain list (journal sessions, restore points, exclusions).</summary>
public sealed class WcDarkListBox : ListBox
{
    public WcDarkListBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        BackColor = UiTheme.Surface;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Mono;
        BorderStyle = BorderStyle.FixedSingle;
        IntegralHeight = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        UpdateScaledHeight();
        UiTheme.ApplyDarkScrollbars(this);
    }

    private void UpdateScaledHeight()
    {
        var k = (DeviceDpi > 0 ? DeviceDpi : 96) / 96.0;
        ItemHeight = Math.Max(26, (int)Math.Round(29 * k));
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        UpdateScaledHeight();
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        var g = e.Graphics;
        var selected = (e.State & DrawItemState.Selected) != 0;
        var bg = selected ? UiTheme.ActiveSection : (e.Index % 2 == 1 ? UiTheme.AlternateRow : UiTheme.Surface);
        using (var br = new SolidBrush(bg)) g.FillRectangle(br, e.Bounds);

        if (selected)
        {
            using var accentBar = new SolidBrush(UiTheme.Accent);
            g.FillRectangle(accentBar, e.Bounds.X, e.Bounds.Y + 4, 3, Math.Max(4, e.Bounds.Height - 8));
        }

        var text = Items[e.Index]?.ToString() ?? string.Empty;
        var textRect = new Rectangle(e.Bounds.X + 12, e.Bounds.Y, Math.Max(10, e.Bounds.Width - 20), e.Bounds.Height);
        TextRenderer.DrawText(g, text, Font, textRect, selected ? UiTheme.Text : UiTheme.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }
}

/// <summary>Dark search input with vector magnifying glass icon and proper border.</summary>
public sealed class WcSearchBox : Panel
{
    public TextBox Input { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string SearchText
    {
        get => Input.Text;
        set => Input.Text = value;
    }

    public event EventHandler? SearchChanged;

    public WcSearchBox(string placeholder)
    {
        BackColor = UiTheme.Surface;
        Padding = new Padding(36, 4, 10, 4);
        Height = 36;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        var center = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = UiTheme.Surface,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        center.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        Input = new TextBox
        {
            BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill,
            BackColor = UiTheme.Surface,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            AccessibleName = placeholder,
            Margin = Padding.Empty,
        };
        var cue = new Label
        {
            Dock = DockStyle.Fill, Text = placeholder, TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, UseMnemonic = false, Font = UiTheme.Body,
            BackColor = UiTheme.Surface, ForeColor = UiTheme.Muted, Margin = Padding.Empty,
        };
        var host = new Panel
        {
            Dock = DockStyle.Fill, MinimumSize = new Size(0, Input.PreferredHeight), Margin = Padding.Empty,
        };
        host.Controls.Add(Input);
        host.Controls.Add(cue);
        cue.BringToFront();
        cue.Click += (_, _) => Input.Focus();
        void UpdateCue() => cue.Visible = !Input.Focused && Input.TextLength == 0;
        Input.TextChanged += (_, e) =>
        {
            UpdateCue();
            SearchChanged?.Invoke(this, e);
        };
        Input.GotFocus += (_, _) => { UpdateCue(); Invalidate(); };
        Input.LostFocus += (_, _) => { UpdateCue(); Invalidate(); };
        center.Controls.Add(host, 0, 1);
        Controls.Add(center);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? UiTheme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var active = Input.Focused;
        var radius = LogicalToDeviceUnits(UiTheme.RadiusControl);
        UiTheme.FillRoundedRect(g, ClientRectangle, radius, UiTheme.Surface, active ? UiTheme.Accent : UiTheme.SubtleBorder);
        var k = (DeviceDpi > 0 ? DeviceDpi : 96) / 96f;
        var sz = (int)Math.Round(16 * k);
        WcIcons.Draw(g, WcIconKind.Search, new Rectangle(11, (Height - sz) / 2, sz, sz),
            active ? UiTheme.Accent : UiTheme.Muted);
    }
}

/// <summary>Dark custom progress bar (supports Continuous 0..100 and animated Marquee).</summary>
public sealed class WcProgressBar : Control
{
    private int _value;
    private ProgressBarStyle _style = ProgressBarStyle.Marquee;
    private readonly System.Windows.Forms.Timer _marqueeTimer = new() { Interval = 30 };
    private float _marqueePhase;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? TrackColor { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? BorderColor { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? FillColor { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 100); Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ProgressBarStyle Style
    {
        get => _style;
        set
        {
            _style = value;
            _marqueeTimer.Enabled = Visible && value == ProgressBarStyle.Marquee;
            Invalidate();
        }
    }

    public void SetProgress(int? percent, Color? fillColor = null)
    {
        FillColor = fillColor;
        if (percent is null or < 0)
        {
            Style = ProgressBarStyle.Marquee;
            return;
        }
        Style = ProgressBarStyle.Continuous;
        Value = percent.Value;
    }

    public WcProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 10;
        _marqueeTimer.Tick += (_, _) =>
        {
            _marqueePhase = (_marqueePhase + 0.03f) % 1.4f;
            Invalidate();
        };
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        _marqueeTimer.Enabled = Visible && _style == ProgressBarStyle.Marquee;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _marqueeTimer.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? UiTheme.Panel);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var barH = Math.Max(8, (int)Math.Round(Height * 0.65));
        var track = new Rectangle(0, (Height - barH) / 2, Width, barH);
        var radius = Math.Max(3, barH / 2);
        UiTheme.FillRoundedRect(g, track, radius, TrackColor ?? UiTheme.Bg, BorderColor ?? UiTheme.SubtleBorder);
        var fill = FillColor ?? UiTheme.Accent;

        if (_style == ProgressBarStyle.Marquee)
        {
            var segW = Math.Max(24, (int)(Width * 0.28f));
            var x = (int)((Width + segW) * (_marqueePhase / 1.4f)) - segW;
            var clippedX = Math.Max(1, x);
            var clippedRight = Math.Min(Width - 1, x + segW);
            if (clippedRight > clippedX)
                UiTheme.FillRoundedRect(g, new Rectangle(clippedX, track.Y + 1, clippedRight - clippedX, Math.Max(4, barH - 2)),
                    Math.Max(2, radius - 1), fill);
        }
        else if (_value > 0)
        {
            var fillW = Math.Max(radius * 2, (int)Math.Round((Width - 2) * (_value / 100.0)));
            UiTheme.FillRoundedRect(g, new Rectangle(1, track.Y + 1, Math.Min(Width - 2, fillW), Math.Max(4, barH - 2)),
                Math.Max(2, radius - 1), fill);
        }
    }
}

/// <summary>Rounded container panel with subtle border and optional left accent bar.</summary>
public class WcSurfaceCard : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? LeftAccentColor { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = UiTheme.SubtleBorder;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool FoldedCorner { get; set; }

    public WcSurfaceCard()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = UiTheme.Panel;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        var canvas = Parent?.BackColor ?? UiTheme.Bg;
        g.Clear(canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var radius = LogicalToDeviceUnits(UiTheme.RadiusCard);
        UiTheme.FillRoundedRect(g, ClientRectangle, radius, BackColor, UiTheme.CurrentColor(BorderColor));
        if (ClientRectangle.Width > 8 && ClientRectangle.Height > 8)
            UiTheme.FillRoundedRect(g, Rectangle.Inflate(ClientRectangle, -1, -1), Math.Max(4, radius - 1),
                Color.Transparent, UiTheme.EdgeHighlight);
        if (LeftAccentColor is { } ac)
        {
            var inset = LogicalToDeviceUnits(18);
            var barH = Height - 2 * inset;
            if (barH > 0) UiTheme.FillRoundedRect(g,
                new Rectangle(LogicalToDeviceUnits(3), inset, LogicalToDeviceUnits(3), barH), 2, UiTheme.CurrentColor(ac));
        }
    }
}

/// <summary>Clickable alert/notice strip with a crisp vector icon.</summary>
public sealed class WcAlertStrip : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public WcIconKind IconKind { get; set; } = WcIconKind.Warning;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color Tone { get; set; } = UiTheme.Warning;

    private bool _hover;

    public WcAlertStrip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 36;
        Cursor = Cursors.Hand;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? UiTheme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var tone = UiTheme.CurrentColor(Tone);
        var fill = _hover ? Color.FromArgb(42, tone) : Color.FromArgb(24, tone);
        var border = Color.FromArgb(_hover ? 180 : 110, tone);
        UiTheme.FillRoundedRect(g, ClientRectangle, LogicalToDeviceUnits(16), fill, border);

        var k = (DeviceDpi > 0 ? DeviceDpi : 96) / 96f;
        var iconSz = (int)Math.Round(16 * k);
        WcIcons.Draw(g, IconKind, new Rectangle(12, (Height - iconSz) / 2, iconSz, iconSz), tone);

        var textRect = new Rectangle(12 + iconSz + 10, 0, Math.Max(20, Width - iconSz - 32), Height);
        TextRenderer.DrawText(g, Text ?? string.Empty, UiTheme.Body, textRect, tone,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
}

internal static class WcGridHelper
{
    internal static void PaintCheckCell(DataGridView grid, DataGridViewCellPaintingEventArgs e,
        bool canToggle, bool isChecked, bool isPending = false)
    {
        if (e.RowIndex < 0 || e.Graphics is null) return;
        e.PaintBackground(e.ClipBounds, true);
        e.Paint(e.ClipBounds, DataGridViewPaintParts.Border);

        if (!canToggle)
        {
            TextRenderer.DrawText(e.Graphics, "—", grid.Font, e.CellBounds, UiTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            e.Handled = true;
            return;
        }

        var k = (grid.DeviceDpi > 0 ? grid.DeviceDpi : 96) / 96f;
        var box = Math.Max(14, (int)Math.Round(16 * k));
        var rect = new Rectangle(
            e.CellBounds.X + (e.CellBounds.Width - box) / 2,
            e.CellBounds.Y + (e.CellBounds.Height - box) / 2,
            box, box);

        var prev = e.Graphics.SmoothingMode;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var radius = Math.Max(3, (int)Math.Round(4 * k));
        if (isChecked)
        {
            var fill = isPending ? UiTheme.Warning : UiTheme.Accent;
            UiTheme.FillRoundedRect(e.Graphics, rect, radius, fill);
            using var pen = new Pen(UiTheme.AccentText, Math.Max(1.6f, 1.8f * k))
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            var p1 = new PointF(rect.X + box * 0.24f, rect.Y + box * 0.53f);
            var p2 = new PointF(rect.X + box * 0.43f, rect.Y + box * 0.72f);
            var p3 = new PointF(rect.X + box * 0.77f, rect.Y + box * 0.30f);
            e.Graphics.DrawLines(pen, [p1, p2, p3]);
        }
        else
        {
            var border = isPending ? UiTheme.Warning : UiTheme.Muted;
            UiTheme.FillRoundedRect(e.Graphics, rect, radius, UiTheme.Surface, border);
        }
        e.Graphics.SmoothingMode = prev;
        e.Handled = true;
    }

    internal static void UpdateSortGlyphs(DataGridView grid, int sortColumn, SortOrder order)
    {
        for (int i = 0; i < grid.Columns.Count; i++)
            grid.Columns[i].HeaderCell.SortGlyphDirection = i == sortColumn ? order : SortOrder.None;
    }

    internal static (int Column, SortOrder Order) NextSort(int currentCol, SortOrder currentOrder, int clickedCol, bool numericDefaultDesc = false) =>
        currentCol == clickedCol
            ? (clickedCol, currentOrder == SortOrder.Ascending ? SortOrder.Descending : SortOrder.Ascending)
            : (clickedCol, numericDefaultDesc ? SortOrder.Descending : SortOrder.Ascending);

    internal static int CompareVersions(string a, string b)
    {
        bool emptyA = string.IsNullOrWhiteSpace(a);
        bool emptyB = string.IsNullOrWhiteSpace(b);
        if (emptyA || emptyB) return emptyA == emptyB ? 0 : emptyA ? 1 : -1;
        var pa = a.Split('.');
        var pb = b.Split('.');
        var n = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < n; i++)
        {
            var sa = i < pa.Length ? pa[i] : "0";
            var sb = i < pb.Length ? pb[i] : "0";
            var cmp = ulong.TryParse(sa, out var na) && ulong.TryParse(sb, out var nb)
                ? na.CompareTo(nb)
                : string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp;
        }
        return 0;
    }
}

/// <summary>Left-aligned Raycast-style command palette trigger pill with right Ctrl+K chip.</summary>
internal sealed class WcCommandTrigger : Control
{
    private bool _hover;

    public WcCommandTrigger()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable, true);
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleName = Loc.Tr("Командная палитра");
        BackColor = UiTheme.Surface;
        ForeColor = UiTheme.Muted;
        Font = UiTheme.Body;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? UiTheme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (Width < 16 || Height < 16) return;

        var radius = LogicalToDeviceUnits(UiTheme.RadiusControl);
        var bounds = Rectangle.Inflate(ClientRectangle, -1, -1);
        UiTheme.FillRoundedRect(g, bounds, radius,
            _hover ? UiTheme.SurfaceHover : UiTheme.Surface,
            Focused ? UiTheme.Accent : _hover ? UiTheme.Border : UiTheme.SubtleBorder,
            Focused ? 2f : 1f);

        var padX = LogicalToDeviceUnits(12);
        var iconSz = LogicalToDeviceUnits(15);
        WcIcons.Draw(g, WcIconKind.Search,
            new Rectangle(padX, (Height - iconSz) / 2, iconSz, iconSz),
            _hover || Focused ? UiTheme.Accent : UiTheme.Muted);

        const string chipText = "Ctrl+K";
        var chipW = TextRenderer.MeasureText(g, chipText, UiTheme.Mono,
            new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width + 14;
        var chipH = LogicalToDeviceUnits(22);
        var chipRect = new Rectangle(Math.Max(padX + iconSz + 24, Width - padX - chipW), (Height - chipH) / 2, chipW, chipH);
        if (chipRect.Right < Width - 2)
        {
            UiTheme.FillRoundedRect(g, chipRect, 6, UiTheme.Button, UiTheme.SubtleBorder);
            TextRenderer.DrawText(g, chipText, UiTheme.Mono, chipRect, UiTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        var textX = padX + iconSz + LogicalToDeviceUnits(10);
        var textW = Math.Max(0, chipRect.Left - textX - 8);
        if (textW > 8)
            TextRenderer.DrawText(g, Loc.Tr("Команда, правило или процесс…"), UiTheme.Body,
                new Rectangle(textX, 0, textW, Height), UiTheme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Modifiers == Keys.None && e.KeyCode is Keys.Enter or Keys.Space)
        {
            e.SuppressKeyPress = true;
            OnClick(EventArgs.Empty);
        }
        base.OnKeyDown(e);
    }
}
