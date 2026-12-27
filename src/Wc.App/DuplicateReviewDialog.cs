using System.ComponentModel;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S3: explicit per-group review of duplicates before moving extras to the
/// Windows Recycle Bin. Every group checkbox starts UNCHECKED; the strategy panel only changes
/// which file is kept, never which groups are checked. Deletion itself is done by the caller.</summary>
public sealed class DuplicateReviewDialog : Form
{
    private sealed class GroupRow
    {
        public required string[] Candidates { get; init; }
        public required long Size { get; init; }
        public required string KeepPath { get; set; }
        public bool Checked { get; set; }
        public bool Fallback { get; set; }
    }

    private static readonly DuplicateKeepStrategy[] StrategyValues =
    [
        DuplicateKeepStrategy.ShortestPath,
        DuplicateKeepStrategy.NewestModified,
        DuplicateKeepStrategy.PreferredDirectory,
        DuplicateKeepStrategy.FirstEnumerated,
    ];

    private readonly List<GroupRow> _rows;
    private readonly CheckedListBox _groupsBox = new();
    private readonly ListBox _pathsBox = new();
    private readonly Label _pathsHeader = new();
    private readonly Label _detailLabel = new();
    private readonly Label _fallbackLabel = new();
    private readonly Label _summary = new();
    private readonly WcComboBox _strategyBox = new();
    private readonly TextBox _preferredBox = new();
    private Button _recycleButton = null!;
    private bool _syncing;
    private int _currentGroup = -1;

    public DuplicateReviewDialog(IReadOnlyList<DuplicateGroup> groups, string? preferredDirectory = null)
    {
        var validGroups = (groups ?? []).Where(g => g is not null && g.Paths.Count > 1).ToArray();
        var choices = DuplicateSelectionPlanner.Build(validGroups, DuplicateKeepStrategy.ShortestPath, null);
        _rows = new List<GroupRow>();
        for (var i = 0; i < choices.Count && i < validGroups.Length; i++)
        {
            _rows.Add(new GroupRow
            {
                Candidates = choices[i].Candidates.ToArray(),
                Size = validGroups[i].FileSizeBytes,
                KeepPath = choices[i].KeepPath,
                Checked = false,
            });
        }

        Text = Loc.Tr("Проверка дубликатов перед удалением");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1140, 700);
        MinimumSize = new Size(860, 540);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        UiTheme.ApplyTitleBar(this);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = UiTheme.Bg,
            Padding = new Padding(14),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(BuildStrategyPanel(preferredDirectory), 0, 0);

        var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = UiTheme.Bg };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = UiTheme.Bg };
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Отметьте галочкой группы, которые нужно очистить (по умолчанию все сняты)"),
            AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4),
        }, 0, 0), 0, 0);
        _groupsBox.Dock = DockStyle.Fill;
        _groupsBox.CheckOnClick = true;
        _groupsBox.BackColor = UiTheme.Surface;
        _groupsBox.ForeColor = UiTheme.Text;
        _groupsBox.BorderStyle = BorderStyle.FixedSingle;
        _groupsBox.Font = UiTheme.Body;
        UiTheme.ApplyDarkScrollbars(_groupsBox);
        _groupsBox.AccessibleName = Loc.Tr("Группы дубликатов");
        foreach (var row in _rows) _groupsBox.Items.Add(FormatGroupLine(row));
        left.Controls.Add(_groupsBox, 0, 1);
        split.Controls.Add(left, 0, 0);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = UiTheme.Bg };
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _pathsHeader.ForeColor = UiTheme.Text;
        _pathsHeader.Font = UiTheme.BodyBold;
        _pathsHeader.AutoSize = true;
        _pathsHeader.UseMnemonic = false;
        _pathsHeader.Margin = new Padding(8, 4, 0, 4);
        right.Controls.Add(_pathsHeader, 0, 0);

        _pathsBox.Dock = DockStyle.Fill;
        _pathsBox.SelectionMode = SelectionMode.One;
        _pathsBox.HorizontalScrollbar = true;
        _pathsBox.BackColor = UiTheme.Surface;
        _pathsBox.ForeColor = UiTheme.Text;
        _pathsBox.BorderStyle = BorderStyle.FixedSingle;
        _pathsBox.Font = UiTheme.Body;
        UiTheme.ApplyDarkScrollbars(_pathsBox);
        _pathsBox.AccessibleName = Loc.Tr("Файлы в группе — выберите файл для сохранения");
        right.Controls.Add(_pathsBox, 0, 1);

        _detailLabel.ForeColor = UiTheme.Muted;
        _detailLabel.Font = UiTheme.Small;
        _detailLabel.AutoSize = true;
        _detailLabel.MaximumSize = new Size(580, 0);
        _detailLabel.UseMnemonic = false;
        _detailLabel.Margin = new Padding(8, 6, 0, 0);
        _detailLabel.Text = Loc.Tr("Выберите строку в списке, чтобы оставить именно этот файл.");
        right.Controls.Add(_detailLabel, 0, 2);
        split.Controls.Add(right, 1, 0);
        layout.Controls.Add(split, 0, 1);

        layout.Controls.Add(BuildBottomPanel(), 0, 2);
        Controls.Add(layout);

        _groupsBox.SelectedIndexChanged += (_, _) =>
        {
            if (_syncing) return;
            ShowGroup(_groupsBox.SelectedIndex);
        };
        _groupsBox.ItemCheck += (_, e) =>
        {
            if (_syncing || e.Index < 0 || e.Index >= _rows.Count) return;
            _rows[e.Index].Checked = e.NewValue == CheckState.Checked;
            UpdateSummary();
        };
        _pathsBox.SelectedIndexChanged += (_, _) =>
        {
            if (_syncing || _currentGroup < 0 || _currentGroup >= _rows.Count) return;
            var idx = _pathsBox.SelectedIndex;
            if (idx < 0 || idx >= _rows[_currentGroup].Candidates.Length) return;
            _rows[_currentGroup].KeepPath = _rows[_currentGroup].Candidates[idx];
            RefreshPathMarkers();
            UpdateDetail();
            UpdateSummary();
        };

        if (_rows.Count > 0) _groupsBox.SelectedIndex = 0;
        UpdateSummary();
    }

    public IReadOnlyList<string> SelectedPathsToRecycle => _rows
        .Where(r => r.Checked)
        .SelectMany(r => r.Candidates.Where(c => !string.Equals(c, r.KeepPath, StringComparison.OrdinalIgnoreCase)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal int GroupCount => _rows.Count;
    internal bool IsGroupChecked(int index) => (uint)index < (uint)_rows.Count && _rows[index].Checked;
    internal string KeepPathForGroup(int index) => _rows[index].KeepPath;
    internal bool ConfirmEnabled => _recycleButton.Enabled;
    internal string SummaryText => _summary.Text;
    internal int FallbackGroupCount => _rows.Count(r => r.Fallback);

    private Control BuildStrategyPanel(string? preferredDirectory)
    {
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 0, 0, 8),
        };
        panel.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Оставлять копию:"), AutoSize = true, Margin = new Padding(0, 8, 6, 0),
        }, 0, 0));

        _strategyBox.Width = 220;
        _strategyBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _strategyBox.AccessibleName = Loc.Tr("Стратегия выбора остающейся копии");
        _strategyBox.Items.AddRange(
        [
            Loc.Tr("Кратчайший путь"),
            Loc.Tr("Самая новая по дате"),
            Loc.Tr("Из предпочтительной папки"),
            Loc.Tr("Первый файл в списке"),
        ]);
        _strategyBox.SelectedIndex = 0;

        _preferredBox.Width = 230;
        _preferredBox.BackColor = UiTheme.Surface;
        _preferredBox.ForeColor = UiTheme.Text;
        _preferredBox.Font = UiTheme.Body;
        _preferredBox.BorderStyle = BorderStyle.FixedSingle;
        _preferredBox.PlaceholderText = Loc.Tr("Путь к предпочтительной папке");
        _preferredBox.Text = preferredDirectory ?? "";
        _preferredBox.Margin = new Padding(4, 6, 4, 0);
        _preferredBox.AccessibleName = Loc.Tr("Предпочтительная папка");

        var browse = MakeButton(Loc.Tr("Обзор…"), false, () =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = Loc.Tr("Предпочтительная папка для оставляемых копий"),
                ShowNewFolderButton = false,
            };
            if (dlg.ShowDialog(this) == DialogResult.OK) _preferredBox.Text = dlg.SelectedPath;
        });
        browse.Margin = new Padding(0, 2, 8, 2);

        var applySelected = MakeButton(Loc.Tr("Применить правило к выбранным группам"), false, () =>
        {
            var targets = _rows.Select((r, i) => (r.Checked, i)).Where(x => x.Checked).Select(x => x.i).ToArray();
            if (targets.Length == 0)
            {
                _fallbackLabel.Text = Loc.Tr("Сначала отметьте группы галочкой или нажмите «Применить ко всем группам».");
                return;
            }
            ApplyStrategyToIndices(SelectedStrategy(), _preferredBox.Text, targets);
        });
        var applyAll = MakeButton(Loc.Tr("Применить ко всем группам"), false, () =>
            ApplyStrategyToIndices(SelectedStrategy(), _preferredBox.Text, Enumerable.Range(0, _rows.Count).ToArray()));

        panel.Controls.Add(_strategyBox);
        panel.Controls.Add(_preferredBox);
        panel.Controls.Add(browse);
        panel.Controls.Add(applySelected);
        panel.Controls.Add(applyAll);
        return panel;
    }

    private Control BuildBottomPanel()
    {
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, AutoSize = true, BackColor = UiTheme.Bg };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 4; i++) bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _fallbackLabel.AutoSize = true;
        _fallbackLabel.ForeColor = UiTheme.Warning;
        _fallbackLabel.Font = UiTheme.Small;
        _fallbackLabel.UseMnemonic = false;
        _fallbackLabel.MaximumSize = new Size(1060, 0);
        bottom.Controls.Add(_fallbackLabel, 0, 0);

        _summary.AutoSize = true;
        _summary.Font = UiTheme.BodyBold;
        _summary.ForeColor = UiTheme.Text;
        _summary.UseMnemonic = false;
        _summary.Margin = new Padding(0, 4, 0, 2);
        bottom.Controls.Add(_summary, 0, 1);

        bottom.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Файлы перемещаются в Корзину Windows, а не стираются безвозвратно. Откат — через Корзину Windows."),
            AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 6),
        }, 0, 0), 0, 2);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, BackColor = UiTheme.Bg };
        _recycleButton = MakeButton(Loc.Tr("Переместить выбранное в Корзину"), true, () =>
        {
            if (SelectedPathsToRecycle.Count == 0) return;
            DialogResult = DialogResult.OK;
            Close();
        });
        var cancel = MakeButton(Loc.Tr("Отмена"), false, Close);
        cancel.DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        buttons.Controls.Add(_recycleButton);
        buttons.Controls.Add(cancel);
        bottom.Controls.Add(buttons, 0, 3);
        return bottom;
    }

    private DuplicateKeepStrategy SelectedStrategy() =>
        (uint)_strategyBox.SelectedIndex < (uint)StrategyValues.Length ? StrategyValues[_strategyBox.SelectedIndex] : DuplicateKeepStrategy.ShortestPath;

    private void ApplyStrategyToIndices(DuplicateKeepStrategy strategy, string? preferredDirectory, IEnumerable<int> indices)
    {
        foreach (var i in indices)
        {
            if ((uint)i >= (uint)_rows.Count) continue;
            var keep = DuplicateSelectionPlanner.ChooseKeep(_rows[i].Candidates, strategy, preferredDirectory, out var fallback);
            if (keep.Length > 0) _rows[i].KeepPath = keep;
            _rows[i].Fallback = fallback;
        }
        RefreshPathMarkers();
        UpdateDetail();
        UpdateFallbackLabel();
        UpdateSummary();
    }

    internal void ApplyStrategyForTest(DuplicateKeepStrategy strategy, string? preferredDirectory, bool allGroups)
    {
        var indices = allGroups
            ? Enumerable.Range(0, _rows.Count).ToArray()
            : _rows.Select((r, i) => (r.Checked, i)).Where(x => x.Checked).Select(x => x.i).ToArray();
        ApplyStrategyToIndices(strategy, preferredDirectory, indices);
    }

    internal void SetGroupCheckedForTest(int index, bool value)
    {
        if ((uint)index >= (uint)_rows.Count) return;
        _rows[index].Checked = value;
        _groupsBox.SetItemChecked(index, value);
        UpdateSummary();
    }

    internal void SetKeepPathForTest(int groupIndex, string path)
    {
        if ((uint)groupIndex >= (uint)_rows.Count) return;
        if (!_rows[groupIndex].Candidates.Contains(path)) return;
        _rows[groupIndex].KeepPath = path;
        if (_currentGroup == groupIndex) RefreshPathMarkers();
        UpdateSummary();
    }

    private void ShowGroup(int index)
    {
        _currentGroup = index;
        _pathsBox.Items.Clear();
        if ((uint)index >= (uint)_rows.Count)
        {
            _pathsHeader.Text = Loc.Tr("Выберите группу слева.");
            _detailLabel.Text = "";
            return;
        }
        _pathsHeader.Text = Loc.Tr("Выберите файл, который нужно ОСТАВИТЬ (остальные — в Корзину, если группа отмечена):");
        RefreshPathMarkers();
        if (_rows[index].Candidates.Length > 0)
        {
            var keepIdx = Array.FindIndex(_rows[index].Candidates,
                c => string.Equals(c, _rows[index].KeepPath, StringComparison.OrdinalIgnoreCase));
            if (keepIdx >= 0)
            {
                _syncing = true;
                try { _pathsBox.SelectedIndex = keepIdx; }
                finally { _syncing = false; }
            }
        }
        UpdateDetail();
    }

    private void RefreshPathMarkers()
    {
        if (_currentGroup < 0 || _currentGroup >= _rows.Count) return;
        var keep = _rows[_currentGroup].KeepPath;
        _pathsBox.BeginUpdate();
        try
        {
            _pathsBox.Items.Clear();
            foreach (var path in _rows[_currentGroup].Candidates)
            {
                var marker = string.Equals(path, keep, StringComparison.OrdinalIgnoreCase)
                    ? Loc.Tr("ОСТАВИТЬ →   ") : Loc.Tr("В Корзину    ");
                _pathsBox.Items.Add(marker + path);
            }
        }
        finally { _pathsBox.EndUpdate(); }
    }

    private void UpdateDetail()
    {
        if (_currentGroup < 0 || _currentGroup >= _rows.Count) return;
        var row = _rows[_currentGroup];
        var keepName = row.KeepPath.Length > 0 ? Path.GetFileName(row.KeepPath) : "—";
        var status = row.Checked
            ? Loc.Tr($"группа отмечена: оставим «{keepName}», в Корзину {row.Candidates.Length - 1} копий")
            : Loc.Tr("группа пропущена — ничего из неё не перемещается");
        _detailLabel.Text = status + " · " + Loc.Tr("Оставляем:") + " " + row.KeepPath;
    }

    private static string FormatGroupLine(GroupRow row)
    {
        var count = row.Candidates.Length;
        return Loc.Tr($"{ByteSize.Format(row.Size)} · {count} копий · при удалении лишних освободится до {ByteSize.Format(row.Size * (count - 1))}");
    }

    private void UpdateFallbackLabel()
    {
        var count = FallbackGroupCount;
        _fallbackLabel.Text = count == 0
            ? ""
            : Loc.Tr($"Правило предпочтительной папки не сработало для групп: {count} — для них выбран кратчайший путь.");
    }

    private void UpdateSummary()
    {
        var checkedGroups = _rows.Count(r => r.Checked);
        var paths = SelectedPathsToRecycle.Count;
        long bytes = 0;
        foreach (var row in _rows)
        {
            if (!row.Checked) continue;
            var extras = row.Candidates.Count(c => !string.Equals(c, row.KeepPath, StringComparison.OrdinalIgnoreCase));
            bytes += extras * row.Size;
        }
        _summary.Text = Loc.Tr($"Выбрано групп: {checkedGroups} из {_rows.Count}; файлов будет перемещено в Корзину: {paths}; объём: {ByteSize.Format(bytes)}");
        if (_recycleButton is not null) _recycleButton.Enabled = paths > 0;
        UpdateFallbackLabel();
        if (_currentGroup >= 0) UpdateDetail();
    }

    private static Button MakeButton(string text, bool accent, Action click)
    {
        var b = UiTheme.StyleAction(new WcActionButton
        {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(0, 36),
            Padding = new Padding(10, 0, 10, 0),
            UseMnemonic = false,
            Margin = new Padding(4, 2, 6, 2),
        }, accent);
        b.Click += (_, _) =>
        {
            try { click(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        return b;
    }
}
