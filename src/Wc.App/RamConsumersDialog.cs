using System.ComponentModel;
using System.Diagnostics;
using Wc.Core.Platform;
using Wc.Core.Status;

namespace Wc.App;

/// <summary>Plan v3 S2.5: drill-down of top private-memory consumers opened from Pulse.
/// Refresh runs off the UI thread (single-flight) only while the dialog is visible.
/// Closing a process is strictly graceful (CloseMainWindow only) — this dialog never calls Kill.</summary>
internal sealed class RamConsumersDialog : Form
{
    private readonly Label _summary = new();
    private readonly Label _status = new();
    private readonly ListView _list = new();
    private readonly Button _closeButton;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private readonly Func<SystemLoadSnapshot> _snapshotProvider;
    private readonly Func<int, IReadOnlyList<ProcessRow>> _processProvider;
    private readonly Func<int, string, DateTime?, (bool Ok, string Detail)> _closeAction;
    private int _sampling;
    private long _seq;
    private bool _closingProcess;

    public RamConsumersDialog(SystemLoadSnapshot initialSnapshot,
        Func<SystemLoadSnapshot>? snapshotProvider = null,
        Func<int, IReadOnlyList<ProcessRow>>? processProvider = null,
        Func<int, string, DateTime?, (bool Ok, string Detail)>? closeAction = null)
    {
        _snapshotProvider = snapshotProvider ?? (() => initialSnapshot);
        _processProvider = processProvider ?? (max => ProcessService.List(max, ProcessSortOrder.PrivateBytes));
        _closeAction = closeAction ?? ((pid, name, start) => ProcessService.CloseGracefully(pid, name, start));

        Text = Loc.Tr("Кто съедает память");
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(560, 420);
        MinimumSize = new Size(500, 360);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        KeyPreview = true;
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

        _summary.AutoSize = true;
        _summary.ForeColor = UiTheme.Text;
        _summary.Font = UiTheme.BodyBold;
        _summary.UseMnemonic = false;
        _summary.Margin = new Padding(0, 0, 0, 8);
        layout.Controls.Add(_summary, 0, 0);

        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.HideSelection = false;
        _list.MultiSelect = false;
        _list.BackColor = UiTheme.Surface;
        _list.ForeColor = UiTheme.Text;
        _list.BorderStyle = BorderStyle.FixedSingle;
        UiTheme.StyleListViewHeader(_list);
        _list.Columns.Add(Loc.Tr("Процесс"), 180);
        _list.Columns.Add(Loc.Tr("Частная память"), 110);
        _list.Columns.Add(Loc.Tr("Рабочий набор"), 110);
        _list.Columns.Add(Loc.Tr("ЦП"), 55);
        _list.Columns.Add(Loc.Tr("PID"), 60);
        UiTheme.ApplyDarkScrollbars(_list);
        _list.AccessibleName = Loc.Tr("Потребители памяти");
        layout.Controls.Add(_list, 0, 1);

        _status.AutoSize = true;
        _status.MaximumSize = new Size(500, 0);
        _status.ForeColor = UiTheme.Muted;
        _status.Font = UiTheme.Small;
        _status.Margin = new Padding(0, 8, 0, 6);
        _status.Text = Loc.Tr("Показаны топ-50 процессов по частной памяти. Закрытие — только мягкое, без принудительного Kill.");
        layout.Controls.Add(_status, 0, 2);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            BackColor = UiTheme.Bg,
            FlowDirection = FlowDirection.LeftToRight,
        };
        buttons.Controls.Add(MakeButton(Loc.Tr("Обновить"), false, () => RequestRefresh()));
        _closeButton = MakeButton(Loc.Tr("Мягко закрыть выбранный…"), false, () => { _ = CloseSelectedAsync(); });
        buttons.Controls.Add(_closeButton);
        buttons.Controls.Add(MakeButton(Loc.Tr("Открыть Диспетчер задач"), false, OpenTaskManager));
        var close = MakeButton(Loc.Tr("Закрыть"), true, Close);
        CancelButton = close;
        buttons.Controls.Add(close);
        layout.Controls.Add(buttons, 0, 3);

        Controls.Add(layout);
        _timer.Tick += (_, _) => { if (Visible && !_closingProcess) RequestRefresh(); };
        Shown += (_, _) => { RefreshSummary(); RequestRefresh(); _timer.Start(); };
        VisibleChanged += (_, _) => { if (!Visible) Interlocked.Increment(ref _seq); };
        UpdateSummaryText(initialSnapshot);
    }

    internal int ItemCount => _list.Items.Count;
    internal string SummaryText => _summary.Text;

    private static Button MakeButton(string text, bool accent, Action click)
    {
        var b = UiTheme.StyleAction(new WcActionButton
        {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(0, 36),
            Padding = new Padding(10, 0, 10, 0),
            UseMnemonic = false,
            Margin = new Padding(0, 0, 8, 0),
        }, accent);
        b.Click += (_, _) =>
        {
            try { click(); }
            catch (Exception ex) { MessageBox.Show(ex.Message, text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        return b;
    }

    private void RefreshSummary() => UpdateSummaryText(_snapshotProvider());

    private void UpdateSummaryText(SystemLoadSnapshot s)
    {
        var commit = RamDisplayModel.CommitPercent(s) is { } c ? $"{c:F0}%" : Loc.Tr("н/д");
        _summary.Text = s.TotalRamBytes == 0
            ? Loc.Tr("Нет данных о памяти")
            : Loc.Tr($"Занято {ByteSize.Format((long)Math.Min(s.UsedRamBytes, (ulong)long.MaxValue))} из {ByteSize.Format((long)Math.Min(s.TotalRamBytes, (ulong)long.MaxValue))} · доступно {ByteSize.Format((long)Math.Min(s.AvailableRamBytes, (ulong)long.MaxValue))} · commit {commit}");
    }

    internal void RequestRefresh()
    {
        if (_closingProcess) return;
        if (Interlocked.CompareExchange(ref _sampling, 1, 0) != 0) return;
        var seq = Interlocked.Increment(ref _seq);
        _ = SampleAsync(seq);
    }

    private async Task SampleAsync(long seq)
    {
        var scheduled = false;
        try
        {
            var provider = _processProvider;
            var rows = await Task.Run(() => provider(50)).ConfigureAwait(false);
            if (IsDisposed || Disposing || seq != Interlocked.Read(ref _seq)) return;
            if (IsHandleCreated)
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (!IsDisposed && seq == Interlocked.Read(ref _seq)) ApplyRows(rows);
                        }
                        finally { Interlocked.Exchange(ref _sampling, 0); }
                    }));
                    scheduled = true;
                }
                catch (InvalidOperationException) { }
            }
            else
            {
                ApplyRows(rows);
            }
        }
        catch
        {
            // Process enumeration races (process exit / access denied) never close the dialog.
        }
        finally
        {
            if (!scheduled) Interlocked.Exchange(ref _sampling, 0);
        }
    }

    internal void ApplyRows(IReadOnlyList<ProcessRow> rows)
    {
        if (IsDisposed) return;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var r in rows.OrderByDescending(r => r.PrivateBytes).Take(50))
            {
                var item = new ListViewItem(r.Name) { Tag = r, UseItemStyleForSubItems = true };
                item.SubItems.Add(ByteSize.Format(Math.Max(0, r.PrivateBytes)));
                item.SubItems.Add(ByteSize.Format(Math.Max(0, r.WorkingSetBytes)));
                item.SubItems.Add(r.CpuPercent > 0 ? $"{r.CpuPercent:F1}" : "—");
                item.SubItems.Add(r.Pid.ToString(Loc.Culture));
                _list.Items.Add(item);
            }
        }
        finally { _list.EndUpdate(); }
    }

    private async Task CloseSelectedAsync()
    {
        if (_closingProcess || _list.SelectedItems.Count != 1 || _list.SelectedItems[0].Tag is not ProcessRow row)
        {
            _status.Text = Loc.Tr("Сначала выберите процесс в списке.");
            return;
        }
        if (row.IsProtected)
        {
            _status.Text = Loc.Tr($"Процесс «{row.Name}» защищён: его завершение небезопасно для Windows.");
            return;
        }

        var confirm = MessageBox.Show(this,
            Loc.Tr($"Мягко закрыть «{row.Name}» (PID {row.Pid})? Будет отправлен сигнал закрытия окна — программа сможет спросить о сохранении. Принудительное завершение не используется."),
            Loc.Tr("Кто съедает память"), MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        _closingProcess = true;
        _closeButton.Enabled = false;
        _status.Text = Loc.Tr("Отправляем запрос на мягкое закрытие…");
        try
        {
            var close = _closeAction;
            var result = await Task.Run(() => close(row.Pid, row.Name, row.StartTimeUtc)).ConfigureAwait(false);
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _status.Text = result.Detail;
                RefreshSummary();
                RequestRefresh();
            }));
        }
        catch (Exception ex)
        {
            if (!IsDisposed) _status.Text = Loc.Tr($"Не удалось завершить процесс: {ex.Message}");
        }
        finally
        {
            _closingProcess = false;
            if (!IsDisposed && _closeButton.IsHandleCreated) _closeButton.Enabled = true;
        }
    }

    private void OpenTaskManager()
    {
        try
        {
            var path = Path.Combine(Environment.SystemDirectory, "taskmgr.exe");
            if (!File.Exists(path))
            {
                _status.Text = Loc.Tr("Диспетчер задач не найден в System32.");
                return;
            }
            var psi = new ProcessStartInfo(path) { UseShellExecute = false };
            using var started = Process.Start(psi);
            if (started is null) _status.Text = Loc.Tr("Не удалось запустить Диспетчер задач.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            _status.Text = Loc.Tr($"Не удалось запустить Диспетчер задач: {ex.Message}");
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _seq);
            _timer.Stop();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
