using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Platform;

namespace Wc.App;

/// <summary>P1-2: per-file preview of the plan that "ОЧИСТИТЬ ОТМЕЧЕННОЕ" will execute.
/// Read-only: it shows exactly the scan the user is about to run, grouped by rule with a
/// rule filter and a path filter. Filtering lives in Core (unit-tested); this class is
/// only the window around it.</summary>
public sealed class CleanPreviewDialog : Form
{
    private readonly List<CleanItem> _items;
    private readonly IReadOnlyList<CleanPlanGroup> _groups;
    private readonly int _totalItems;
    private readonly long _totalBytes;
    private readonly ListBox _rules = UiTheme.StylePlainList(new WcDarkListBox());
    private readonly ListView _files = new();
    private readonly WcSearchBox _filter = new(Loc.Tr("фильтр по пути или названию правила…"));
    private readonly Label _head;
    private readonly Label _counter = new();
    private readonly Button? _confirm;
    private readonly Button? _clearFilters;
    private string? _ruleId;

    /// <summary>Set only by the affirmative whole-plan action, never by a filtered view or by closing the dialog.</summary>
    internal Guid? ConfirmedSessionId { get; private set; }
    internal IReadOnlyList<CleanPlanGroup> DisplayedGroups => _groups;
    internal IReadOnlyList<CleanItem> DisplayedSlice => _items;
    internal string HeaderText => _head.Text;
    internal string CounterText => _counter.Text;
    internal string? ConfirmButtonText => _confirm?.Text;
    internal bool ConfirmEnabled => _confirm?.Enabled ?? false;

    public CleanPreviewDialog(BrokerJobs.CleanAnalyzeResultDto dto, bool allowConfirm = false) : this(
        (dto.ItemsPreview ?? []).Select(i => new CleanItem(i.Id, i.RuleId, i.RuleTitle, i.Path, i.Bytes, i.LastWriteUtc)).ToList(),
        dto.ItemCount, dto.TotalBytes, dto.Truncated,
        dto.RuleTotals is { Length: > 0 }
            ? dto.RuleTotals.Select(t => new CleanPlanGroup(t.RuleId, t.Title, t.Files, t.Bytes))
                .OrderByDescending(g => g.Bytes)
                .ThenBy(g => CatalogText.Title(g.RuleId, g.Title), StringComparer.OrdinalIgnoreCase)
                .ToList()
            : null,
        allowConfirm && !dto.Cancelled && dto.ItemCount > 0 && dto.ItemsPreview is { Length: > 0 }
            && dto.SessionId != Guid.Empty ? dto.SessionId : null)
    {
    }

    public CleanPreviewDialog(CleanScan scan) : this(
        CleanPlanView.BuildPreviewSlice(scan.Items).ToList(),
        scan.Items.Count, scan.TotalBytes, scan.Truncated,
        CleanPlanView.Groups(scan.Items))
    {
    }

    private CleanPreviewDialog(List<CleanItem> preview, int totalItems, long totalBytes, bool truncated,
        IReadOnlyList<CleanPlanGroup>? groups = null, Guid? confirmableSession = null)
    {
        _items = preview;
        _totalItems = totalItems;
        _totalBytes = totalBytes;
        _groups = groups ?? CleanPlanView.Groups(_items);
        Text = Loc.Tr("Файлы в плане очистки");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1180, 720);
        MinimumSize = new Size(900, 520);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        UiTheme.ApplyTitleBar(this);

        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, BackColor = UiTheme.Bg, Padding = new Padding(12) };
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 370));
        tlp.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _head = UiTheme.StyleMuted(new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            MaximumSize = new Size(1100, 0),
            Margin = new Padding(0, 0, 0, 8),
            Text = Loc.Tr($"Найдено файлов: {totalItems:N0}. Общий размер: {ByteSize.Format(totalBytes)}.")
                 + (_items.Count < totalItems
                     ? Loc.Tr($" Показано {_items.Count:N0} из {totalItems:N0} файлов (не показано: {totalItems - _items.Count:N0}); итоги по правилам — по всему плану; фильтр ищет только среди показанных.")
                     : "")
                 + (truncated ? Loc.Tr(" Достигнут предел проверки. После очистки можно запустить её ещё раз.") : "")
                 + (confirmableSession.HasValue ? Loc.Tr(" Перед удалением проверяется точка восстановления, но точка восстановления эти файлы не вернёт. Файлы удаляются без помещения в корзину.")
                     + Loc.Tr(" Фильтры меняют только вид списка. Удаляется весь проверенный план, включая непоказанные файлы. Для подтверждения сбросьте фильтры.") : ""),
        }, 0, 0);
        tlp.Controls.Add(_head, 0, 0);
        tlp.SetColumnSpan(_head, 2);

        _rules.Dock = DockStyle.Fill;
        _rules.Font = UiTheme.Body;
        _rules.Margin = new Padding(0, 0, 8, 8);
        _rules.SelectedIndexChanged += (_, _) =>
        {
            var index = _rules.SelectedIndex;
            _ruleId = index <= 0 || index - 1 >= _groups.Count ? null : _groups[index - 1].RuleId;
            Refill();
        };
        tlp.Controls.Add(_rules, 0, 1);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = UiTheme.Bg, Margin = new Padding(0, 0, 0, 8) };
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _filter.Dock = DockStyle.Top;
        _filter.Margin = new Padding(0, 0, 0, 6);
        _filter.SearchChanged += (_, _) => Refill();
        right.Controls.Add(_filter, 0, 0);

        _files.Dock = DockStyle.Fill;
        _files.View = View.Details;
        _files.FullRowSelect = true;
        _files.HideSelection = false;
        _files.BackColor = UiTheme.Surface;
        _files.ForeColor = UiTheme.Text;
        _files.BorderStyle = BorderStyle.FixedSingle;
        UiTheme.StyleListViewHeader(_files);
        UiTheme.ApplyDarkScrollbars(_files);
        _files.Columns.Add(Loc.Tr("размер"), 100);
        _files.Columns.Add(Loc.Tr("изменён"), 140);
        _files.Columns.Add(Loc.Tr("правило"), 220);
        _files.Columns.Add(Loc.Tr("путь"), 520);
        right.Controls.Add(_files, 0, 1);
        tlp.Controls.Add(right, 1, 1);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, AutoSize = true, BackColor = UiTheme.Bg };
        _counter.AutoSize = true;
        _counter.Margin = new Padding(4, 12, 16, 0);
        _counter.ForeColor = UiTheme.Muted;
        footer.Controls.Add(_counter);
        if (confirmableSession is { } session)
        {
            _clearFilters = UiTheme.StyleAction(new WcActionButton
            {
                Text = Loc.Tr("Сбросить фильтры"), AutoSize = true, Margin = new Padding(4),
            }, accent: false);
            _clearFilters.Click += (_, _) => { _filter.SearchText = ""; _rules.SelectedIndex = 0; };
            footer.Controls.Add(_clearFilters);
            _confirm = UiTheme.StyleAction(new WcActionButton
            {
                Text = _items.Count < totalItems
                    ? Loc.Tr($"Удалить весь план: {totalItems:N0} файлов ({ByteSize.Format(totalBytes)}, не показано: {totalItems - _items.Count:N0})")
                    : Loc.Tr($"Удалить весь план: {totalItems:N0} файлов ({ByteSize.Format(totalBytes)})"),
                AutoSize = true, MinimumSize = new Size(140, 36),
                Margin = new Padding(4),
            }, accent: true);
            _confirm.Click += (_, _) =>
            {
                if (IsFiltered) return;
                ConfirmedSessionId = session;
                DialogResult = DialogResult.OK;
            };
            footer.Controls.Add(_confirm);
        }
        var close = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("ЗАКРЫТЬ"), AutoSize = true, MinimumSize = new Size(140, 36) }, accent: !confirmableSession.HasValue);
        close.Margin = new Padding(4);
        close.DialogResult = DialogResult.Cancel;
        CancelButton = close;
        footer.Controls.Add(close);
        tlp.Controls.Add(footer, 0, 2);
        tlp.SetColumnSpan(footer, 2);

        Controls.Add(tlp);
        FillRules();
        Refill();
    }

    private void FillRules()
    {
        _rules.BeginUpdate();
        try
        {
            _rules.Items.Clear();
            _rules.Items.Add(Loc.Tr($"Все правила · файлов: {_totalItems:N0} · {ByteSize.Format(_totalBytes)}"));
            foreach (var g in _groups)
                _rules.Items.Add(Loc.Tr($"{CatalogText.Title(g.RuleId, g.Title)} · файлов: {g.Files:N0} · {ByteSize.Format(g.Bytes)}"));
            _rules.SelectedIndex = 0;
        }
        finally { _rules.EndUpdate(); }
    }

    private bool IsFiltered => _ruleId is not null || !string.IsNullOrWhiteSpace(_filter.SearchText);

    private void Refill()
    {
        var shown = CleanPlanView.Filter(_items, _ruleId, _filter.SearchText, CleanPlanView.PreviewLimit);
        _files.BeginUpdate();
        try
        {
            _files.Items.Clear();
            foreach (var i in shown)
            {
                var row = new ListViewItem(ByteSize.Format(i.Bytes));
                // Loc.Culture, not the OS locale: the column must agree with the rest of the
                // window when the interface language differs from Windows (audit 29.11 §6)
                row.SubItems.Add(i.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", Loc.Culture));
                row.SubItems.Add(CatalogText.Title(i.RuleId, i.RuleTitle));
                row.SubItems.Add(i.Path);
                _files.Items.Add(row);
            }
        }
        finally { _files.EndUpdate(); }

        var planRule = _ruleId is null ? null : _groups.FirstOrDefault(g => g.RuleId == _ruleId);
        var planFiles = planRule?.Files ?? _totalItems;
        var planBytes = planRule?.Bytes ?? _totalBytes;
        _counter.Text = _items.Count < _totalItems || IsFiltered
            ? Loc.Tr($"показано {shown.Count:N0} из {planFiles:N0} файлов · итоги по правилам — по всему плану ({ByteSize.Format(planBytes)}); фильтр ищет только среди показанных")
            : Loc.Tr($"показано {shown.Count:N0} из {planFiles:N0} файлов · {ByteSize.Format(planBytes)}");
        if (_confirm is not null) _confirm.Enabled = !IsFiltered;
        if (_clearFilters is not null) _clearFilters.Enabled = IsFiltered;
    }
}
