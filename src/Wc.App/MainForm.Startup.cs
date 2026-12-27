using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Primitives;
using Wc.Core.Startup;

namespace Wc.App;

public sealed partial class MainForm
{
    // Read-only by default on Services/Scheduler; Run and StartupFolder Logon entries can
    // be enabled/disabled explicitly in batch via StartupApproved + DPAPI journal revert.
    internal sealed class StartupOverview : Panel
    {
        private readonly Func<CancellationToken, StartupSnapshot> _read;
        private readonly Action<string, Action>? _confirm;
        private readonly Func<BrokerJobRunner.JobRequest[], BrokerResult>? _apply;
        private readonly WcSearchBox _search = new(Loc.Tr("Название или путь…"));
        private readonly WcComboBox _kind = new() { Width = 216, AccessibleName = Loc.Tr("Источник запуска") };
        private readonly Label _summary = UiTheme.StyleMuted(new Label { AutoSize = true, UseMnemonic = false }, 0, 0);
        private readonly Label _issues = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false });
        private readonly Label _resultLabel = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false });
        private readonly Button _readButton = MakeAction(Loc.Tr("Показать записи"), true, WcIconKind.Refresh);
        private readonly Button _cancel = MakeAction(Loc.Tr("Остановить поиск"), false);
        private readonly Button _toggleBtn = MakeAction(Loc.Tr("Включить / отключить"), false);
        private readonly Button _applyBtn = MakeAction(Loc.Tr("Применить изменения"), true, WcIconKind.Check);
        private readonly Button _resetBtn = MakeAction(Loc.Tr("Сбросить"), false);
        private readonly TextBox _info = UiTheme.StyleLog(new TextBox { AccessibleName = Loc.Tr("Подробности запуска") });
        private readonly DataGridView _list = new()
        {
            AccessibleName = Loc.Tr("Записи автозапуска"),
            AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToOrderColumns = false, AllowUserToResizeRows = false,
            ReadOnly = true, EditMode = DataGridViewEditMode.EditProgrammatically,
            ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable,
            RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, Font = UiTheme.Body,
            BackColor = UiTheme.Surface, ForeColor = UiTheme.Text,
            VirtualMode = true, Dock = DockStyle.Fill, StandardTab = true
        };

        private CancellationTokenSource? _pending;
        private bool _applying;
        private StartupSnapshot? _snapshot;
        private Display[] _all = [], _shown = [];
        private readonly Dictionary<StartupItem, bool> _pendingChanges = [];
        private readonly Dictionary<string, StartupImageStatus> _imageHealthCache = new(StringComparer.OrdinalIgnoreCase);
        private int _detailProbeGen;
        private int _sortColumn = 1;
        private SortOrder _sortOrder = SortOrder.Ascending;
        internal sealed record ToggleAction(bool IsTask, string Path, string ValueName);
        private sealed record Display(StartupItem Item, string[] Cells, string Detail, ToggleAction? Target);

        internal StartupOverview(Func<CancellationToken, StartupSnapshot> read,
            Action<string, Action>? confirm = null,
            Func<BrokerJobRunner.JobRequest[], BrokerResult>? apply = null)
        {
            _read = read;
            _confirm = confirm;
            _apply = apply;
            Dock = DockStyle.Fill;
            BackColor = UiTheme.Bg;
            var (layout, body) = MakePage(Loc.Tr("Автозапуск"),
                Loc.Tr("По умолчанию показаны программы из реестра и папок автозагрузки. Планировщик и службы — через фильтр. Программы и сторонние задачи планировщика можно включать и отключать с откатом в журнале."));
            Controls.Add(body);
            layout.RowStyles[3].Height = 104;
            var data = new TableLayoutPanel { RowCount = 5, ColumnCount = 1, BackColor = UiTheme.Bg };
            data.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 4; i++) data.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            data.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            AddToTlp(layout, data, 1);
            _kind.Items.AddRange([
                Loc.Tr("Автозагрузка программ"),
                Loc.Tr("Реестр"),
                Loc.Tr("Папки автозагрузки"),
                Loc.Tr("Планировщик"),
                Loc.Tr("Службы"),
                Loc.Tr("Все источники")
            ]);
            _kind.SelectedIndex = 0;
            _kind.Anchor = AnchorStyles.Left;
            _kind.Margin = new Padding(0, 8, 8, 3);
            _search.Width = 220;
            _search.Anchor = AnchorStyles.Left;
            _search.Margin = new Padding(0, 3, 8, 3);
            _search.Input.MaxLength = 240;
            _cancel.Visible = false;
            var row = MakeButtonRow(_search, _kind, _readButton, _cancel);
            data.Controls.Add(row, 0, 0);
            _summary.Text = Loc.Tr("Список не загружен. Нажмите «Показать записи».");
            data.Controls.Add(_summary, 0, 1);
            _issues.Visible = false;
            _issues.ForeColor = UiTheme.Warning;
            data.Controls.Add(_issues, 0, 2);
            _resultLabel.Visible = false;
            data.Controls.Add(_resultLabel, 0, 3);
            data.SizeChanged += (_, _) =>
            {
                _summary.MaximumSize = _issues.MaximumSize = _resultLabel.MaximumSize =
                    new Size(Math.Max(150, data.ClientSize.Width - 10), 0);
            };
            data.Controls.Add(_list, 0, 4);
            _list.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "✓", Width = 44, MinimumWidth = 40,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                SortMode = DataGridViewColumnSortMode.Programmatic, ReadOnly = true
            });
            AddColumn(Loc.Tr("Название"), 27, 130);
            AddColumn(Loc.Tr("Источник"), 17, 110);
            AddColumn(Loc.Tr("Когда"), 19, 104);
            AddColumn(Loc.Tr("Настройка"), 19, 116);
            AddColumn(Loc.Tr("Сейчас"), 14, 92);
            _list.RowTemplate.Height = Math.Max(34, UiTheme.Body.Height + 16);
            _list.CellToolTipTextNeeded += (_, e) =>
            {
                if (e.ColumnIndex == 0 && (uint)e.RowIndex < (uint)_shown.Length && _shown[e.RowIndex].Target is null)
                    e.ToolTipText = Loc.Tr("Системный компонент — только просмотр");
            };
            ApplyTableTheme();
            UiTheme.ApplyDarkScrollbars(_list);
            _list.BackColorChanged += (_, _) => ApplyTableTheme();
            _list.CellValueNeeded += (_, e) =>
            {
                if ((uint)e.RowIndex >= (uint)_shown.Length) return;
                var display = _shown[e.RowIndex];
                if (e.ColumnIndex == 0) { e.Value = ""; return; }
                if (e.ColumnIndex == 4 && _pendingChanges.TryGetValue(display.Item, out var target))
                {
                    e.Value = target
                        ? Loc.Tr("Включить (ожидает)")
                        : Loc.Tr("Отключить (ожидает)");
                    return;
                }
                if ((uint)(e.ColumnIndex - 1) < 5u)
                    e.Value = display.Cells[e.ColumnIndex - 1];
            };
            _list.CellPainting += (_, e) =>
            {
                if (e.ColumnIndex != 0 || (uint)e.RowIndex >= (uint)_shown.Length) return;
                var d = _shown[e.RowIndex];
                bool can = d.Target is not null;
                bool check = can && DesiredEnabled(d.Item);
                bool pending = _pendingChanges.ContainsKey(d.Item);
                WcGridHelper.PaintCheckCell(_list, e, can, check, pending);
            };
            _list.CellMouseClick += (_, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex == 0) ToggleAt(e.RowIndex);
            };
            _list.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Space && _list.CurrentCell?.RowIndex is int r)
                {
                    e.Handled = true;
                    ToggleAt(r);
                }
            };
            _list.ColumnHeaderMouseClick += (_, e) => ToggleSort(e.ColumnIndex);
            _list.SelectionChanged += (_, _) => { UpdateDetail(); UpdateActionButtons(); };
            _info.Font = UiTheme.Body;
            _info.WordWrap = true;
            AddToTlp(layout, _info, 3);

            var actionArea = new TableLayoutPanel { RowCount = 2, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = UiTheme.Bg };
            actionArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            actionArea.Controls.Add(MakeButtonRow(_toggleBtn, _applyBtn, _resetBtn), 0, 0);
            actionArea.Controls.Add(UiTheme.StyleStatus(new Label
            {
                Text = Loc.Tr("Аргументы скрыты. Сторонние задачи планировщика можно переключать; системные задачи Microsoft, службы и разовые записи — только просмотр."),
                AutoSize = true, UseMnemonic = false
            }), 0, 1);
            AddToTlp(layout, actionArea, 2);
            _info.Text = Loc.Tr("Реестр и папки автозагрузки • включение/отключение через StartupApproved с откатом в журнале.");
            _search.SearchChanged += (_, _) => Filter();
            _kind.SelectedIndexChanged += (_, _) => Filter();
            _readButton.Click += async (_, _) => await RefreshAsync();
            _cancel.Click += (_, _) => Stop();
            _toggleBtn.Click += (_, _) => { if (_list.CurrentCell?.RowIndex is int r) ToggleAt(r); };
            _applyBtn.Click += (_, _) => ApplyPending();
            _resetBtn.Click += (_, _) => ResetPending();
            VisibleChanged += (_, _) => { if (!Visible) Stop(); };
            Disposed += (_, _) => _pending?.Cancel();
            UpdateActionButtons();
        }

        private void AddColumn(string title, int weight, int min) => _list.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = title, FillWeight = weight, MinimumWidth = min,
            SortMode = DataGridViewColumnSortMode.Programmatic, ReadOnly = true
        });

        private void ApplyTableTheme()
        {
            _list.BackgroundColor = UiTheme.Surface;
            _list.GridColor = UiTheme.SubtleBorder;
            _list.DefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = UiTheme.Surface, ForeColor = UiTheme.Text,
                SelectionBackColor = UiTheme.ActiveSection, SelectionForeColor = UiTheme.Text,
                Padding = new Padding(5, 1, 2, 1), Font = UiTheme.Body
            };
            _list.AlternatingRowsDefaultCellStyle.BackColor = UiTheme.AlternateRow;
            _list.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                ForeColor = UiTheme.Muted, BackColor = UiTheme.Panel, Font = UiTheme.BodyBold,
                SelectionForeColor = UiTheme.Muted, SelectionBackColor = UiTheme.Panel,
                Padding = new Padding(5, 6, 2, 6)
            };
        }

        internal void Stop()
        {
            if (_pending is null || _pending.IsCancellationRequested) return;
            _pending.Cancel();
            if (IsDisposed || Disposing) return;
            _cancel.Enabled = false;
            _summary.Text = Loc.Tr("Останавливаем после текущего запроса Windows…");
        }

        private void Status(string text)
        {
            _resultLabel.Text = text;
            _resultLabel.Visible = text.Length > 0;
        }

        internal async Task RefreshAsync()
        {
            if (_pending is not null || _applying || IsDisposed || Disposing) return;
            using var op = _pending = new CancellationTokenSource();
            _readButton.Enabled = false;
            _cancel.Visible = _cancel.Enabled = true;
            _snapshot = null;
            _all = _shown = [];
            _pendingChanges.Clear();
            _list.RowCount = 0;
            _issues.Visible = false;
            Status("");
            _summary.Text = Loc.Tr("Читаем доступные записи на этом компьютере…");
            _info.Clear();
            UpdateActionButtons();
            try
            {
                var found = await Task.Run(() => _read(op.Token), op.Token);
                op.Token.ThrowIfCancellationRequested();
                if (!IsDisposed && !Disposing) Bind(found);
            }
            catch (OperationCanceledException) when (op.IsCancellationRequested)
            {
                if (!IsDisposed && !Disposing) _summary.Text = Loc.Tr("Поиск остановлен. Список не обновлён.");
            }
            catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing) _summary.Text = error is UnauthorizedAccessException
                    ? Loc.Tr("Откройте OptiBox без повышения прав в своей учётной записи.")
                    : Loc.Tr("Не удалось прочитать записи. Повторите проверку позже.");
            }
            finally
            {
                _pending = null;
                if (!IsDisposed && !Disposing)
                {
                    _readButton.Enabled = true;
                    _cancel.Visible = false;
                    _readButton.Text = Loc.Tr("Обновить список");
                    UpdateActionButtons();
                }
            }
        }

        internal void Bind(StartupSnapshot snapshot)
        {
            _snapshot = snapshot;
            _pendingChanges.Clear();
            _all = snapshot.Items.Select(Present).OrderBy(x => x.Cells[0], StringComparer.CurrentCultureIgnoreCase).ToArray();
            var issues = snapshot.Reports.Where(r => r.Coverage != StartupCoverage.Read)
                .Select(r => Origin(r.Origin) + ": " + (r.Coverage == StartupCoverage.Partial
                    ? Loc.Tr("частично") : Loc.Tr("нет данных"))).ToArray();
            _issues.Text = issues.Length == 0 ? "" : Loc.Tr("Неполный обзор: ") + string.Join(" • ", issues);
            _issues.Visible = issues.Length != 0;
            Filter();
        }

        private void Filter()
        {
            if (_snapshot is null) return;
            string query = _search.SearchText.Trim();
            _shown = _all.Where(x => MatchesItem(x.Item, _kind.SelectedIndex)
                && (query.Length == 0 || x.Item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || x.Item.Location.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || x.Item.Image?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true)).ToArray();
            SortShown();
            _list.RowCount = _shown.Length;
            _list.ClearSelection();
            if (_shown.Length > 0) _list.CurrentCell = _list.Rows[0].Cells[1];
            else _list.CurrentCell = null;
            _list.Invalidate();
            UpdateDetail();
            UpdateSummary();
            UpdateActionButtons();
        }

        private void ToggleSort(int column)
        {
            if (_applying || _pending is not null || _snapshot is null) return;
            (_sortColumn, _sortOrder) = WcGridHelper.NextSort(_sortColumn, _sortOrder, column, numericDefaultDesc: column == 0);
            SortShown();
            _list.ClearSelection();
            _list.CurrentCell = null;
            _list.Invalidate();
            UpdateDetail();
            UpdateActionButtons();
        }

        private void SortShown()
        {
            if (_shown.Length <= 1)
            {
                WcGridHelper.UpdateSortGlyphs(_list, _sortColumn, _sortOrder);
                return;
            }
            int dir = _sortOrder == SortOrder.Descending ? -1 : 1;
            Array.Sort(_shown, (a, b) =>
            {
                int cmp = _sortColumn switch
                {
                    0 => SortRank(a).CompareTo(SortRank(b)),
                    2 => string.Compare(a.Cells[1], b.Cells[1], StringComparison.CurrentCultureIgnoreCase),
                    3 => string.Compare(a.Cells[2], b.Cells[2], StringComparison.CurrentCultureIgnoreCase),
                    4 => string.Compare(EffectiveSettingText(a), EffectiveSettingText(b), StringComparison.CurrentCultureIgnoreCase),
                    5 => string.Compare(a.Cells[4], b.Cells[4], StringComparison.CurrentCultureIgnoreCase),
                    _ => string.Compare(a.Cells[0], b.Cells[0], StringComparison.CurrentCultureIgnoreCase)
                };
                if (cmp != 0) return cmp * dir;
                cmp = string.Compare(a.Cells[0], b.Cells[0], StringComparison.CurrentCultureIgnoreCase);
                return cmp != 0 ? cmp : string.Compare(a.Item.Location, b.Item.Location, StringComparison.OrdinalIgnoreCase);
            });
            WcGridHelper.UpdateSortGlyphs(_list, _sortColumn, _sortOrder);
        }

        private int SortRank(Display d)
        {
            if (d.Target is null) return 0;
            return DesiredEnabled(d.Item) ? (_pendingChanges.ContainsKey(d.Item) ? 3 : 2) : 1;
        }

        private string EffectiveSettingText(Display d) =>
            _pendingChanges.TryGetValue(d.Item, out var target)
                ? (target ? Loc.Tr("Включить (ожидает)") : Loc.Tr("Отключить (ожидает)"))
                : d.Cells[3];

        private void UpdateSummary()
        {
            if (_snapshot is null) return;
            if (_all.Length == 0)
            {
                _summary.Text = _snapshot.Reports.Any(x => x.Coverage != StartupCoverage.Read)
                    ? Loc.Tr("Записи не получены. Часть источников недоступна.") : Loc.Tr("В проверенных источниках нет записей.");
                return;
            }
            var baseText = Loc.Tr($"Показано: {_shown.Length} из {_all.Length}.");
            if (_kind.SelectedIndex == 0 && _all.Length > _shown.Length && _search.SearchText.Trim().Length == 0)
                baseText += " " + Loc.Tr("Планировщик и службы скрыты (доступны в фильтре).");
            if (_pendingChanges.Count > 0)
                baseText += " " + Loc.Tr($"Ожидает применения: {_pendingChanges.Count}.");
            _summary.Text = baseText;
        }

        private void UpdateDetail()
        {
            int index = _list.CurrentCell?.RowIndex ?? -1;
            var gen = Interlocked.Increment(ref _detailProbeGen);
            if ((uint)index >= (uint)_shown.Length)
            {
                _info.Text = _all.Length > 0 ? Loc.Tr("Совпадений нет. Измените запрос или источник.") : "";
                return;
            }
            var display = _shown[index];
            if (display.Item.Image is not { } image)
            {
                _info.Text = display.Detail;
                return;
            }
            if (_imageHealthCache.TryGetValue(image, out var cached))
            {
                _info.Text = FormatDetailWithHealth(display.Detail, cached);
                return;
            }
            _info.Text = display.Detail;
            _ = ProbeImageHealthAsync(image, display.Detail, gen);
        }

        private async Task ProbeImageHealthAsync(string image, string baseDetail, int gen)
        {
            try
            {
                var health = await Task.Run(() => StartupInventory.InspectImageHealth(image));
                if (IsDisposed || Disposing) return;
                _imageHealthCache[image] = health;
                if (gen != _detailProbeGen) return;
                _info.Text = FormatDetailWithHealth(baseDetail, health);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                // Keep base detail visible if offline signature inspection fails.
            }
        }

        private static string FormatDetailWithHealth(string baseDetail, StartupImageStatus health)
        {
            string? healthText = health switch
            {
                StartupImageStatus.Missing => Loc.Tr("файл отсутствует (битая запись)"),
                StartupImageStatus.Signed => Loc.Tr("подпись подтверждена"),
                StartupImageStatus.Unsigned => Loc.Tr("файл не подписан"),
                _ => null,
            };
            return healthText is null
                ? baseDetail
                : baseDetail + Environment.NewLine + Loc.Tr($"Проверка файла: {healthText}");
        }

        private void UpdateActionButtons()
        {
            if (IsDisposed || Disposing) return;
            bool idle = !_applying && _pending is null;
            _readButton.Enabled = _search.Enabled = _kind.Enabled = idle;
            int idx = _list.CurrentCell?.RowIndex ?? -1;
            bool canToggle = idle && (uint)idx < (uint)_shown.Length && _shown[idx].Target is not null;
            _toggleBtn.Enabled = canToggle && _apply is not null;
            _applyBtn.Enabled = idle && _apply is not null && _pendingChanges.Count > 0;
            _resetBtn.Enabled = idle && _pendingChanges.Count > 0;
        }

        internal static bool InitialEnabled(StartupItem item) => item.Setting != StartupSetting.Disabled;
        private bool DesiredEnabled(StartupItem item) => _pendingChanges.TryGetValue(item, out var target) ? target : InitialEnabled(item);

        private void ToggleAt(int rowIndex)
        {
            if (_applying || _pending is not null || (uint)rowIndex >= (uint)_shown.Length) return;
            var d = _shown[rowIndex];
            if (_apply is null || d.Target is null)
            {
                Status(d.Target is null
                    ? Loc.Tr("Эту запись (служба, задача Microsoft, разовая или скрытая) нельзя переключать здесь — только просмотр.")
                    : "");
                return;
            }
            bool next = !DesiredEnabled(d.Item);
            if (next == InitialEnabled(d.Item))
                _pendingChanges.Remove(d.Item);
            else
                _pendingChanges[d.Item] = next;
            Status("");
            _list.InvalidateRow(rowIndex);
            UpdateSummary();
            UpdateActionButtons();
        }

        private void ResetPending()
        {
            if (_applying || _pendingChanges.Count == 0) return;
            _pendingChanges.Clear();
            Status("");
            _list.Invalidate();
            UpdateSummary();
            UpdateActionButtons();
        }

        private void ApplyPending()
        {
            if (_applying || _pending is not null || _apply is null || _confirm is null || _pendingChanges.Count == 0) return;
            var batch = _all.Where(d => d.Target is not null && _pendingChanges.ContainsKey(d.Item))
                .Select(d => (Display: d, Target: d.Target!, Enable: _pendingChanges[d.Item]))
                .GroupBy(b => (b.Target.IsTask, b.Target.Path, b.Target.ValueName))
                .Select(g => g.Last())
                .ToArray();
            if (batch.Length == 0) return;

            var toEnable = batch.Where(b => b.Enable).Select(b => "  + " + b.Display.Item.Name).ToArray();
            var toDisable = batch.Where(b => !b.Enable).Select(b => "  - " + b.Display.Item.Name).ToArray();
            var sections = new List<string> { Loc.Tr($"Применить изменения автозапуска ({batch.Length})? Понадобится подтверждение UAC.") };
            if (toEnable.Length > 0) sections.Add(Loc.Tr("Включить:") + Environment.NewLine + string.Join(Environment.NewLine, toEnable));
            if (toDisable.Length > 0) sections.Add(Loc.Tr("Отключить:") + Environment.NewLine + string.Join(Environment.NewLine, toDisable));
            sections.Add(Loc.Tr("Команды программ не удаляются; изменения можно откатить в «Журнале»."));
            _confirm(string.Join(Environment.NewLine + Environment.NewLine, sections), () => ExecutePending(batch));
        }

        private void ExecutePending((Display Display, ToggleAction Target, bool Enable)[] batch)
        {
            bool allow = false;
            Invoke(() =>
            {
                if (_applying || _pending is not null || !Visible) return;
                allow = true;
                _applying = true;
                Status(Loc.Tr("Применяем настройки автозапуска…"));
                UpdateActionButtons();
            });
            if (!allow) return;

            string statusText = Loc.Tr("Не удалось применить изменения автозапуска.");
            StartupSnapshot? refreshed = null;
            try
            {
                var jobs = batch.Select(b => b.Target.IsTask
                    ? new BrokerJobRunner.JobRequest(
                        WcCapability.SetStartupTask,
                        JsonSerializer.Serialize(new BrokerJobs.SetStartupTaskPayload(b.Target.Path, b.Enable)))
                    : new BrokerJobRunner.JobRequest(
                        WcCapability.SetStartupEntry,
                        JsonSerializer.Serialize(new BrokerJobs.SetStartupPayload(b.Target.Path, b.Target.ValueName, b.Enable))))
                    .ToArray();
                var res = _apply!(jobs);
                if (res.Cancelled)
                {
                    statusText = Loc.Tr("Изменение автозапуска отменено.");
                    return;
                }
                if (res.ResultJson is null && res.AllResults.Count == 0)
                {
                    statusText = string.IsNullOrWhiteSpace(res.Error) ? statusText : res.Error;
                    return;
                }
                var jobJsons = res.AllResults.Count > 0 ? res.AllResults : [res.ResultJson];
                int okCount = jobJsons.Count(j => BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(j)?.Ok == true);
                refreshed = _read(CancellationToken.None);
                statusText = okCount == batch.Length
                    ? Loc.Tr($"Применено записей: {okCount} из {batch.Length}. Откатить можно в «Журнале».")
                    : Loc.Tr($"Применено записей: {okCount} из {batch.Length}. Подробности в «Журнале».");
                if (!res.Ok && !string.IsNullOrWhiteSpace(res.Error)) statusText += " " + res.Error;
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                statusText = Loc.Tr("Не удалось обновить записи после применения.");
            }
            finally
            {
                if (!IsDisposed && !Disposing && IsHandleCreated)
                {
                    Invoke(() =>
                    {
                        _applying = false;
                        if (refreshed is not null) Bind(refreshed);
                        Status(statusText);
                        UpdateActionButtons();
                    });
                }
            }
        }

        internal static ToggleAction? ToggleTarget(StartupItem item)
        {
            if (item.Hidden || string.IsNullOrWhiteSpace(item.Name))
                return null;

            if (item.Origin == StartupOrigin.Scheduler)
            {
                if (item.Setting is not (StartupSetting.Enabled or StartupSetting.Disabled))
                    return null;
                if (TaskManager.IsProtectedStartupTaskPath(item.Location))
                    return null;
                return new ToggleAction(true, item.Location, "");
            }

            if (item.When != StartupWhen.Logon
                || item.Setting is not (StartupSetting.Enabled or StartupSetting.Disabled or StartupSetting.Registered)
                || item.Name.Contains('\\'))
                return null;
            return item.Origin switch
            {
                StartupOrigin.UserRun when item.Location.EndsWith(@"\Wow6432Node\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase)
                    => new ToggleAction(false, $@"HKCU:\{StartupService.ApprovedSubKey32}", item.Name),
                StartupOrigin.UserRun when item.Location.EndsWith(@"\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase)
                    => new ToggleAction(false, $@"HKCU:\{StartupService.ApprovedSubKey}", item.Name),
                StartupOrigin.MachineRun when item.Location.EndsWith(@"\Wow6432Node\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase)
                    => new ToggleAction(false, $@"HKLM:\{StartupService.ApprovedSubKey32}", item.Name),
                StartupOrigin.MachineRun when item.Location.EndsWith(@"\Microsoft\Windows\CurrentVersion\Run", StringComparison.OrdinalIgnoreCase)
                    => new ToggleAction(false, $@"HKLM:\{StartupService.ApprovedSubKey}", item.Name),
                StartupOrigin.UserFolder => new ToggleAction(false, $@"HKCU:\{StartupService.ApprovedFolderSubKey}", item.Name),
                StartupOrigin.CommonFolder => new ToggleAction(false, $@"HKLM:\{StartupService.ApprovedFolderSubKey}", item.Name),
                _ => null
            };
        }

        internal static bool MatchesItem(StartupItem item, int index) => index switch
        {
            0 => item.Origin is StartupOrigin.UserRun or StartupOrigin.MachineRun or StartupOrigin.UserFolder or StartupOrigin.CommonFolder
                && item.When == StartupWhen.Logon,
            5 => true,
            _ => Matches(item.Origin, index)
        };

        internal static bool Matches(StartupOrigin type, int index) => index switch
        {
            1 => type is StartupOrigin.MachineRun or StartupOrigin.UserRun,
            2 => type is StartupOrigin.CommonFolder or StartupOrigin.UserFolder,
            3 => type == StartupOrigin.Scheduler,
            4 => type == StartupOrigin.Service,
            _ => true
        };

        private static string Origin(StartupOrigin origin) => origin switch
        {
            StartupOrigin.UserRun => Loc.Tr("Реестр • HKCU"),
            StartupOrigin.MachineRun => Loc.Tr("Реестр • HKLM"),
            StartupOrigin.UserFolder => Loc.Tr("Папка пользователя"),
            StartupOrigin.CommonFolder => Loc.Tr("Общая папка"),
            StartupOrigin.Scheduler => Loc.Tr("Планировщик"),
            _ => Loc.Tr("Службы")
        };

        internal static string Detail(StartupItem item) => Present(item).Detail;
        private static Display Present(StartupItem item)
        {
            string name = string.IsNullOrWhiteSpace(item.Name) ? Loc.Tr("Без названия") : item.Name;
            string origin = Origin(item.Origin);
            string when = item.When switch
            {
                StartupWhen.Boot => Loc.Tr("При загрузке"),
                StartupWhen.ServiceStart => Loc.Tr("При запуске Windows"),
                StartupWhen.Once => Loc.Tr("Разово при входе"),
                StartupWhen.AdminOnce => Loc.Tr("Разово • вход админа"),
                _ => Loc.Tr("При входе")
            };
            string status = item.Setting switch
            {
                StartupSetting.Enabled => Loc.Tr("Включено"),
                StartupSetting.Disabled => Loc.Tr("Отключено"),
                StartupSetting.Automatic => Loc.Tr("Автоматически"),
                StartupSetting.Registered => Loc.Tr("Есть запись"),
                _ => Loc.Tr("Неизвестно")
            };
            string current = item.Observed switch
            {
                StartupObserved.Running => Loc.Tr("Выполняется"),
                StartupObserved.Stopped => Loc.Tr("Остановлена"),
                StartupObserved.Ready => Loc.Tr("Готово к запуску"),
                StartupObserved.Queued => Loc.Tr("В очереди"),
                _ => Loc.Tr("Неизвестно")
            };
            string scope = item.Scope switch
            {
                StartupReach.User => Loc.Tr("Текущий пользователь"),
                StartupReach.Machine => Loc.Tr("Компьютер"),
                StartupReach.Everyone => Loc.Tr("Все пользователи"),
                StartupReach.SpecificAccount => Loc.Tr("Указанная в задании учётная запись"),
                _ => Loc.Tr("Пользователь не указан")
            };
            string label = item.Hidden ? Loc.Tr($"Скрыто • {name}") : name;
            string detail = string.Join("  •  ", label, origin, scope) + Environment.NewLine
                + string.Join("  •  ", when, Loc.Tr($"Настройка: {status}"), Loc.Tr($"Сейчас: {current}")) + Environment.NewLine
                + Loc.Tr($"Источник: {item.Location}");
            if (item.Image is { } image)
            {
                detail += Environment.NewLine + Loc.Tr($"Программа: {image}");
            }
            string hint = item.Origin switch
            {
                StartupOrigin.Scheduler => Loc.Tr("Настройка относится к триггеру, состояние — ко всему заданию. Условия запуска не проверялись."),
                StartupOrigin.Service => Loc.Tr("Включены службы с отложенным стартом. Состояние зафиксировано на момент проверки."),
                _ when item.When == StartupWhen.AdminOnce => Loc.Tr("Разовый запуск HKLM зависит от входа администратора после перезагрузки."),
                _ => Loc.Tr("Запись или отметка Windows не гарантирует запуск. Процессы не сопоставлялись.")
            };
            return new(item, [label, origin, when, status, current], detail + Environment.NewLine + hint, ToggleTarget(item));
        }
    }
}
