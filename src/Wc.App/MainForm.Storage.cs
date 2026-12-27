using Wc.Core.Platform;
using Wc.Core.Status;

namespace Wc.App;

public sealed partial class MainForm
{
    private TableLayoutPanel _volumeGrid = null!;
    private Label _volumeNote = null!;
    private readonly List<Control> _volumeCards = [];
    private int _volumeColumns;
    private int _volumeRowHeight;

    private Control BuildStorageOverview()
    {
        var overview = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = UiTheme.Bg,
            Padding = new Padding(0, 5, 0, 10),
        };
        overview.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        overview.Controls.Add(new Label
        {
            Text = Loc.Tr("Место на дисках"), Font = UiTheme.SectionHeading, ForeColor = UiTheme.Muted,
            AutoSize = true, UseMnemonic = false, Margin = new Padding(6, 0, 6, 4),
        });
        _volumeNote = UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Определяем свободное место…"), AutoSize = true, Margin = new Padding(6, 4, 6, 10),
        }, 0, 0);
        overview.Controls.Add(_volumeNote);
        _volumeGrid = new TableLayoutPanel { Dock = DockStyle.Top, Margin = Padding.Empty, Height = 0 };
        overview.Controls.Add(_volumeGrid);
        overview.ClientSizeChanged += (_, _) => FitVolumeCards(overview.ClientSize.Width);
        return overview;
    }

    private void ShowStorageVolumes(IReadOnlyList<StorageVolume> volumes)
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        var ordered = volumes
            .OrderByDescending(v => string.Equals(v.Root, systemRoot, StringComparison.OrdinalIgnoreCase))
            .ThenBy(v => v.Root, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _volumeGrid.SuspendLayout();
        _volumeGrid.Controls.Clear();
        foreach (var card in _volumeCards) card.Dispose();
        _volumeCards.Clear();
        foreach (var volume in ordered)
            _volumeCards.Add(BuildFeaturedVolume(volume));
        _volumeColumns = 0;
        _volumeNote.Text = Loc.Tr("Сведения о локальных дисках недоступны.");
        _volumeNote.Visible = ordered.Length == 0;
        _volumeGrid.Visible = _volumeCards.Count > 0;
        FitVolumeCards(_volumeGrid.Parent!.ClientSize.Width);
        _volumeGrid.ResumeLayout();
    }

    internal static int VolumeColumnsFor(int count, int width, int dpi)
    {
        if (count <= 1) return 1;
        var safeDpi = dpi > 0 ? dpi : 96;
        return width * 96L >= 660L * safeDpi ? 2 : 1;
    }

    private void FitVolumeCards(int width)
    {
        if (_volumeCards.Count == 0) return;
        var scale = _volumeGrid.DeviceDpi / 96.0;
        var columns = VolumeColumnsFor(_volumeCards.Count, width, _volumeGrid.DeviceDpi);
        var height = (int)Math.Round(196 * scale);
        if (columns == _volumeColumns && height == _volumeRowHeight) return;
        _volumeColumns = columns;
        _volumeRowHeight = height;
        _volumeGrid.SuspendLayout();
        _volumeGrid.Controls.Clear();
        _volumeGrid.ColumnStyles.Clear();
        _volumeGrid.RowStyles.Clear();
        _volumeGrid.ColumnCount = columns;
        _volumeGrid.RowCount = (_volumeCards.Count + columns - 1) / columns;
        for (var i = 0; i < columns; i++)
            _volumeGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
        for (var i = 0; i < _volumeGrid.RowCount; i++)
            _volumeGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        _volumeGrid.Height = height * _volumeGrid.RowCount;
        for (var i = 0; i < _volumeCards.Count; i++)
            _volumeGrid.Controls.Add(_volumeCards[i], i % columns, i / columns);
        _volumeGrid.ResumeLayout();
    }

    private Control BuildFeaturedVolume(StorageVolume volume)
    {
        int Px(int value) => _volumeGrid.LogicalToDeviceUnits(value);
        var card = new WcSurfaceCard
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(6),
            BackColor = UiTheme.Panel, BorderColor = UiTheme.SubtleBorder,
            Padding = new Padding(Px(16), Px(14), Px(16), Px(14)),
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var free = Loc.Tr($"Свободно {ByteSize.Format(volume.FreeBytes)} из {ByteSize.Format(volume.TotalBytes)}");
        var usedPct = volume.TotalBytes > 0 ? Math.Clamp(volume.UsedPercent, 0, 100) : 0;
        var gauge = new WcRingGauge
        {
            Dock = DockStyle.Fill, Margin = Padding.Empty,
            BackColor = UiTheme.Panel,
            RingStyle = WcRingStyle.Arc240,
            FillColor = usedPct >= 90 ? UiTheme.Danger : usedPct >= 75 ? UiTheme.Warning : UiTheme.Accent,
            MinimumSize = new Size(0, Px(136)),
            AccessibleName = free, AccessibleRole = AccessibleRole.Graphic,
        };
        gauge.SetValue(usedPct, $"{usedPct}%", ByteSize.Format(volume.FreeBytes));
        layout.Controls.Add(gauge, 0, 0);
        var details = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = UiTheme.Panel, Margin = new Padding(Px(10), 0, 0, 0),
        };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        details.Controls.Add(new Label
        {
            Text = VolumeName(volume), AutoSize = true, UseMnemonic = false, Dock = DockStyle.Fill,
            Font = UiTheme.CardValue, ForeColor = UiTheme.Text, Margin = new Padding(0, 0, 0, 4),
        });
        details.Controls.Add(new Label
        {
            Text = free, AutoSize = true, UseMnemonic = false, Dock = DockStyle.Fill,
            ForeColor = UiTheme.Muted, Margin = new Padding(0, 0, 0, 3),
        });
        details.Controls.Add(new Label
        {
            Text = Loc.Tr($"Занято {volume.UsedPercent}%"), AutoSize = true, UseMnemonic = false,
            Font = UiTheme.Mono, ForeColor = UiTheme.Muted, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10),
        });
        var open = MakeVolumeAction(volume, accent: true);
        open.Anchor = AnchorStyles.Left;
        details.Controls.Add(open);
        layout.Controls.Add(details, 1, 0);
        card.Controls.Add(layout);
        return card;
    }

    private static string VolumeName(StorageVolume volume) => string.IsNullOrWhiteSpace(volume.Label)
        ? Loc.Tr($"Диск {volume.Letter}") : $"{volume.Letter} · {volume.Label}";

    private Button MakeVolumeAction(StorageVolume volume, bool accent)
    {
        var open = MakeAction(Loc.Tr("Анализ места"), accent, WcIconKind.Disk);
        open.AccessibleName = Loc.Tr($"Анализ места на диске {volume.Letter}");
        open.Click += (_, _) =>
        {
            using var dialog = new StorageAnalysisDialog(volume.Root, _settings.Exclusions);
            dialog.ShowDialog(this);
        };
        return open;
    }
}
