using System.ComponentModel;
using System.Diagnostics;
using Wc.Core.Applications;
using Wc.Core.Platform;

namespace Wc.App;

/// <summary>Plan v3 S7: diff review dialog. Folder candidates are exclusively the collapsed
/// AddedRootFolders of this saved snapshot — there is NO free-text path input. Services and tasks
/// are never deleted: only journaled disable (Manual / Enable=false) via broker.</summary>
public sealed class InstallDiffDialog : Form
{
    private readonly InstallTrackingSession _session;
    private readonly InstallDiffResult _diff;
    private readonly SnapshotFolderCandidate[] _folderCandidates;
    private readonly CheckedListBox _foldersBox = new();
    private readonly ListView _uninstallList = new();
    private readonly CheckedListBox _disableBox = new();
    private readonly ListView _sharedFilesList = new();
    private readonly List<(bool IsService, string Value, string Display)> _disableTargets = [];

    public InstallDiffDialog(InstallTrackingSession session) : this(session, null) { }

    internal InstallDiffResult Diff => _diff;

    internal InstallDiffDialog(InstallTrackingSession session, InstallDiffResult? computed)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _diff = computed ?? session.ComputeDiff();
        _folderCandidates = _diff.AddedRootFolders.ToArray();

        Text = Loc.Tr("Снимок установки — сравнение «до» и «после»");
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1180, 740);
        MinimumSize = new Size(900, 560);
        BackColor = UiTheme.Bg;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        ShowInTaskbar = false;
        MinimizeBox = false;
        UiTheme.ApplyTitleBar(this);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(14), BackColor = UiTheme.Bg };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var summary = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(1120, 0),
            UseMnemonic = false,
            ForeColor = UiTheme.Text,
            Text = Loc.Tr($"Установщик: {Path.GetFileName(session.InstallerPath)}; сессия: {session.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {session.FinishedUtc.ToLocalTime():HH:mm:ss}") + Environment.NewLine
                + Loc.Tr($"Новых папок: {_diff.AddedRootFolders.Length}; новых файлов всего: {_diff.AddedFiles.Length} (в старых общих папках: {_diff.AddedFilesInExistingFolders.Length}); изменённых файлов: {_diff.ChangedFiles.Length}; новых записей приложений: {_diff.AddedUninstallEntries.Length}; новых служб: {_diff.AddedServices.Length}; новых задач: {_diff.AddedTasks.Length}")
                + (_diff.IsIncompleteSnapshot ? Environment.NewLine + Loc.Tr("ВНИМАНИЕ: снимок уперся в лимит перечисления — он неполный; очистка потребует дополнительного предупреждения.") : "")
                + (session.StoppedEarly ? Environment.NewLine + Loc.Tr("Отслеживание завершено досрочно пользователем — снимок «после» сделан раньше стабилизации.") : ""),
        };
        layout.Controls.Add(summary, 0, 0);

        var tabs = new TabControl { Dock = DockStyle.Fill, BackColor = UiTheme.Panel, ForeColor = UiTheme.Text };
        tabs.TabPages.Add(BuildFoldersTab());
        tabs.TabPages.Add(BuildUninstallTab());
        tabs.TabPages.Add(BuildServicesTasksTab());
        tabs.TabPages.Add(BuildSharedFilesTab());
        layout.Controls.Add(tabs, 0, 1);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, BackColor = UiTheme.Bg };
        var close = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Закрыть"), AutoSize = true, MinimumSize = new Size(110, 36) }, true);
        close.DialogResult = DialogResult.Cancel;
        CancelButton = close;
        bottom.Controls.Add(close);
        layout.Controls.Add(bottom, 0, 2);
        Controls.Add(layout);
    }

    private TabPage BuildFoldersTab()
    {
        var page = new TabPage(Loc.Tr("Новые папки")) { BackColor = UiTheme.Bg, ForeColor = UiTheme.Text };
        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10), BackColor = UiTheme.Bg };
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("Показаны только целые папки, которых НЕ было в снимке «до». По умолчанию ничего не отмечено. Перед удалением папки перепроверяются политикой, отсутствием ссылок и наличием более новых пользовательских файлов. Очистка выполняется через Корзину Windows."),
            AutoSize = true, MaximumSize = new Size(1100, 0), UseMnemonic = false,
        }, 0, 0), 0, 0);

        foreach (var f in _folderCandidates)
            _foldersBox.Items.Add($"{ByteSize.Format(f.Bytes)} · {f.FileCount} файлов · {f.FullPath}");
        StyleCheckedList(_foldersBox, Loc.Tr("Новые папки-кандидаты из снимка"));
        tlp.Controls.Add(_foldersBox, 0, 1);

        var btn = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Проверить и переместить выбранные остатки в Корзину…"), AutoSize = true, MinimumSize = new Size(0, 36) }, true);
        btn.Click += (_, _) =>
        {
            if (SelectedFoldersForClean.Count == 0)
            {
                MessageBox.Show(this, Loc.Tr("Сначала отметьте хотя бы одну папку галочкой."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            CleanRequested = true;
            DialogResult = DialogResult.OK;
            Close();
        };
        tlp.Controls.Add(btn, 0, 2);
        page.Controls.Add(tlp);
        return page;
    }

    private TabPage BuildUninstallTab()
    {
        var page = new TabPage(Loc.Tr("Приложения и записи удаления")) { BackColor = UiTheme.Bg, ForeColor = UiTheme.Text };
        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10), BackColor = UiTheme.Bg };
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr($"Добавлено записей Uninstall: {_diff.AddedUninstallEntries.Length}; исчезло записей (примерно после штатного удаления): {_diff.RemovedUninstallEntries.Length}. Строка UninstallString из реестра НИКОГДА не выполняется напрямую: строгий GUID запускает msiexec /x, иначе открывается appwiz.cpl."),
            AutoSize = true, MaximumSize = new Size(1100, 0), UseMnemonic = false,
        }, 0, 0), 0, 0);

        _uninstallList.View = View.Details;
        _uninstallList.FullRowSelect = true;
        _uninstallList.MultiSelect = false;
        _uninstallList.Columns.Add(Loc.Tr("Приложение"), 250);
        _uninstallList.Columns.Add(Loc.Tr("Версия"), 100);
        _uninstallList.Columns.Add(Loc.Tr("Издатель"), 180);
        _uninstallList.Columns.Add(Loc.Tr("Ключ реестра"), 260);
        UiTheme.StyleListViewHeader(_uninstallList);
        UiTheme.ApplyDarkScrollbars(_uninstallList);
        foreach (var u in _diff.AddedUninstallEntries)
        {
            var item = new ListViewItem(string.IsNullOrWhiteSpace(u.DisplayName) ? u.KeyName : u.DisplayName) { Tag = u };
            item.SubItems.Add(u.DisplayVersion);
            item.SubItems.Add(u.Publisher);
            item.SubItems.Add(u.HiveView + @"\" + u.KeyName);
            _uninstallList.Items.Add(item);
        }
        tlp.Controls.Add(_uninstallList, 0, 1);

        var btn = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Запустить штатное удаление выбранной записи…"), AutoSize = true, MinimumSize = new Size(0, 36) }, false);
        btn.Click += (_, _) => LaunchSelectedUninstallEntry();
        tlp.Controls.Add(btn, 0, 2);
        page.Controls.Add(tlp);
        return page;
    }

    private void LaunchSelectedUninstallEntry()
    {
        if (_uninstallList.SelectedItems.Count != 1 || _uninstallList.SelectedItems[0].Tag is not UninstallEntryInfo u)
        {
            MessageBox.Show(this, Loc.Tr("Выберите запись приложения в списке."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var psi = UninstallLaunchPlanner.BuildUninstallStartInfo(u.KeyName, out var modeDesc);
        if (string.Equals(psi.FileName, UninstallLaunchPlanner.ControlExePath, StringComparison.OrdinalIgnoreCase)
            && !File.Exists(UninstallLaunchPlanner.ControlExePath))
        {
            try { Process.Start(new ProcessStartInfo(UninstallLaunchPlanner.FallbackSettingsUri) { UseShellExecute = true })?.Dispose(); } catch { }
            return;
        }
        if (MessageBox.Show(this, Loc.Tr($"Штатное удаление «{u.DisplayName}» ({modeDesc})? Процесс запускается напрямую без shell и без строки UninstallString из реестра."), Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1) != DialogResult.Yes) return;
        try { Process.Start(psi)?.Dispose(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private TabPage BuildServicesTasksTab()
    {
        var page = new TabPage(Loc.Tr("Службы и задачи")) { BackColor = UiTheme.Bg, ForeColor = UiTheme.Text };
        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10), BackColor = UiTheme.Bg };
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr("OptiBox не удаляет записи служб и задачи. Можно только выборочно отключить выбранные элементы через журнальный брокер (служба -> тип запуска Manual, задача -> Disable): агент проверяет защищённые службы/задачи, а изменение откатывается через Журнал."),
            AutoSize = true, MaximumSize = new Size(1100, 0), UseMnemonic = false,
        }, 0, 0), 0, 0);

        foreach (var s in _diff.AddedServices)
        {
            _disableTargets.Add((true, s.Name, $"[Служба] {s.Name} ({s.DisplayName}) · {s.State}"));
            _disableBox.Items.Add(_disableTargets[^1].Display);
        }
        foreach (var t in _diff.AddedTasks)
        {
            _disableTargets.Add((false, t.FullPath, $"[Задача] {t.FullPath} · {t.State}"));
            _disableBox.Items.Add(_disableTargets[^1].Display);
        }
        StyleCheckedList(_disableBox, Loc.Tr("Новые службы и задачи для выборочного отключения"));
        tlp.Controls.Add(_disableBox, 0, 1);

        var btn = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Отключить выбранные через брокер (с откатом)"), AutoSize = true, MinimumSize = new Size(0, 36) }, false);
        btn.Click += (_, _) =>
        {
            if (SelectedServicesToDisable.Count + SelectedTasksToDisable.Count == 0)
            {
                MessageBox.Show(this, Loc.Tr("Сначала отметьте службы или задачи."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DisableServicesTasksRequested = true;
            DialogResult = DialogResult.OK;
            Close();
        };
        tlp.Controls.Add(btn, 0, 2);
        page.Controls.Add(tlp);
        return page;
    }

    private TabPage BuildSharedFilesTab()
    {
        var page = new TabPage(Loc.Tr("Изменения в общих папках (только просмотр)")) { BackColor = UiTheme.Bg, ForeColor = UiTheme.Text };
        var tlp = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(10), BackColor = UiTheme.Bg };
        tlp.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tlp.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tlp.Controls.Add(UiTheme.StyleMuted(new Label
        {
            Text = Loc.Tr($"Добавленные файлы внутри СТАРЫХ общих папок (всего: {_diff.AddedFilesInExistingFolders.Length}; показаны первые {Math.Min(500, _diff.AddedFilesInExistingFolders.Length)}). Отдельные файлы внутри существующих папок могут использоваться другими программами — их убирает штатный деинсталлятор, OptiBox их автоматически не удаляет."),
            AutoSize = true, MaximumSize = new Size(1100, 0), UseMnemonic = false,
        }, 0, 0), 0, 0);

        _sharedFilesList.View = View.Details;
        _sharedFilesList.FullRowSelect = true;
        _sharedFilesList.Columns.Add(Loc.Tr("Путь к новому файлу (только просмотр)"), 900);
        _sharedFilesList.Columns.Add(Loc.Tr("Размер"), 120);
        UiTheme.StyleListViewHeader(_sharedFilesList);
        UiTheme.ApplyDarkScrollbars(_sharedFilesList);
        var roots = _session.After.Roots.ToDictionary(r => r.RootId, r => r.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var f in _diff.AddedFilesInExistingFolders.Take(500))
        {
            roots.TryGetValue(f.RootId, out var rootPath);
            var full = string.IsNullOrEmpty(rootPath) ? f.RelativePath : Path.Combine(rootPath, f.RelativePath);
            var item = new ListViewItem(full);
            item.SubItems.Add(ByteSize.Format(f.Size));
            _sharedFilesList.Items.Add(item);
        }
        tlp.Controls.Add(_sharedFilesList, 0, 1);
        page.Controls.Add(tlp);
        return page;
    }

    private static void StyleCheckedList(CheckedListBox box, string accessibleName)
    {
        box.Dock = DockStyle.Fill;
        box.CheckOnClick = true;
        box.BackColor = UiTheme.Surface;
        box.ForeColor = UiTheme.Text;
        box.Font = UiTheme.Body;
        box.BorderStyle = BorderStyle.FixedSingle;
        box.HorizontalScrollbar = true;
        UiTheme.ApplyDarkScrollbars(box);
        box.AccessibleName = accessibleName;
    }

    internal void SetFolderCheckedForTest(int index, bool value)
    {
        if ((uint)index < (uint)_foldersBox.Items.Count) _foldersBox.SetItemChecked(index, value);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool CleanRequested { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool DisableServicesTasksRequested { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<SnapshotFolderCandidate> SelectedFoldersForClean
    {
        get
        {
            // Intersect strictly with indices of the original snapshot candidates — no arbitrary paths.
            var chosen = new HashSet<int>(_foldersBox.CheckedIndices.Cast<int>());
            return _folderCandidates.Where((_, i) => chosen.Contains(i)).ToArray();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<string> SelectedServicesToDisable =>
        _disableBox.CheckedIndices.Cast<int>().Where(i => i >= 0 && i < _disableTargets.Count && _disableTargets[i].IsService)
            .Select(i => _disableTargets[i].Value).ToArray();

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<string> SelectedTasksToDisable =>
        _disableBox.CheckedIndices.Cast<int>().Where(i => i >= 0 && i < _disableTargets.Count && !_disableTargets[i].IsService)
            .Select(i => _disableTargets[i].Value).ToArray();
}
