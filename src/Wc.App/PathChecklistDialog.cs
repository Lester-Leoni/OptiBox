using System.ComponentModel;
using Wc.Core.Platform;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S3 (reusable by S7): generic path checklist dialog. Every row starts
/// unchecked; policy-rejected rows are visible but cannot be checked. "Select all" requires
/// explicit confirmation. Returns only checked, policy-approved paths.</summary>
public sealed class PathChecklistDialog : Form
{
    private readonly PathSelectionModel _model;
    private readonly CheckedListBox _checks = new();
    private readonly Label _detail = new();
    private readonly Label _summary = new();
    private readonly Button _confirm;
    private bool _syncing;

    public PathChecklistDialog(string title, string description, IReadOnlyList<PathChecklistItem> items,
        string? confirmButtonText = null, Func<string, bool>? isPathAllowed = null)
    {
        _model = new PathSelectionModel(items, isPathAllowed);

        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(940, 600);
        MinimumSize = new Size(720, 480);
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
            RowCount = 4,
            BackColor = UiTheme.Bg,
            Padding = new Padding(14),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, BackColor = UiTheme.Bg };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var descLabel = UiTheme.StyleMuted(new Label
        {
            Text = description,
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            UseMnemonic = false,
            Margin = new Padding(0, 0, 8, 8),
        }, 0, 0);
        top.Controls.Add(descLabel, 0, 0);

        var tools = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = UiTheme.Bg };
        tools.Controls.Add(MakeButton(Loc.Tr("Выбрать все подходящие…"), false, () =>
        {
            var eligibleCount = _model.Items.Where((_, i) => _model.IsEligible(i)).Count();
            if (eligibleCount == 0) return;
            var yes = MessageBox.Show(this,
                Loc.Tr($"Отметить все доступные строки ({eligibleCount})? Отмеченные пути будут перемещены в Корзину. Вы сможете снять часть галочек вручную."),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (yes != DialogResult.Yes) return;
            _model.SelectAll();
            SyncChecksFromModel();
            UpdateSummary();
        }));
        tools.Controls.Add(MakeButton(Loc.Tr("Снять все отметки"), false, () =>
        {
            _model.ClearAll();
            SyncChecksFromModel();
            UpdateSummary();
        }));
        top.Controls.Add(tools, 1, 0);
        layout.Controls.Add(top, 0, 0);

        _checks.Dock = DockStyle.Fill;
        _checks.CheckOnClick = true;
        _checks.BackColor = UiTheme.Surface;
        _checks.ForeColor = UiTheme.Text;
        _checks.BorderStyle = BorderStyle.FixedSingle;
        _checks.Font = UiTheme.Body;
        UiTheme.ApplyDarkScrollbars(_checks);
        _checks.AccessibleName = Loc.Tr("Список путей для перемещения в Корзину");
        for (var i = 0; i < _model.Count; i++)
            _checks.Items.Add(FormatLine(_model.Items[i]) + (!_model.IsEligible(i) ? " · " + Loc.Tr("отклонено политикой") : ""));
        _checks.ItemCheck += (_, e) =>
        {
            if (_syncing) return;
            if (!_model.IsEligible(e.Index))
            {
                e.NewValue = CheckState.Unchecked;
                return;
            }
            _model.SetSelected(e.Index, e.NewValue == CheckState.Checked);
            UpdateSummary();
        };
        _checks.SelectedIndexChanged += (_, _) => UpdateDetail();
        layout.Controls.Add(_checks, 0, 1);

        _detail.AutoSize = true;
        _detail.MaximumSize = new Size(880, 0);
        _detail.ForeColor = UiTheme.Muted;
        _detail.Font = UiTheme.Small;
        _detail.UseMnemonic = false;
        _detail.Margin = new Padding(0, 6, 0, 6);
        _detail.Text = Loc.Tr("Нажмите на строку, чтобы увидеть полный путь и причину включения.");
        layout.Controls.Add(_detail, 0, 2);

        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true, BackColor = UiTheme.Bg };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _summary.AutoSize = true;
        _summary.Font = UiTheme.BodyBold;
        _summary.ForeColor = UiTheme.Text;
        _summary.UseMnemonic = false;
        _summary.Margin = new Padding(0, 0, 0, 2);
        bottom.Controls.Add(_summary, 0, 0);
        bottom.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Файлы перемещаются в Корзину Windows. Откат — через Корзину Windows; это не сессия журнала отката реестра."),
            AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 6),
        }, 0, 0), 0, 1);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, BackColor = UiTheme.Bg };
        _confirm = MakeButton(confirmButtonText ?? Loc.Tr("Переместить выбранное в Корзину"), true, () =>
        {
            if (_model.SelectedCount == 0) return;
            DialogResult = DialogResult.OK;
            Close();
        });
        var cancel = MakeButton(Loc.Tr("Отмена"), false, Close);
        cancel.DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        buttons.Controls.Add(_confirm);
        buttons.Controls.Add(cancel);
        bottom.Controls.Add(buttons, 0, 2);
        layout.Controls.Add(bottom, 0, 3);

        Controls.Add(layout);
        UpdateSummary();
    }

    public IReadOnlyList<string> SelectedPaths => _model.SelectedPaths;

    internal int ItemCount => _model.Count;
    internal bool ConfirmEnabled => _confirm.Enabled;
    internal string SummaryText => _summary.Text;

    internal void SetRowCheckedForTest(int index, bool value)
    {
        _model.SetSelected(index, value);
        SyncChecksFromModel();
        UpdateSummary();
    }

    internal void ToggleRowForTest(int index)
    {
        _model.Toggle(index);
        SyncChecksFromModel();
        UpdateSummary();
    }

    private void SyncChecksFromModel()
    {
        _syncing = true;
        try
        {
            for (var i = 0; i < _model.Count; i++)
                _checks.SetItemCheckState(i, _model.IsSelected(i) ? CheckState.Checked : CheckState.Unchecked);
        }
        finally { _syncing = false; }
    }

    private void UpdateDetail()
    {
        var idx = _checks.SelectedIndex;
        if ((uint)idx >= (uint)_model.Count) return;
        var item = _model.Items[idx];
        var eligibility = _model.IsEligible(idx)
            ? Loc.Tr("допустимо политикой удаления")
            : Loc.Tr("отклонено политикой безопасности (нельзя отметить)");
        _detail.Text = $"{item.Path} · {item.Reason} · {eligibility}";
    }

    private static string FormatLine(PathChecklistItem item) =>
        Loc.Tr($"{item.Title} · {ByteSize.Format(item.Bytes)} · {item.Files} файлов");

    private void UpdateSummary()
    {
        _summary.Text = Loc.Tr($"Выбрано путей: {_model.SelectedCount} из {_model.Count}; объём: {ByteSize.Format(_model.SelectedBytes)}");
        if (_confirm is not null) _confirm.Enabled = _model.SelectedCount > 0;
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
