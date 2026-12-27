using System.Drawing.Drawing2D;
using Wc.Core.Network;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S4: storage health passport card inside Windows Center. All PowerShell and
/// disk history IO runs off the UI thread; UI refresh is guarded by a single-flight flag and
/// unshown/disposed checks. Missing provider data is shown as "н/д", never as 0% wear.</summary>
public sealed partial class MainForm
{
    private readonly Label _storageHealthStatus = new();
    private readonly Label _storageHealthBanner = new();
    private readonly ListView _storageHealthList = new();
    private readonly Panel _storageHealthTrend = new TrendPanel();

    private sealed class TrendPanel : Panel
    {
        public TrendPanel() { DoubleBuffered = true; }
    }
    private IReadOnlyList<StorageHealthRow> _storageHealthRows = [];
    private IReadOnlyList<StorageHealthHistoryPoint> _storageTrend = [];
    private bool _storageHealthBusy;
    private bool _storageHealthAutoLoaded;

    private Control BuildStorageHealthCard()
    {
        var card = MakeToolCard(Loc.Tr("Паспорт накопителей (SSD/NVMe)"),
            Loc.Tr("Израсходованный ресурс (износ), температура самого накопителя, наработка и статус Windows Storage. Данные читаются штатным провайдером без сторонних драйверов; где провайдер счётчики не отдаёт, показано «н/д»."));

        var body = (TableLayoutPanel)card.Controls[0];
        _storageHealthStatus.Text = Loc.Tr("Нажмите «Обновить», чтобы прочитать счётчики накопителей.");
        _storageHealthStatus.AutoSize = true;
        body.Controls.Add(_storageHealthStatus);

        _storageHealthBanner.AutoSize = true;
        _storageHealthBanner.ForeColor = UiTheme.Muted;
        _storageHealthBanner.MaximumSize = new Size(900, 0);
        body.Controls.Add(_storageHealthBanner);

        _storageHealthList.Dock = DockStyle.Fill;
        _storageHealthList.View = View.Details;
        _storageHealthList.FullRowSelect = true;
        _storageHealthList.HideSelection = false;
        _storageHealthList.MultiSelect = false;
        _storageHealthList.Height = 170;
        _storageHealthList.BackColor = UiTheme.Surface;
        _storageHealthList.ForeColor = UiTheme.Text;
        _storageHealthList.BorderStyle = BorderStyle.FixedSingle;
        UiTheme.StyleListViewHeader(_storageHealthList);
        _storageHealthList.Columns.Add(Loc.Tr("Модель"), 170);
        _storageHealthList.Columns.Add(Loc.Tr("Тип"), 50);
        _storageHealthList.Columns.Add(Loc.Tr("Здоровье"), 80);
        _storageHealthList.Columns.Add(Loc.Tr("Износ ресурса"), 90);
        _storageHealthList.Columns.Add(Loc.Tr("Температура"), 85);
        _storageHealthList.Columns.Add(Loc.Tr("Макс. температура"), 105);
        _storageHealthList.Columns.Add(Loc.Tr("Наработка"), 90);
        _storageHealthList.Columns.Add(Loc.Tr("Размер"), 90);
        UiTheme.ApplyDarkScrollbars(_storageHealthList);
        _storageHealthList.AccessibleName = Loc.Tr("Паспорт накопителей");
        _storageHealthList.SelectedIndexChanged += (_, _) => LoadSelectedTrend();
        body.Controls.Add(_storageHealthList);

        _storageHealthTrend.Height = 76;
        _storageHealthTrend.Dock = DockStyle.Top;
        _storageHealthTrend.BackColor = UiTheme.Panel;
        _storageHealthTrend.Paint += OnStorageTrendPaint;
        body.Controls.Add(_storageHealthTrend);

        var btnRefresh = SysButton(Loc.Tr("Обновить"), true, WcIconKind.Refresh);
        var btnBackup = SysButton(Loc.Tr("Открыть настройки резервного копирования"), false, WcIconKind.Guard);
        btnRefresh.Click += async (_, _) => await RunStorageHealthRefreshSafeAsync(true);
        btnBackup.Click += (_, _) => OpenSysUri("ms-settings:backup");
        body.Controls.Add(MakeButtonRow(btnRefresh, btnBackup));

        card.VisibleChanged += (_, _) =>
        {
            if (card.Visible && !_storageHealthAutoLoaded)
            {
                _storageHealthAutoLoaded = true;
                _ = RunStorageHealthRefreshSafeAsync(false);
            }
        };
        return card;
    }

    private async Task RunStorageHealthRefreshSafeAsync(bool userInitiated)
    {
        try { await RefreshStorageHealthAsync(userInitiated); }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing) _storageHealthStatus.Text = ex.Message;
        }
    }

    private async Task RefreshStorageHealthAsync(bool userInitiated)
    {
        if (_storageHealthBusy || IsDisposed || Disposing) return;
        _storageHealthBusy = true;
        OnUi(() => _storageHealthStatus.Text = Loc.Tr("Читаем счётчики Storage Reliability…"));
        try
        {
            var (rows, smart, smartDetail) = await Task.Run(() =>
            {
                var r = StorageHealthService.Read();
                var hw = HardwareHealthService.Read();
                var store = new StorageHealthHistoryStore();
                var now = DateTime.UtcNow;
                var points = new List<StorageHealthHistoryPoint>();
                foreach (var row in r)
                {
                    var key = StorageHealthHistoryStore.BuildDiskKey(row);
                    points.Add(new StorageHealthHistoryPoint(now, key, row.WearPercent, row.TemperatureCelsius));
                }
                try { store.Append(points, now); } catch { /* history write is best effort */ }
                return (r.ToArray(), hw.SmartPredictFailure, hw.SmartDetail);
            });

            if (IsDisposed || Disposing) return;
            _storageHealthRows = rows;
            _storageHealthList.Items.Clear();
            foreach (var r in rows)
            {
                var model = string.IsNullOrWhiteSpace(r.FriendlyName) ? r.PhysicalDiskName : r.FriendlyName;
                var health = string.IsNullOrWhiteSpace(r.HealthStatus) ? Loc.Tr("н/д") : r.HealthStatus;
                var wear = r.WearPercent is { } w ? $"{w:F0}%" : Loc.Tr("н/д");
                var temp = r.TemperatureCelsius is { } t ? $"{t:F1} °C" : Loc.Tr("н/д");
                var tmax = r.TemperatureMaxCelsius is { } tm ? $"{tm:F0} °C" : Loc.Tr("н/д");
                var hours = r.PowerOnHours is { } h ? $"{h:N0} ч" : Loc.Tr("н/д");
                var item = new ListViewItem(model) { Tag = r };
                item.SubItems.Add(StorageHealthSummary.FormatMediaType(r.MediaType));
                item.SubItems.Add(health);
                item.SubItems.Add(wear);
                item.SubItems.Add(temp);
                item.SubItems.Add(tmax);
                item.SubItems.Add(hours);
                item.SubItems.Add(r.SizeBytes > 0 ? ByteSize.Format(r.SizeBytes) : Loc.Tr("н/д"));
                _storageHealthList.Items.Add(item);
            }

            var summary = StorageHealthSummary.Evaluate(rows, smart);
            var levelText = summary.Level switch
            {
                StorageHealthLevel.Critical => Loc.Tr("критический"),
                StorageHealthLevel.Warning => Loc.Tr("предупреждение"),
                _ => Loc.Tr("норма"),
            };
            _storageHealthStatus.Text = rows.Length == 0
                ? Loc.Tr("Счётчики накопителей недоступны через провайдер Windows. ") + smartDetail
                : Loc.Tr($"Общее состояние: {levelText}. SMART PredictFailure: {(smart is true ? Loc.Tr("тревога") : smart is false ? Loc.Tr("норма") : Loc.Tr("н/д"))} — {smartDetail}");

            _storageHealthBanner.ForeColor = summary.Level switch
            {
                StorageHealthLevel.Critical => UiTheme.Danger,
                StorageHealthLevel.Warning => UiTheme.Warning,
                _ => UiTheme.Success,
            };
            _storageHealthBanner.Text = summary.BannerTexts.Length > 0
                ? string.Join(" ", summary.BannerTexts)
                : Loc.Tr("Существенных предупреждений по порогам износа и температуры нет.");

            if (rows.Length > 0)
            {
                if (_storageHealthList.Items.Count > 0) _storageHealthList.Items[0].Selected = true;
            }
            else LoadSelectedTrend();
            if (userInitiated) SysLog(Loc.Tr("Паспорт накопителей обновлён. Накопителей: ") + rows.Length);
        }
        finally { _storageHealthBusy = false; }
    }

    private void LoadSelectedTrend()
    {
        try
        {
            if (_storageHealthList.SelectedItems.Count != 1 || _storageHealthList.SelectedItems[0].Tag is not StorageHealthRow row)
            {
                _storageTrend = [];
                _storageHealthTrend.Invalidate();
                return;
            }
            var key = StorageHealthHistoryStore.BuildDiskKey(row);
            _storageTrend = new StorageHealthHistoryStore().Read(key, 60).ToArray();
            _storageHealthTrend.Invalidate();
        }
        catch { _storageTrend = []; }
    }

    private void OnStorageTrendPaint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_storageHealthTrend.BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var border = new Pen(UiTheme.SubtleBorder, 1f);
        g.DrawRectangle(border, 0, 0, Math.Max(0, _storageHealthTrend.Width - 1), Math.Max(0, _storageHealthTrend.Height - 1));
        using var track = new SolidBrush(UiTheme.Button);
        var plot = new Rectangle(8, 24, Math.Max(0, _storageHealthTrend.Width - 16), Math.Max(0, _storageHealthTrend.Height - 32));
        g.FillRectangle(track, plot);

        TextRenderer.DrawText(g, Loc.Tr("Тренд истории (шкала 0–100: износ % — акцент, температура °C — зелёный): 0% / 0 °C — 100% / 100 °C"),
            UiTheme.Small, new Rectangle(8, 4, Math.Max(0, _storageHealthTrend.Width - 16), 18),
            UiTheme.Muted, TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

        var wearPts = _storageTrend.Where(p => p.Wear.HasValue).ToArray();
        var tempPts = _storageTrend.Where(p => p.TempC.HasValue).ToArray();
        if (wearPts.Length < 2 && tempPts.Length < 2)
        {
            TextRenderer.DrawText(g, Loc.Tr("История накапливается: записи делаются не чаще одного раза в сутки"),
                UiTheme.Body, plot, UiTheme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        DrawTrendSeries(g, plot, wearPts, p => p.Wear!.Value, UiTheme.Accent);
        DrawTrendSeries(g, plot, tempPts, p => p.TempC!.Value, UiTheme.Success);
    }

    private static void DrawTrendSeries(Graphics g, Rectangle plot, IReadOnlyList<StorageHealthHistoryPoint> points,
        Func<StorageHealthHistoryPoint, double> valueOf, Color color)
    {
        if (points.Count < 2 || plot.Width <= 1 || plot.Height <= 1) return;
        var coords = new PointF[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var v = RamDisplayModel.ClampPercent(valueOf(points[i]));
            var x = plot.Left + (float)(i * (plot.Width - 1.0) / (points.Count - 1));
            var y = plot.Bottom - (float)(v / 100.0 * plot.Height);
            coords[i] = new PointF(x, y);
        }
        using var pen = new Pen(color, 1.5f);
        g.DrawLines(pen, coords);
    }
}
