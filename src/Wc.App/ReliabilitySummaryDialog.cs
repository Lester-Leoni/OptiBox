using System.Diagnostics;
using Wc.Core.Platform;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S9: 7-day reliability triage summary card/dialog. Read-only: never deletes
/// dumps, clears event logs or runs repairs. Three KPI blocks + grouped repeat table.</summary>
public sealed class ReliabilitySummaryDialog : Form
{
    private readonly Func<ReliabilitySummary> _provider;
    private readonly Label _kpiEvents = new();
    private readonly Label _kpiBsod = new();
    private readonly Label _kpiDumps = new();
    private readonly Label _status = new();
    private readonly Label _hints = new();
    private readonly ListView _list = new();
    private readonly Button _btnOpenDumps = null!;
    private ReliabilitySummary? _last;
    private bool _busy;

    public ReliabilitySummaryDialog(Func<ReliabilitySummary>? provider = null)
    {
        _provider = provider ?? ReliabilitySummaryService.Read;

        Text = Loc.Tr("Сводка сбоев за 7 дней (журнал Windows)");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1060, 660);
        MinimumSize = new Size(820, 500);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        UiTheme.ApplyTitleBar(this);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(14), BackColor = UiTheme.Bg };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var kpi = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, AutoSize = true, BackColor = UiTheme.Bg };
        kpi.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        kpi.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        kpi.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.4f));
        kpi.Controls.Add(StyleKpi(_kpiEvents, Loc.Tr("Критические/ошибки System: …")), 0, 0);
        kpi.Controls.Add(StyleKpi(_kpiBsod, Loc.Tr("Синие экраны / BugCheck: …")), 1, 0);
        kpi.Controls.Add(StyleKpi(_kpiDumps, Loc.Tr("Дампы за 7 дней: …")), 2, 0);
        layout.Controls.Add(kpi, 0, 0);

        _status.AutoSize = true;
        _status.ForeColor = UiTheme.Muted;
        _status.UseMnemonic = false;
        layout.Controls.Add(_status, 0, 1);

        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.Columns.Add(Loc.Tr("Источник"), 160);
        _list.Columns.Add(Loc.Tr("ID"), 55);
        _list.Columns.Add(Loc.Tr("Код сбоя"), 100);
        _list.Columns.Add(Loc.Tr("Повторов"), 75);
        _list.Columns.Add(Loc.Tr("Последний раз"), 150);
        _list.Columns.Add(Loc.Tr("Что это может означать"), 430);
        UiTheme.StyleListViewHeader(_list);
        UiTheme.ApplyDarkScrollbars(_list);
        _list.AccessibleName = Loc.Tr("Группы событий ошибок за 7 дней");
        layout.Controls.Add(_list, 0, 2);

        _hints.AutoSize = true;
        _hints.MaximumSize = new Size(1000, 0);
        _hints.ForeColor = UiTheme.Muted;
        _hints.UseMnemonic = false;
        _hints.Text = Loc.Tr("Гипотезы — нейтральные подсказки, а не приговор драйверу. Очистка журналов и удаление дампов OptiBox в этом окне не выполняет.");
        layout.Controls.Add(_hints, 0, 3);

        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = UiTheme.Bg };
        row.Controls.Add(MakeButton(Loc.Tr("Обновить"), true, () => { _ = LoadAsync(); }));
        _btnOpenDumps = MakeButton(Loc.Tr("Открыть папку дампов в Проводнике"), false, OpenDumps);
        row.Controls.Add(_btnOpenDumps);
        row.Controls.Add(MakeButton(Loc.Tr("Открыть Просмотр событий"), false, OpenEventViewer));
        var close = MakeButton(Loc.Tr("Закрыть"), false, Close);
        CancelButton = close;
        row.Controls.Add(close);
        layout.Controls.Add(row, 0, 4);
        Controls.Add(layout);

        Shown += (_, _) => { _ = LoadAsync(); };
    }

    internal int RowCount => _list.Items.Count;

    internal void ApplySummaryForTest(ReliabilitySummary s)
    {
        _last = s;
        RenderSummary();
    }

    private static Panel StyleKpi(Label label, string initial)
    {
        var p = new Panel { Dock = DockStyle.Top, Height = 66, BackColor = UiTheme.Panel, Margin = new Padding(4), Padding = new Padding(10) };
        label.Text = initial;
        label.Dock = DockStyle.Fill;
        label.ForeColor = UiTheme.Text;
        label.Font = UiTheme.BodyBold;
        label.UseMnemonic = false;
        p.Controls.Add(label);
        return p;
    }

    private async Task LoadAsync()
    {
        if (_busy || IsDisposed) return;
        _busy = true;
        _status.Text = Loc.Tr("Читаем журнал System за 7 дней (до 200 критических и ошибок)…");
        try
        {
            var provider = _provider;
            var result = await Task.Run(() => provider()).ConfigureAwait(false);
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _last = result;
                RenderSummary();
                _busy = false;
            }));
        }
        catch (Exception ex)
        {
            if (!IsDisposed) { _status.Text = Loc.Tr("Не удалось прочитать журнал событий: ") + ex.Message; _busy = false; }
        }
    }

    private void RenderSummary()
    {
        var s = _last;
        if (s is null) return;
        _kpiEvents.Text = Loc.Tr($"Критические/ошибки System: {s.CriticalCount} критич. / {s.EventCount} всего");
        var codeSuffix = s.BugCheckCodes.Length > 0 ? " (" + string.Join(", ", s.BugCheckCodes) + ")" : "";
        _kpiBsod.Text = Loc.Tr($"Синие экраны / BugCheck: {s.BugCheckCount}") + codeSuffix;
        _kpiDumps.Text = s.MinidumpFolderAccessible
            ? Loc.Tr($"Дампы за 7 дней: {s.RecentMinidumpCount ?? 0} ({ByteSize.Format(s.RecentMinidumpBytes ?? 0)})")
            : Loc.Tr("Дампы за 7 дней: н/д — нет доступа к папке");
        _kpiDumps.ForeColor = s.MinidumpFolderAccessible ? UiTheme.Text : UiTheme.Muted;
        _btnOpenDumps.Enabled = s.MinidumpFolderAccessible && Directory.Exists(ReliabilitySummaryService.MinidumpFolderPath);

        _list.Items.Clear();
        var groups = ReliabilityClassifier.GroupTopEvents(s.TopEvents).Take(20).ToArray();
        foreach (var g in groups)
        {
            var item = new ListViewItem(g.ProviderName);
            item.SubItems.Add(g.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            item.SubItems.Add(string.IsNullOrWhiteSpace(g.BugCheckCode) ? "—" : g.BugCheckCode);
            item.SubItems.Add(g.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            item.SubItems.Add(g.LastSeenUtc == DateTime.MinValue ? "—" : g.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            item.SubItems.Add(g.Explanation);
            _list.Items.Add(item);
        }

        _status.Text = (s.Truncated ? Loc.Tr("Достигнут предел 200 событий за 7 дней — показаны первые 200. ") : "")
            + (s.QueryError is { Length: > 0 } q ? Loc.Tr("Примечание провайдера: ") + q : Loc.Tr($"Групп событий: {groups.Length}; отображено топ-{groups.Length}."));
    }

    private void OpenDumps()
    {
        var folder = ReliabilitySummaryService.MinidumpFolderPath;
        if (_last?.MinidumpFolderAccessible != true || !Directory.Exists(folder)) { _status.Text = Loc.Tr("Папка дампов недоступна."); return; }
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new ProcessStartInfo(File.Exists(explorer) ? explorer : "explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(folder);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void OpenEventViewer()
    {
        try
        {
            var exe = Path.Combine(Environment.SystemDirectory, "eventvwr.exe");
            if (!File.Exists(exe)) { _status.Text = Loc.Tr("eventvwr.exe не найден в System32."); return; }
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private static Button MakeButton(string text, bool accent, Action click)
    {
        var b = UiTheme.StyleAction(new WcActionButton { Text = text, AutoSize = true, MinimumSize = new Size(0, 36), Padding = new Padding(10, 0, 10, 0), UseMnemonic = false, Margin = new Padding(4, 4, 8, 0) }, accent);
        b.Click += (_, _) => { try { click(); } catch (Exception ex) { MessageBox.Show(ex.Message); } };
        return b;
    }
}
