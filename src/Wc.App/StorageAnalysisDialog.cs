using System.Diagnostics;
using Wc.Core.Platform;
using Wc.Core.Status;

namespace Wc.App;

internal sealed class StorageAnalysisDialog : Form
{
    private const long LargeFileBytes = 100L * 1024 * 1024;
    private readonly string[] _exclusions;
    private readonly Label _location = new()
    {
        Dock = DockStyle.Fill, Height = 28, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft,
    };
    private readonly Label _summary = new() { AutoSize = true, UseMnemonic = false };
    private readonly ListView _results = new();
    private readonly Button _choose, _large, _duplicates, _stop, _open;
    private string _folder;
    private CancellationTokenSource? _activeScan;
    private bool _closeAfterScan;

    public StorageAnalysisDialog(string root, string[] exclusions)
    {
        _folder = root;
        _exclusions = exclusions;
        Text = Loc.Tr("Анализ места");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1040, 640);
        MinimumSize = new Size(680, 460);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        UiTheme.ApplyTitleBar(this);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(16),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < layout.RowCount; i++)
            layout.RowStyles.Add(new RowStyle(i == 3 ? SizeType.Percent : SizeType.AutoSize, i == 3 ? 100 : 0));
        _location.Font = UiTheme.BodyBold;
        layout.Controls.Add(_location, 0, 0);
        layout.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Большие файлы — от 100 МБ. Дубликаты сравниваются по содержимому."),
            AutoSize = true, UseMnemonic = false,
        }, 0, 0), 0, 1);

        _choose = ActionButton(Loc.Tr("Выбрать другую папку"), ChooseFolder);
        _large = ActionButton(Loc.Tr("Найти большие файлы"), null, accent: true);
        _large.Click += async (_, _) => await SearchAsync(duplicates: false);
        _duplicates = ActionButton(Loc.Tr("Найти дубликаты"), null);
        _duplicates.Click += async (_, _) => await SearchAsync(duplicates: true);
        _stop = ActionButton(Loc.Tr("Остановить"), Stop);
        _stop.Visible = false;
        layout.Controls.Add(ButtonRow(_choose, _large, _duplicates, _stop), 0, 2);

        _results.Dock = DockStyle.Fill;
        _results.View = View.Details;
        _results.FullRowSelect = true;
        _results.HideSelection = false;
        _results.MultiSelect = false;
        _results.BackColor = UiTheme.Surface;
        _results.ForeColor = UiTheme.Text;
        _results.BorderStyle = BorderStyle.FixedSingle;
        UiTheme.StyleListViewHeader(_results);
        _results.Columns.Add(Loc.Tr("Группа"), 0);
        _results.Columns.Add(Loc.Tr("Имя файла"), 230);
        _results.Columns.Add(Loc.Tr("Размер"), 120);
        _results.Columns.Add(Loc.Tr("Папка"), 0);
        _results.ClientSizeChanged += (_, _) => FitFolderColumn();
        UiTheme.ApplyDarkScrollbars(_results);
        layout.Controls.Add(_results, 0, 3);
        layout.Controls.Add(UiTheme.StyleMuted(_summary, 0, 0), 0, 4);

        _open = ActionButton(Loc.Tr("Открыть папку файла"), OpenFolder);
        _open.Visible = false;
        _results.SelectedIndexChanged += (_, _) => _open.Visible = _results.SelectedItems.Count == 1;
        _results.DoubleClick += (_, _) => OpenFolder();
        var close = ActionButton(Loc.Tr("Закрыть"), Close);
        CancelButton = close;
        layout.Controls.Add(ButtonRow(_open, close), 0, 5);
        layout.SizeChanged += (_, _) =>
        {
            var width = Math.Max(180, layout.ClientSize.Width - layout.Padding.Horizontal - 8);
            _summary.MaximumSize = new Size(width, 0);
        };
        Controls.Add(layout);
        ResetFolder();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_activeScan is not null && e.CloseReason == CloseReason.UserClosing)
        {
            _closeAfterScan = true;
            Stop();
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
    }

    private void ChooseFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = Loc.Tr("Выберите папку для поиска файлов"),
            UseDescriptionForTitle = true,
            SelectedPath = _folder,
            ShowNewFolderButton = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _folder = dialog.SelectedPath;
        ResetFolder();
    }

    private void ResetFolder()
    {
        _location.Text = Loc.Tr($"Папка поиска: {_folder}");
        _summary.Text = Loc.Tr("Совпадения можно открыть в Проводнике.");
        _results.Items.Clear();
    }

    private void FitFolderColumn()
    {
        _results.Columns[3].Width = Math.Max(160,
            _results.ClientSize.Width - _results.Columns[0].Width - _results.Columns[1].Width - _results.Columns[2].Width);
    }

    private async Task SearchAsync(bool duplicates)
    {
        if (_activeScan is not null) return;
        using var scan = new CancellationTokenSource();
        _activeScan = scan;
        var folder = _folder;
        _choose.Enabled = _large.Enabled = _duplicates.Enabled = false;
        _results.Items.Clear();
        _results.Columns[0].Width = duplicates ? (int)Math.Round(76 * _results.DeviceDpi / 96.0) : 0;
        FitFolderColumn();
        _stop.Enabled = _stop.Visible = true;
        _stop.Focus();
        _summary.Text = Loc.Tr("Ищем файлы…");
        try
        {
            var result = await Task.Run(() => StorageSearch.Find(folder, duplicates, LargeFileBytes, scan.Token, _exclusions));
            if (!IsDisposed) ShowResults(result);
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed) _summary.Text = Loc.Tr("Поиск остановлен.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!IsDisposed) _summary.Text = Loc.Tr("Папка недоступна. Выберите обычную папку на локальном диске.");
        }
        finally
        {
            _activeScan = null;
            if (!IsDisposed)
            {
                _choose.Enabled = _large.Enabled = _duplicates.Enabled = true;
                _stop.Visible = false;
                if (_closeAfterScan) Close();
                else if (duplicates) _duplicates.Focus();
                else _large.Focus();
            }
        }
    }

    private void Stop()
    {
        _activeScan?.Cancel();
        _stop.Enabled = false;
        _summary.Text = Loc.Tr("Останавливаем поиск…");
    }

    private void ShowResults(StorageSearchResult result)
    {
        var rows = result.Matches.Select(match =>
        {
            var file = match.File;
            var folder = Path.GetDirectoryName(file.Path)!;
            var row = new ListViewItem(match.Group > 0 ? match.Group.ToString(Loc.Culture) : "")
            {
                Tag = folder,
            };
            row.SubItems.Add(Path.GetFileName(file.Path));
            row.SubItems.Add(ByteSize.Format(file.Length));
            var relativeFolder = Path.GetRelativePath(_folder, folder);
            row.SubItems.Add(relativeFolder == "." ? Loc.Tr("Папка поиска") : relativeFolder);
            return row;
        }).ToArray();
        _results.Items.AddRange(rows);
        var notes = new List<string>
        {
            result.TotalMatches > 0
                ? Loc.Tr($"Файлов найдено: {result.TotalMatches:N0}.") : Loc.Tr("Подходящих файлов не найдено."),
        };
        if (result.Groups > 0) notes.Add(Loc.Tr($"Групп дубликатов: {result.Groups:N0}."));
        if (result.PartialGroupSize > 0)
            notes.Add(Loc.Tr($"Группа {1}: показано {rows.Length:N0} из {result.PartialGroupSize:N0} файлов."));
        else if (rows.Length < result.TotalMatches) notes.Add(Loc.Tr($"Показано: {rows.Length:N0}."));
        if (rows.Length < result.TotalMatches || result.Truncated)
            notes.Add(Loc.Tr("Достигнут предел поиска. Выберите папку поменьше для полного списка."));
        if (result.Skipped > 0) notes.Add(Loc.Tr($"Не удалось сравнить файлов: {result.Skipped:N0}."));
        _summary.Text = string.Join(" ", notes);
    }

    private void OpenFolder()
    {
        if (_results.SelectedItems.Count != 1 || _results.SelectedItems[0].Tag is not string folder) return;
        if (!Directory.Exists(folder))
        {
            _summary.Text = Loc.Tr("Проводник не смог открыть папку.");
            return;
        }
        try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { _summary.Text = Loc.Tr("Проводник не смог открыть папку."); }
    }

    private static Button ActionButton(string text, Action? click, bool accent = false)
    {
        var button = UiTheme.StyleAction(new WcActionButton
        {
            Text = text, AutoSize = true, MinimumSize = new Size(0, 36),
            Padding = new Padding(10, 0, 10, 0), UseMnemonic = false,
        }, accent);
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }

    private static FlowLayoutPanel ButtonRow(params Button[] buttons)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, BackColor = UiTheme.Bg };
        row.Controls.AddRange(buttons);
        return row;
    }
}
