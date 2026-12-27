using System.Diagnostics;
using Wc.Core.Platform;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S10: recall-free cloud footprint report. Never opens cloud file streams,
/// never downloads placeholders and NEVER deletes anything from a cloud folder. Handoff to
/// freeing local space happens only via Windows Explorer "Free up space" by the user.</summary>
public sealed class CloudFootprintDialog : Form
{
    private readonly WcComboBox _rootCombo = new();
    private readonly Label _localLabel = new();
    private readonly Label _cloudLabel = new();
    private readonly Label _status = new();
    private readonly ListView _filesList = new();
    private readonly Button _btnScan;
    private readonly Button _btnOpen;
    private readonly List<(string Label, string Path)> _roots = [];
    private CancellationTokenSource? _scanCts;
    private bool _busy;

    public CloudFootprintDialog()
    {
        Text = Loc.Tr("Облачный след места (без скачивания и удаления)");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1080, 680);
        MinimumSize = new Size(820, 520);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        UiTheme.ApplyTitleBar(this);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(14), BackColor = UiTheme.Bg };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var info = UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Сканер читает только метаданные каталога NTFS (атрибуты и логический размер) и НЕ открывает файловые потоки — скачивание файлов «только в облаке» при сканировании не происходит. Папки-ссылки (junction/symlink) не обходятся. OptiBox НИКОГДА не удаляет файлы из облачных папок: освобождение локальной копии делает пользователь в Проводнике командой «Освободить место»."),
            AutoSize = true, MaximumSize = new Size(1020, 0), UseMnemonic = false, Margin = new Padding(0, 0, 0, 8),
        }, 0, 0);
        layout.Controls.Add(info, 0, 0);

        var top = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, BackColor = UiTheme.Bg };
        _rootCombo.Width = 520;
        _rootCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        _rootCombo.AccessibleName = Loc.Tr("Папка синхронизации облака");
        top.Controls.Add(_rootCombo);
        top.Controls.Add(MakeButton(Loc.Tr("Обновить список"), false, () => LoadRoots()));
        top.Controls.Add(MakeButton(Loc.Tr("Выбрать папку вручную…"), false, PickManualFolder));
        _btnScan = MakeButton(Loc.Tr("Сканировать (без скачивания)"), true, () => { _ = ScanSelectedAsync(); });
        top.Controls.Add(_btnScan);
        layout.Controls.Add(top, 0, 1);

        var center = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = UiTheme.Bg };
        center.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        center.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        center.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _localLabel.AutoSize = true; _localLabel.ForeColor = UiTheme.Text; _localLabel.Font = UiTheme.BodyBold; _localLabel.UseMnemonic = false;
        _cloudLabel.AutoSize = true; _cloudLabel.ForeColor = UiTheme.Muted; _cloudLabel.UseMnemonic = false;
        center.Controls.Add(_localLabel, 0, 0);
        center.Controls.Add(_cloudLabel, 0, 1);

        _filesList.View = View.Details;
        _filesList.FullRowSelect = true;
        _filesList.Columns.Add(Loc.Tr("Крупнейшие локально доступные файлы (топ-30)"), 600);
        _filesList.Columns.Add(Loc.Tr("Логический размер"), 130);
        _filesList.Columns.Add(Loc.Tr("Категория"), 200);
        UiTheme.StyleListViewHeader(_filesList);
        UiTheme.ApplyDarkScrollbars(_filesList);
        _filesList.SelectedIndexChanged += (_, _) => { if (_btnOpen is not null) _btnOpen.Enabled = _filesList.SelectedItems.Count == 1; };
        center.Controls.Add(_filesList, 0, 2);

        _status.AutoSize = true;
        _status.ForeColor = UiTheme.Muted;
        _status.UseMnemonic = false;
        _status.Text = Loc.Tr("Выберите папку синхронизации из списка (HKCU SyncRootManager) и нажмите «Сканировать».");
        center.Controls.Add(_status, 0, 3);
        layout.Controls.Add(center, 0, 2);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = UiTheme.Bg };
        _btnOpen = MakeButton(Loc.Tr("Показать в Проводнике для операции «Освободить место»"), false, OpenSelectedInExplorer);
        _btnOpen.Enabled = false;
        bottom.Controls.Add(_btnOpen);
        var close = MakeButton(Loc.Tr("Закрыть"), false, Close);
        CancelButton = close;
        bottom.Controls.Add(close);
        layout.Controls.Add(bottom, 0, 3);

        Controls.Add(layout);
        Shown += (_, _) => LoadRoots();
    }

    private static Button MakeButton(string text, bool accent, Action click)
    {
        var b = UiTheme.StyleAction(new WcActionButton { Text = text, AutoSize = true, MinimumSize = new Size(0, 36), Padding = new Padding(10, 0, 10, 0), UseMnemonic = false, Margin = new Padding(4, 2, 6, 2) }, accent);
        b.Click += (_, _) => { try { click(); } catch (Exception ex) { MessageBox.Show(ex.Message); } };
        return b;
    }

    private void LoadRoots()
    {
        _status.Text = Loc.Tr("Читаем зарегистрированные провайдеры синхронизации из реестра…");
        _ = Task.Run(() =>
        {
            var found = CloudFootprintAnalyzer.ReadRegisteredSyncRoots();
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    _roots.Clear();
                    _roots.AddRange(found);
                    _rootCombo.Items.Clear();
                    foreach (var (label, path) in found) _rootCombo.Items.Add($"{label} — {path}");
                    if (_rootCombo.Items.Count > 0) _rootCombo.SelectedIndex = 0;
                    _status.Text = found.Count == 0
                        ? Loc.Tr("В HKCU\\…\\SyncRootManager провайдеры синхронизации не найдены — можно выбрать папку вручную (мы проверим наличие облачных атрибутов).")
                        : Loc.Tr($"Найдено папок синхронизации: {found.Count}.");
                }));
            }
            catch (InvalidOperationException) { }
        });
    }

    private void PickManualFolder()
    {
        using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Папка облачной синхронизации (проверим атрибуты Cloud Files)"), ShowNewFolderButton = false };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var path = dlg.SelectedPath;
        if (!CloudFootprintAnalyzer.IsValidSyncRootPath(path))
        {
            MessageBox.Show(this, Loc.Tr("Эта папка не подходит как корень синхронизации: нужен локальный путь вне Windows, не корень диска, не весь профиль и не сетевая папка."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _ = Task.Run(() =>
        {
            var hasCloud = CloudFootprintAnalyzer.ContainsCloudAttributes(path);
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    if (!hasCloud)
                    {
                        MessageBox.Show(this, Loc.Tr("В этой папке не обнаружены файлы провайдеров Cloud Files — обычную папку как «облако» мы не сканируем."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    if (!_roots.Any(r => string.Equals(r.Path, full, StringComparison.OrdinalIgnoreCase)))
                    {
                        _roots.Add((Path.GetFileName(full), full));
                        _rootCombo.Items.Add(Path.GetFileName(full) + " — " + full);
                    }
                    _rootCombo.SelectedIndex = _roots.FindIndex(r => string.Equals(r.Path, full, StringComparison.OrdinalIgnoreCase));
                    _status.Text = Loc.Tr("Папка добавлена. Нажмите «Сканировать (без скачивания)».");
                }));
            }
            catch (InvalidOperationException) { }
        });
    }

    private async Task ScanSelectedAsync()
    {
        if (_busy) return;
        var idx = _rootCombo.SelectedIndex;
        if ((uint)idx >= (uint)_roots.Count)
        {
            MessageBox.Show(this, Loc.Tr("Сначала выберите папку синхронизации."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var (label, path) = _roots[idx];
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;
        _busy = true;
        _btnScan.Enabled = false;
        _status.Text = Loc.Tr("Читаем метаданные облачных файлов без открытия потоков…");
        try
        {
            var summary = await Task.Run(() => CloudFootprintAnalyzer.ScanSyncRoot(path, label, ct), ct).ConfigureAwait(false);
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _localLabel.Text = Loc.Tr($"Оценка локально занятого места: ≈ {ByteSize.Format(summary.LocalAvailableBytes)} (по {summary.LocalFiles} локально доступным файлам; логический размер)");
                _cloudLabel.Text = Loc.Tr($"Логический объём файлов «только в облаке / offline» (при чтении скачаются): {ByteSize.Format(summary.CloudOnlyBytes)} в {summary.CloudOnlyFiles} файлах");
                _filesList.Items.Clear();
                foreach (var f in summary.LargestLocalFiles)
                {
                    var item = new ListViewItem(f.Path) { Tag = f.Path };
                    item.SubItems.Add(ByteSize.Format(f.Bytes));
                    item.SubItems.Add(f.CategoryLabel);
                    _filesList.Items.Add(item);
                }
                _status.Text = Loc.Tr($"Проверено файлов: {summary.FilesVisited}; пропущено неизвестных reparse-файлов (не открывались): {summary.UnknownReparseSkipped}."
                    + (summary.Truncated ? Loc.Tr(" Сканирование ограничено лимитом глубины/числа файлов — результат неполный.") : ""));
                _btnScan.Enabled = true;
                _busy = false;
            }));
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed) { _status.Text = Loc.Tr("Сканирование отменено."); _btnScan.Enabled = true; _busy = false; }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) { _status.Text = Loc.Tr("Ошибка сканирования: ") + ex.Message; _btnScan.Enabled = true; _busy = false; }
        }
    }

    private void OpenSelectedInExplorer()
    {
        string? target = null;
        if (_filesList.SelectedItems.Count == 1 && _filesList.SelectedItems[0].Tag is string fp) target = fp;
        if (string.IsNullOrWhiteSpace(target)) return;
        var folder = Path.GetDirectoryName(target);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) { _status.Text = Loc.Tr("Папка файла больше не существует."); return; }
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new ProcessStartInfo(File.Exists(explorer) ? explorer : "explorer.exe") { UseShellExecute = false };
            // Select the single chosen item ("/select," + full path as two separate ArgumentList entries).
            // If a Windows build ignores "/select," this way, Explorer simply opens the parent folder
            // (VM-15 verifies this handoff; user still gets the exact folder path below).
            psi.ArgumentList.Add("/select,");
            psi.ArgumentList.Add(target);
            Process.Start(psi)?.Dispose();
            MessageBox.Show(this,
                Loc.Tr($"Открыта папка в Проводнике:\n{folder}\n\nВ открытом Проводнике выберите файл/папку → правый клик → «Освободить место» (Free up space). Файл останется в облачном хранилище и снова скачается при открытии. OptiBox ничего не удаляет из облака."),
                Loc.Tr("Освобождение локальной копии — через Проводник"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        try { _scanCts?.Cancel(); } catch { }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _scanCts?.Cancel(); _scanCts?.Dispose(); } catch { } }
        base.Dispose(disposing);
    }
}
