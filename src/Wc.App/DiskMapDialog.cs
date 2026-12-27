using System.Diagnostics;
using System.Drawing.Drawing2D;
using Wc.Core.Clean;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S9: interactive treemap of fixed local drives. Slice-and-dice geometry is
/// pure Core math; scans run in Task.Run with cancellation and generation seq. Only real folder
/// paths can be opened or cleaned — synthetic aggregate nodes have no actions.</summary>
public sealed class DiskMapDialog : Form
{
    private sealed class DoubleCanvas : Panel
    {
        public DoubleCanvas() { DoubleBuffered = true; }
    }

    private readonly string[] _exclusions;
    private readonly WcComboBox _driveBox = new();
    private readonly Button _btnUp, _btnRefresh, _btnOpenExplorer, _btnClean;
    private readonly Label _pathLabel = new();
    private readonly Label _status = new();
    private readonly DoubleCanvas _canvas = new();
    private readonly ToolTip _toolTip = new();

    private List<DiskMapNode> _nodes = [];
    private List<(RectangleF Bounds, int NodeIndex)> _drawn = [];
    private DiskMapNode? _selected;
    private string _driveRoot = @"C:\";
    private string _currentRoot = @"C:\";
    private CancellationTokenSource? _cts;
    private int _seq;
    private bool _busy;
    private string? _hoverKey;

    public DiskMapDialog(string[]? exclusions = null)
    {
        _exclusions = exclusions ?? [];

        Text = Loc.Tr("Карта диска — диаграмма занятого места");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1080, 700);
        MinimumSize = new Size(780, 520);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        UiTheme.ApplyTitleBar(this);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12), BackColor = UiTheme.Bg };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var top = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = UiTheme.Bg };
        _driveBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _driveBox.Width = 100;
        _driveBox.AccessibleName = Loc.Tr("Диск для карты");
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.Name))
        {
            _driveBox.Items.Add(d);
            if (string.Equals(d, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
                _driveBox.SelectedIndex = _driveBox.Items.Count - 1;
        }
        if (_driveBox.SelectedIndex < 0 && _driveBox.Items.Count > 0) _driveBox.SelectedIndex = 0;
        _driveRoot = _driveBox.SelectedItem?.ToString() ?? Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        _currentRoot = _driveRoot;

        _btnUp = MakeButton(Loc.Tr("Вверх на уровень"), false, GoUp);
        _btnRefresh = MakeButton(Loc.Tr("Обновить"), false, () => LoadLevel(_currentRoot));
        _driveBox.SelectedIndexChanged += (_, _) =>
        {
            _driveRoot = _driveBox.SelectedItem?.ToString() ?? _driveRoot;
            LoadLevel(_driveRoot);
        };
        _pathLabel.AutoSize = true;
        _pathLabel.ForeColor = UiTheme.Text;
        _pathLabel.Font = UiTheme.BodyBold;
        _pathLabel.Margin = new Padding(12, 8, 0, 0);
        _pathLabel.MaximumSize = new Size(600, 0);
        _pathLabel.UseMnemonic = false;

        top.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Диск:"), AutoSize = true, Margin = new Padding(0, 8, 4, 0) }, 0, 0));
        top.Controls.Add(_driveBox);
        top.Controls.Add(_btnUp);
        top.Controls.Add(_btnRefresh);
        top.Controls.Add(_pathLabel);
        layout.Controls.Add(top, 0, 0);

        _canvas.Dock = DockStyle.Fill;
        _canvas.BackColor = UiTheme.Panel;
        _canvas.BorderStyle = BorderStyle.FixedSingle;
        _canvas.Paint += OnCanvasPaint;
        _canvas.MouseMove += OnCanvasMouseMove;
        _canvas.MouseLeave += (_, _) => { if (_hoverKey is not null) { _hoverKey = null; _toolTip.SetToolTip(_canvas, ""); } };
        _canvas.MouseDoubleClick += OnCanvasDoubleClick;
        _canvas.Click += OnCanvasClick;
        layout.Controls.Add(_canvas, 0, 1);

        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AutoSize = true, BackColor = UiTheme.Bg };
        _status.AutoSize = true;
        _status.ForeColor = UiTheme.Muted;
        _status.UseMnemonic = false;
        _status.Margin = new Padding(0, 6, 0, 4);
        bottom.Controls.Add(_status, 0, 0);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = UiTheme.Bg };
        _btnOpenExplorer = MakeButton(Loc.Tr("Открыть в Проводнике"), false, OpenSelectedInExplorer);
        _btnClean = MakeButton(Loc.Tr("Безопасная очистка в этой папке…"), false, () => { _ = CleanSelectedAsync(); });
        var close = MakeButton(Loc.Tr("Закрыть"), true, Close);
        CancelButton = close;
        actions.Controls.Add(_btnOpenExplorer);
        actions.Controls.Add(_btnClean);
        actions.Controls.Add(close);
        bottom.Controls.Add(actions, 0, 1);
        layout.Controls.Add(bottom, 0, 2);

        Controls.Add(layout);
        UpdateActionButtons();
        Shown += (_, _) => LoadLevel(_currentRoot);
    }

    private static Button MakeButton(string text, bool accent, Action click)
    {
        var b = UiTheme.StyleAction(new WcActionButton { Text = text, AutoSize = true, MinimumSize = new Size(0, 36), Padding = new Padding(10, 0, 10, 0), UseMnemonic = false, Margin = new Padding(4, 2, 6, 2) }, accent);
        b.Click += (_, _) => { try { click(); } catch (Exception ex) { MessageBox.Show(ex.Message); } };
        return b;
    }

    private void CancelActiveScan()
    {
        Interlocked.Increment(ref _seq);
        try { _cts?.Cancel(); } catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        CancelActiveScan();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelActiveScan();
            _toolTip.Dispose();
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }

    private void GoUp()
    {
        var parent = Path.GetDirectoryName(_currentRoot.TrimEnd('\\'));
        if (string.IsNullOrEmpty(parent)) parent = _driveRoot;
        if (!parent.StartsWith(_driveRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) parent = _driveRoot;
        if (!parent.EndsWith('\\')) parent += "\\";
        if (parent.Length < _driveRoot.Length) parent = _driveRoot;
        LoadLevel(parent);
    }

    private void LoadLevel(string targetRoot)
    {
        if (_busy) return;
        if (string.IsNullOrWhiteSpace(targetRoot) || !Directory.Exists(targetRoot)) { _status.Text = Loc.Tr("Папка не существует."); return; }
        CancelActiveScan();
        _cts?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var seq = Interlocked.Increment(ref _seq);
        _busy = true;
        UpdateActionButtons();
        _status.Text = Loc.Tr("Считаем размеры папок… (без обхода ссылок и скачивания облачных файлов)");
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var nodes = await Task.Run(() => DiskUsageService.ReadTree(targetRoot, 20, 12, ct), ct).ConfigureAwait(false);
                if (IsDisposed || Disposing || seq != Volatile.Read(ref _seq)) return;
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || seq != Volatile.Read(ref _seq)) return;
                    _currentRoot = targetRoot;
                    _nodes = nodes.ToList();
                    _selected = null;
                    _pathLabel.Text = _currentRoot;
                    _busy = false;
                    _status.Text = nodes.Count == 0
                        ? Loc.Tr("Подпапок для отображения не найдено (или папка пуста). Отдельные файлы внутри смотрите в Проводнике.")
                        : Loc.Tr($"Показано узлов: {nodes.Count}. * у подписи означает достигнутый лимит перечисления — размер неполный. Двойной клик входит в папку.");
                    UpdateActionButtons();
                    _canvas.Invalidate();
                }));
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && seq == Volatile.Read(ref _seq))
                {
                    _busy = false;
                    _status.Text = Loc.Tr("Сканирование остановлено.");
                    UpdateActionButtons();
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed && seq == Volatile.Read(ref _seq))
                {
                    _busy = false;
                    _status.Text = Loc.Tr("Ошибка чтения папки: ") + ex.Message;
                    UpdateActionButtons();
                }
            }
        });
    }

    private static Color BlendColor(Color baseColor, Color accent, double t)
    {
        t = Math.Clamp(t, 0, 1);
        int R(int a, int b) => (int)Math.Round(a + (b - a) * t);
        return Color.FromArgb(255, R(baseColor.R, accent.R), R(baseColor.G, accent.G), R(baseColor.B, accent.B));
    }

    private void OnCanvasPaint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_canvas.BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        _drawn.Clear();
        var w = _canvas.ClientSize.Width - 4;
        var h = _canvas.ClientSize.Height - 4;
        if (w <= 0 || h <= 0 || _nodes.Count == 0) return;

        var items = _nodes.Select((n, i) => (Key: i.ToString(System.Globalization.CultureInfo.InvariantCulture), Bytes: n.Bytes <= 0 ? 1L : n.Bytes)).ToArray();
        var rects = TreemapLayout.Compute(items, new RectangleF(2, 2, w, h), Math.Max(30, _nodes.Count));
        var maxBytes = Math.Max(1L, _nodes.Max(n => n.Bytes));
        foreach (var r in rects)
        {
            if (!int.TryParse(r.Key, out var idx) || (uint)idx >= (uint)_nodes.Count) continue;
            var node = _nodes[idx];
            _drawn.Add((r.Bounds, idx));
            var fill = node.IsSyntheticAggregate
                ? UiTheme.Button
                : BlendColor(UiTheme.Panel, UiTheme.Accent, 0.12 + 0.40 * (node.Bytes / (double)maxBytes));
            using var brush = new SolidBrush(fill);
            g.FillRectangle(brush, r.Bounds);
            using var border = new Pen(node.Bytes <= 0 ? UiTheme.Muted : UiTheme.SubtleBorder, 1f);
            g.DrawRectangle(border, r.Bounds.X, r.Bounds.Y, Math.Max(0, r.Bounds.Width - 1), Math.Max(0, r.Bounds.Height - 1));

            var rect = Rectangle.Round(r.Bounds);
            if (rect.Width >= 64 && rect.Height >= 28)
            {
                var label = (node.Truncated ? "*" : "") + node.Name + "\n" + ByteSize.Format(node.Bytes);
                TextRenderer.DrawText(g, label, UiTheme.Small, Rectangle.Inflate(rect, -3, -2),
                    UiTheme.Text, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }

    private int NodeIndexAt(Point pt)
    {
        foreach (var (bounds, idx) in _drawn)
            if (bounds.Contains(pt.X, pt.Y)) return idx;
        return -1;
    }

    private void OnCanvasMouseMove(object? sender, MouseEventArgs e)
    {
        var idx = NodeIndexAt(e.Location);
        if (idx < 0) return;
        var n = _nodes[idx];
        var key = idx.ToString(System.Globalization.CultureInfo.InvariantCulture) + n.Bytes;
        if (key != _hoverKey)
        {
            _hoverKey = key;
            _toolTip.SetToolTip(_canvas, $"{n.Name} — {ByteSize.Format(n.Bytes)} ({n.Files} файлов)" + (n.Truncated ? " *" : ""));
            if (_selected is null)
                _status.Text = $"{n.Name} · {ByteSize.Format(n.Bytes)}" + (n.IsSyntheticAggregate ? Loc.Tr(" (объединяет мелкие папки — действия недоступны)") : "");
        }
    }

    private void OnCanvasClick(object? sender, EventArgs e)
    {
        if (e is not MouseEventArgs me) return;
        var idx = NodeIndexAt(me.Location);
        if (idx < 0) return;
        _selected = _nodes[idx];
        _status.Text = $"{_selected.Name} · {ByteSize.Format(_selected.Bytes)} · {Loc.Tr($"файлов: {_selected.Files}")}"
            + (_selected.IsSyntheticAggregate ? Loc.Tr(" · синтетический узел «Остальные» — открытие/очистка недоступны") : "");
        UpdateActionButtons();
    }

    private void OnCanvasDoubleClick(object? sender, MouseEventArgs e)
    {
        var idx = NodeIndexAt(e.Location);
        if (idx < 0) return;
        var node = _nodes[idx];
        if (node.IsSyntheticAggregate || string.IsNullOrWhiteSpace(node.Path))
        {
            _status.Text = Loc.Tr("Узел «Остальные» объединяет несколько мелких папок — для действий выберите конкретную папку.");
            return;
        }
        LoadLevel(node.Path);
    }

    private void UpdateActionButtons()
    {
        var canReal = _selected is { IsSyntheticAggregate: false } && _selected.Path.Length > 0;
        if (_btnOpenExplorer is not null) _btnOpenExplorer.Enabled = canReal && !_busy;
        if (_btnClean is not null) _btnClean.Enabled = canReal && !_busy;
        if (_btnUp is not null)
        {
            var up = _currentRoot.TrimEnd('\\');
            _btnUp.Enabled = !_busy && !string.Equals(up, _driveRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && up.Length > _driveRoot.TrimEnd('\\').Length;
        }
    }

    private void OpenSelectedInExplorer()
    {
        if (_selected is not { IsSyntheticAggregate: false } node || string.IsNullOrWhiteSpace(node.Path)) return;
        var path = node.Path;
        if (!Directory.Exists(path) || SafeFileOps.IsReparsePoint(path)) { _status.Text = Loc.Tr("Папка недоступна или является ссылкой."); return; }
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new ProcessStartInfo(File.Exists(explorer) ? explorer : "explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(path);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task CleanSelectedAsync()
    {
        if (_busy || _selected is not { IsSyntheticAggregate: false } node) return;
        var path = node.Path;
        if (!CustomFolderCleanService.IsAllowedFolder(path, out var reason))
        {
            MessageBox.Show(this, Loc.Tr($"Эту папку нельзя очистить как кэш по политике безопасности ({reason}). Можно только открыть её в Проводнике."),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var rule = CustomFolderCleanService.BuildRule(path);
        var engine = new CleanEngine();
        _status.Text = Loc.Tr("Сканируем файлы старше 1 суток (без удаления)…");
        var scan = await Task.Run(() => engine.Analyze([rule], _exclusions));
        if (IsDisposed) return;
        if (scan.Cancelled) { _status.Text = Loc.Tr("Проверка остановлена."); return; }
        if (scan.Items.Count == 0) { _status.Text = Loc.Tr("Файлов старше 1 суток для очистки здесь не найдено."); return; }

        List<string> selectedIds;
        if (scan.Items.Count <= 2000)
        {
            var byPath = scan.Items.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
            var items = scan.Items.Select(i => new PathChecklistItem(i.Path, Path.GetFileName(i.Path), i.Bytes, 1, rule.Title)).ToArray();
            using var pick = new PathChecklistDialog(Loc.Tr("Выбор файлов для очистки"),
                Loc.Tr($"В папке {path} найдено файлов старше суток: {scan.Items.Count}. Отметьте конкретные файлы для перемещения в Корзину (по умолчанию ничего не выбрано)."),
                items, Loc.Tr("Переместить отмеченные файлы в Корзину"), p => scan.Items.Any(i => string.Equals(i.Path, p, StringComparison.OrdinalIgnoreCase)));
            if (pick.ShowDialog(this) != DialogResult.OK) { _status.Text = Loc.Tr("Очистка отменена — ничего не перемещено."); return; }
            selectedIds = pick.SelectedPaths.Where(byPath.ContainsKey).Select(p => byPath[p].Id).ToList();
        }
        else
        {
            using var prev = new CleanPreviewDialog(scan) { };
            prev.ShowDialog(this);
            if (MessageBox.Show(this, Loc.Tr($"Переместить в Корзину все {scan.Items.Count} файлов плана?"), Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                _status.Text = Loc.Tr("Очистка отменена пользователем.");
                return;
            }
            selectedIds = scan.Items.Select(i => i.Id).ToList();
        }

        if (selectedIds.Count == 0) { _status.Text = Loc.Tr("Ничего не выбрано — файлы не перемещались."); return; }
        _status.Text = Loc.Tr("Перемещаем выбранные файлы в Корзину…");
        var receipt = await Task.Run(() => engine.Clean(scan, [rule], selectedIds, DeleteMode.Recycle, _exclusions));
        if (IsDisposed) return;
        var moved = receipt.Items.Count(i => i.Outcome == CleanOutcome.DeletedRecycled);
        var cleanOk = moved == selectedIds.Count && receipt.AuditWriteFailures == 0 && receipt.AuditSkippedCount == 0;
        var msg = Loc.Tr($"Перемещено в Корзину {moved} из {selectedIds.Count} файлов ({ByteSize.Format(receipt.RecycledBytes)}).") +
            (cleanOk ? "" : Loc.Tr(" Часть файлов осталась (занята или отказ доступа), сбои аудита: ") + receipt.AuditWriteFailures);
        _status.Text = msg;
        MessageBox.Show(this, msg, Text, MessageBoxButtons.OK, cleanOk ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        _busy = false;
        LoadLevel(_currentRoot);
    }
}
