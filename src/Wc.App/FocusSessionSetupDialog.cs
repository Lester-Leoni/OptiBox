using System.ComponentModel;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S6: setup dialog for a Focus Session. Both checklists start completely
/// unchecked. Only non-Microsoft unprotected enabled tasks and non-protected user processes
/// are listed. Limits: at most 10 tasks and 15 processes per session.</summary>
public sealed class FocusSessionSetupDialog : Form
{
    private static readonly int?[] Durations = [30, 60, 120, null];

    private readonly ComboBox _planBox = new();
    private readonly ComboBox _durationBox = new();
    private readonly CheckedListBox _tasksBox = new();
    private readonly CheckedListBox _procsBox = new();
    private readonly string[] _taskFullPaths = [];
    private readonly ProcessRow[] _processRows = [];
    private readonly PowerPlanInfo[] _plans;

    public FocusSessionSetupDialog(IReadOnlyList<PowerPlanInfo> plans,
        IReadOnlyList<ScheduledTaskRow> tasks, IReadOnlyList<ProcessRow> processes)
    {
        _plans = (plans ?? []).ToArray();
        Text = Loc.Tr("Настройка фокус-сессии");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1080, 720);
        MinimumSize = new Size(860, 600);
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

        layout.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Фокус-сессия только: переключает выбранный план питания (с журналом), приостанавливает собственные фоновые проверки OptiBox, отключает отмеченные задачи Планировщика и мягко закрывает отмеченные программы (без Kill). Службы Windows и Windows Update не затрагиваются."),
            AutoSize = true, MaximumSize = new Size(1010, 0), UseMnemonic = false, Margin = new Padding(0, 0, 0, 8),
        }, 0, 0), 0, 0);

        var selectors = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, BackColor = UiTheme.Bg };
        selectors.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("План питания:"), AutoSize = true, Margin = new Padding(0, 7, 6, 0) }, 0, 0));
        _planBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _planBox.Width = 260;
        _planBox.AccessibleName = Loc.Tr("План питания фокус-сессии");
        var activeIdx = 0;
        for (var i = 0; i < _plans.Length; i++)
        {
            var p = _plans[i];
            _planBox.Items.Add($"{p.Name} ({p.Guid})" + (p.Active ? " — " + Loc.Tr("активный") : ""));
            if (p.Active) activeIdx = i;
        }
        if (_planBox.Items.Count > 0) _planBox.SelectedIndex = activeIdx;
        selectors.Controls.Add(_planBox);

        selectors.Controls.Add(UiTheme.StyleMuted(new Label { Text = Loc.Tr("Длительность:"), AutoSize = true, Margin = new Padding(14, 7, 6, 0) }, 0, 0));
        _durationBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _durationBox.Width = 230;
        _durationBox.AccessibleName = Loc.Tr("Длительность фокус-сессии");
        _durationBox.Items.AddRange([Loc.Tr("30 минут"), Loc.Tr("60 минут"), Loc.Tr("120 минут"), Loc.Tr("Без автозавершения (до кнопки Завершить)")]);
        _durationBox.SelectedIndex = 0;
        selectors.Controls.Add(_durationBox);
        layout.Controls.Add(selectors, 0, 1);

        var lists = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = UiTheme.Bg };
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        lists.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        lists.Controls.Add(BuildListPane(Loc.Tr("Задачи для паузы (по умолчанию ни одна не выбрана, макс. 10)"), _tasksBox), 0, 0);
        lists.Controls.Add(BuildListPane(Loc.Tr("Программы для мягкого закрытия (без Kill, макс. 15)"), _procsBox), 1, 0);
        layout.Controls.Add(lists, 0, 2);

        // Filter and populate tasks
        var taskPaths = new List<string>();
        foreach (var t in tasks ?? [])
        {
            if (string.Equals(t.State, "Disabled", StringComparison.OrdinalIgnoreCase)) continue;
            var full = FocusSessionPlanner.FullTaskPath(t.TaskPath, t.TaskName);
            if (TaskManager.IsProtectedStartupTaskPath(full) || full.Contains(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
            taskPaths.Add(full);
            _tasksBox.Items.Add($"{t.TaskName}  [{full} · {t.State}]");
        }
        _taskFullPaths = taskPaths.ToArray();

        // Filter and populate processes
        var procs = new List<ProcessRow>();
        foreach (var p in processes ?? [])
        {
            if (p.IsProtected || p.StartTimeUtc is null || p.Pid == Environment.ProcessId) continue;
            if (string.Equals(p.Name, "OptiBox", StringComparison.OrdinalIgnoreCase)) continue;
            var stem = Path.GetFileNameWithoutExtension(p.ImagePath ?? "");
            if (string.Equals(stem, "OptiBox", StringComparison.OrdinalIgnoreCase)) continue;
            procs.Add(p);
            _procsBox.Items.Add(Loc.Tr($"{p.Name} (PID {p.Pid}) · {ByteSize.Format(Math.Max(0, p.WorkingSetBytes))}"));
        }
        _processRows = procs.ToArray();

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, BackColor = UiTheme.Bg };
        var ok = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Начать фокус-сессию…"), AutoSize = true, MinimumSize = new Size(0, 36) }, true);
        var cancel = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Отмена"), AutoSize = true, MinimumSize = new Size(0, 36) }, false);
        ok.Click += (_, _) =>
        {
            if (ChosenTaskPaths.Count > 10) { MessageBox.Show(this, Loc.Tr("Можно выбрать не более 10 задач."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (ChosenProcesses.Count > 15) { MessageBox.Show(this, Loc.Tr("Можно выбрать не более 15 процессов."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            var pName = ChosenPowerPlanIndex >= 0 && ChosenPowerPlanIndex < _plans.Length ? _plans[ChosenPowerPlanIndex].Name : Loc.Tr("текущий");
            var ask = MessageBox.Show(this,
                Loc.Tr($"Начать фокус-сессию?\n\nПлан питания: {pName}\nЗадач на паузу: {ChosenTaskPaths.Count}\nПрограмм на мягкое закрытие: {ChosenProcesses.Count}\n\nСлужбы Windows и Windows Update не изменяются. Программы не получают принудительный Kill."),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
            if (ask == DialogResult.Yes) { DialogResult = DialogResult.OK; Close(); }
        };
        cancel.DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        bottom.Controls.Add(ok);
        bottom.Controls.Add(cancel);
        layout.Controls.Add(bottom, 0, 3);
        Controls.Add(layout);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ChosenPowerPlanIndex => _planBox.SelectedIndex;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? ChosenPowerPlanGuid =>
        ChosenPowerPlanIndex >= 0 && ChosenPowerPlanIndex < _plans.Length ? _plans[ChosenPowerPlanIndex].Guid : null;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int? ChosenDurationMinutes =>
        _durationBox.SelectedIndex >= 0 && _durationBox.SelectedIndex < Durations.Length ? Durations[_durationBox.SelectedIndex] : 30;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<string> ChosenTaskPaths =>
        _tasksBox.CheckedIndices.Cast<int>().Where(i => i >= 0 && i < _taskFullPaths.Length).Select(i => _taskFullPaths[i]).ToArray();

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<ProcessRow> ChosenProcesses =>
        _procsBox.CheckedIndices.Cast<int>().Where(i => i >= 0 && i < _processRows.Length).Select(i => _processRows[i]).ToArray();

    private static Control BuildListPane(string title, CheckedListBox box)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = UiTheme.Bg };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.Controls.Add(UiTheme.StyleMuted(new Label { Text = title, AutoSize = true, UseMnemonic = false, Margin = new Padding(2, 6, 2, 4) }, 0, 0), 0, 0);
        box.Dock = DockStyle.Fill;
        box.CheckOnClick = true;
        box.BackColor = UiTheme.Surface;
        box.ForeColor = UiTheme.Text;
        box.Font = UiTheme.Body;
        box.BorderStyle = BorderStyle.FixedSingle;
        UiTheme.ApplyDarkScrollbars(box);
        box.AccessibleName = title;
        panel.Controls.Add(box, 0, 1);
        return panel;
    }
}
