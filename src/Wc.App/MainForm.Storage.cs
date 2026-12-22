using Wc.Core.Platform;
using Wc.Core.Status;

namespace Wc.App;

public sealed partial class MainForm
{
    private TableLayoutPanel _volumeGrid = null!;
    private Panel _featuredVolume = null!;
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
        _featuredVolume = new Panel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(6, 4, 6, 6), Visible = false,
        };
        overview.Controls.Add(_featuredVolume);
        _volumeGrid = new TableLayoutPanel { Dock = DockStyle.Top, Margin = Padding.Empty, Height = 0 };
        overview.Controls.Add(_volumeGrid);
        overview.ClientSizeChanged += (_, _) => FitVolumeCards(overview.ClientSize.Width);
        return overview;
    }

    private void ShowStorageVolumes(IReadOnlyList<StorageVolume> volumes)
    {
        if (_featuredVolume.Controls.Count > 0) _featuredVolume.Controls[0].Dispose();
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        var featured = volumes.FirstOrDefault(v => string.Equals(v.Root, systemRoot, StringComparison.OrdinalIgnoreCase))
            ?? volumes.FirstOrDefault();
        if (featured is not null) _featuredVolume.Controls.Add(BuildFeaturedVolume(featured));
        _featuredVolume.Visible = featured is not null;
        _volumeGrid.SuspendLayout();
        _volumeGrid.Controls.Clear();
        foreach (var card in _volumeCards) card.Dispose();
        _volumeCards.Clear();
        foreach (var volume in volumes)
            if (volume != featured) _volumeCards.Add(BuildVolumeCard(volume));
        _volumeColumns = 0;
        _volumeNote.Text = Loc.Tr("Сведения о локальных дисках недоступны.");
        _volumeNote.Visible = volumes.Count == 0;
        _volumeGrid.Visible = _volumeCards.Count > 0;
        FitVolumeCards(_volumeGrid.Parent!.ClientSize.Width);
        _volumeGrid.ResumeLayout();
    }

    private void FitVolumeCards(int width)
    {
        if (_volumeCards.Count == 0) return;
        var scale = _volumeGrid.DeviceDpi / 96.0;
        var columns = Math.Clamp((int)(width / (324 * scale)), 1, Math.Min(3, _volumeCards.Count));
        var height = (int)Math.Round(114 * scale);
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
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Ink, BorderColor = UiTheme.Ink, FoldedCorner = true,
            Padding = new Padding(Px(26), Px(16), Px(50), Px(16)),
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = UiTheme.Ink,
            Margin = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52));
        var free = Loc.Tr($"Свободно {ByteSize.Format(volume.FreeBytes)} из {ByteSize.Format(volume.TotalBytes)}");
        var gauge = new WcDiskGauge(ByteSize.Format(volume.FreeBytes),
            volume.TotalBytes > 0 ? Math.Clamp(volume.FreeBytes / (double)volume.TotalBytes, 0, 1) : 0)
        {
            Dock = DockStyle.Fill, Margin = Padding.Empty,
            MinimumSize = new Size(0, Px(172)),
            AccessibleName = free, AccessibleRole = AccessibleRole.Graphic,
        };
        layout.Controls.Add(gauge, 0, 0);
        var details = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right,
            BackColor = UiTheme.Ink, Margin = new Padding(12, 0, 0, 0),
        };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        details.Controls.Add(new Label
        {
            Text = VolumeName(volume), AutoSize = true, UseMnemonic = false, Dock = DockStyle.Fill,
            Font = UiTheme.CardValue, ForeColor = UiTheme.InkText, Margin = new Padding(0, 0, 0, 4),
        });
        details.Controls.Add(new Label
        {
            Text = free, AutoSize = true, UseMnemonic = false, Dock = DockStyle.Fill,
            ForeColor = UiTheme.InkMuted, Margin = new Padding(0, 0, 0, 3),
        });
        details.Controls.Add(new Label
        {
            Text = Loc.Tr($"Занято {volume.UsedPercent}%"), AutoSize = true, UseMnemonic = false,
            ForeColor = UiTheme.InkMuted, Margin = new Padding(0, 0, 0, 10),
        });
        var open = MakeVolumeAction(volume, accent: true);
        open.Anchor = AnchorStyles.Left;
        details.Controls.Add(open);
        layout.Controls.Add(details, 1, 0);
        card.Controls.Add(layout);
        return card;
    }

    private Control BuildVolumeCard(StorageVolume volume)
    {
        var card = new WcSurfaceCard
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(6),
            Padding = new Padding(14, 8, 14, 8),
        };
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, BackColor = UiTheme.Panel };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(new Label
        {
            Text = VolumeName(volume), Font = UiTheme.BodyBold, ForeColor = UiTheme.Text, Dock = DockStyle.Fill,
            AutoSize = true, AutoEllipsis = true, UseMnemonic = false, Margin = Padding.Empty,
        });
        var used = Loc.Tr($"Занято {volume.UsedPercent}%");
        header.Controls.Add(UiTheme.StyleStatus(new Label
        {
            Text = used, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Right,
            Margin = new Padding(8, 0, 0, 0),
        }));
        content.Controls.Add(header);
        content.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr($"Свободно {ByteSize.Format(volume.FreeBytes)} из {ByteSize.Format(volume.TotalBytes)}"),
            AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 3, 0, 3),
        }, 0, 0));
        content.Controls.Add(new WcProgressBar
        {
            Style = ProgressBarStyle.Continuous, Value = volume.UsedPercent, Dock = DockStyle.Top,
            AccessibleName = used, Margin = new Padding(0, 0, 0, 3),
        });
        var open = MakeVolumeAction(volume, accent: false);
        open.MinimumSize = new Size(0, 30);
        open.Margin = Padding.Empty;
        open.Anchor = AnchorStyles.Left;
        content.Controls.Add(open);
        card.Controls.Add(content);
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
