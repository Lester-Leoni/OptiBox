using System.Drawing.Drawing2D;

namespace Wc.App;

internal sealed record CommandPaletteItem(
    string Title,
    string Subtitle,
    WcIconKind Icon,
    string Shortcut,
    Action Execute);

/// <summary>
/// Frameless Raycast-style Ctrl+K command palette for fast keyboard navigation across sections
/// and read-only/safe commands. Never bypasses UAC confirmations or deletes anything directly.
/// </summary>
internal sealed class CommandPaletteDialog : Form
{
    private readonly IReadOnlyList<CommandPaletteItem> _allItems;
    private readonly List<CommandPaletteItem> _filtered = [];
    private readonly TextBox _input;
    private readonly ListBox _list;
    private CommandPaletteItem? _selected;

    internal CommandPaletteItem? SelectedCommand => _selected;

    internal static IReadOnlyList<CommandPaletteItem> FilterItems(
        IReadOnlyList<CommandPaletteItem> items, string? query)
    {
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0) return items;
        return items
            .Where(i => i.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    internal CommandPaletteDialog(IReadOnlyList<CommandPaletteItem> items)
    {
        _allItems = items;
        Text = Loc.Tr("Командная палитра");
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;
        Size = new Size(560, 410);
        BackColor = UiTheme.Panel;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        DoubleBuffered = true;
        Padding = new Padding(1);
        AccessibleName = Loc.Tr("Командная палитра");

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = UiTheme.Panel,
            Padding = new Padding(14, 12, 14, 10),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 1));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));

        var searchRow = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Panel };
        var iconBox = new PictureBox { Dock = DockStyle.Left, Width = 28, BackColor = UiTheme.Panel };
        iconBox.Paint += (_, e) =>
        {
            e.Graphics.Clear(UiTheme.Panel);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var sz = iconBox.LogicalToDeviceUnits(16);
            WcIcons.Draw(e.Graphics, WcIconKind.Search,
                new Rectangle((iconBox.Width - sz) / 2, (iconBox.Height - sz) / 2, sz, sz), UiTheme.Accent);
        };
        _input = new TextBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = UiTheme.Panel,
            ForeColor = UiTheme.Text,
            Font = UiTheme.SectionHeading,
            PlaceholderText = Loc.Tr("Поиск раздела или команды…"),
            AccessibleName = Loc.Tr("Поиск раздела или команды…"),
        };
        var inputWrap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = UiTheme.Panel };
        inputWrap.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        inputWrap.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        inputWrap.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        inputWrap.Controls.Add(_input, 0, 1);

        var hintChip = new Label
        {
            Dock = DockStyle.Right,
            Width = 52,
            Text = "Esc",
            TextAlign = ContentAlignment.MiddleCenter,
            Font = UiTheme.Mono,
            ForeColor = UiTheme.Muted,
            BackColor = UiTheme.Panel,
        };
        searchRow.Controls.Add(inputWrap);
        searchRow.Controls.Add(iconBox);
        searchRow.Controls.Add(hintChip);

        var divider = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.SubtleBorder, Margin = new Padding(0, 0, 0, 4) };

        _list = new ListBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 46,
            IntegralHeight = false,
            BackColor = UiTheme.Panel,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            Cursor = Cursors.Hand,
        };
        UiTheme.ApplyDarkScrollbars(_list);
        _list.DrawItem += DrawCommandItem;
        _list.MouseClick += (_, e) =>
        {
            var idx = _list.IndexFromPoint(e.Location);
            if (idx >= 0 && idx < _filtered.Count) AcceptIndex(idx);
        };
        _list.MouseMove += (_, e) =>
        {
            var idx = _list.IndexFromPoint(e.Location);
            if (idx >= 0 && idx < _filtered.Count && _list.SelectedIndex != idx)
                _list.SelectedIndex = idx;
        };

        var footer = new Label
        {
            Dock = DockStyle.Fill,
            Text = $"↑↓ {Loc.Tr("выбор")}  ·  Enter {Loc.Tr("открыть")}  ·  Esc {Loc.Tr("закрыть")}",
            Font = UiTheme.Small,
            ForeColor = UiTheme.Muted,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = UiTheme.Panel,
            UseMnemonic = false,
        };

        root.Controls.Add(searchRow, 0, 0);
        root.Controls.Add(divider, 0, 1);
        root.Controls.Add(_list, 0, 2);
        root.Controls.Add(footer, 0, 3);
        Controls.Add(root);

        _input.TextChanged += (_, _) => RebuildList();
        _input.KeyDown += OnPaletteKeyDown;
        _list.KeyDown += OnPaletteKeyDown;
        RebuildList();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WindowBackdrop.ApplyRoundedCorners(this);
        var scale = DeviceDpi / 96f;
        Size = new Size((int)Math.Round(560 * scale), (int)Math.Round(410 * scale));
        _list.ItemHeight = Math.Max(42, (int)Math.Round(46 * scale));
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _input.Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var border = new Pen(UiTheme.Border, 1f);
        e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void OnPaletteKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Down)
        {
            if (_filtered.Count > 0)
                _list.SelectedIndex = Math.Min(_filtered.Count - 1, Math.Max(0, _list.SelectedIndex + 1));
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Up)
        {
            if (_filtered.Count > 0)
                _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter)
        {
            if (_list.SelectedIndex >= 0 && _list.SelectedIndex < _filtered.Count)
                AcceptIndex(_list.SelectedIndex);
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    private void RebuildList()
    {
        _filtered.Clear();
        _filtered.AddRange(FilterItems(_allItems, _input.Text));
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var item in _filtered) _list.Items.Add(item.Title);
        if (_filtered.Count > 0) _list.SelectedIndex = 0;
        _list.EndUpdate();
    }

    private void AcceptIndex(int idx)
    {
        _selected = _filtered[idx];
        DialogResult = DialogResult.OK;
        Close();
    }

    private void DrawCommandItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _filtered.Count) return;
        var g = e.Graphics;
        var item = _filtered[e.Index];
        var selected = (e.State & DrawItemState.Selected) != 0;

        using (var bg = new SolidBrush(UiTheme.Panel))
            g.FillRectangle(bg, e.Bounds);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rowRect = Rectangle.Inflate(e.Bounds, -2, -2);
        if (selected)
        {
            UiTheme.FillRoundedRect(g, rowRect, LogicalToDeviceUnits(UiTheme.RadiusChip), UiTheme.ActiveSection);
            var marker = new Rectangle(rowRect.X + 2, rowRect.Y + 8, 3, Math.Max(8, rowRect.Height - 16));
            UiTheme.FillRoundedRect(g, marker, 1, UiTheme.Accent);
        }

        var iconSize = LogicalToDeviceUnits(16);
        var iconX = rowRect.X + 12;
        var iconY = rowRect.Y + (rowRect.Height - iconSize) / 2;
        WcIcons.Draw(g, item.Icon, new Rectangle(iconX, iconY, iconSize, iconSize),
            selected ? UiTheme.Accent : UiTheme.Muted);

        var rightPad = 10;
        var shortcutW = 0;
        if (!string.IsNullOrEmpty(item.Shortcut))
        {
            var measured = TextRenderer.MeasureText(g, item.Shortcut, UiTheme.Mono,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            shortcutW = measured.Width + 14;
            var chipH = Math.Max(18, LogicalToDeviceUnits(22));
            var chipRect = new Rectangle(rowRect.Right - rightPad - shortcutW,
                rowRect.Y + (rowRect.Height - chipH) / 2, shortcutW, chipH);
            UiTheme.FillRoundedRect(g, chipRect, LogicalToDeviceUnits(6), UiTheme.Button, UiTheme.SubtleBorder);
            TextRenderer.DrawText(g, item.Shortcut, UiTheme.Mono, chipRect, UiTheme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            rightPad += shortcutW + 10;
        }

        var textX = iconX + iconSize + 12;
        var textW = Math.Max(20, rowRect.Right - rightPad - textX);
        var halfH = rowRect.Height / 2;
        TextRenderer.DrawText(g, item.Title, selected ? UiTheme.BodyBold : UiTheme.Body,
            new Rectangle(textX, rowRect.Y + 4, textW, halfH), UiTheme.Text,
            TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, item.Subtitle, UiTheme.Small,
            new Rectangle(textX, rowRect.Y + halfH + 2, textW, halfH - 4), UiTheme.Muted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
