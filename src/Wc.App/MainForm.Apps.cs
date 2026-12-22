using Wc.Core;
using System.Text.Json;
using Wc.Core.Applications;
using Wc.Core.Elevation;
using Wc.Core.Platform;

namespace Wc.App;

public sealed partial class MainForm
{
    private Panel BuildAppsPage() => new ApplicationsPage(AppInventory.Read, ConfirmThenRun,
        request => RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RemoveBloatware, JsonSerializer.Serialize(request))),
        async () => await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:appsfeatures")));

    internal sealed class ApplicationsPage : Panel
    {
        private readonly Func<CancellationToken, AppSnapshot> _read;
        private readonly Action<string, Action> _confirm;
        private readonly Func<BrokerJobs.RemoveBloatwarePayload, BrokerResult> _remove;
        private readonly Func<Task<bool>> _openSettings;
        private readonly WcSearchBox _search = new(Loc.Tr("Название, издатель или ID…"));
        private readonly WcComboBox _origin = new() { Width = 184, AccessibleName = Loc.Tr("Тип приложения") };
        private readonly WcCheckBox _showSystem = new() { Text = Loc.Tr("Показать системные"), AutoSize = true, Margin = new Padding(6, 8, 6, 4) };
        private readonly Label _summary = UiTheme.StyleMuted(new Label { AutoSize = true, UseMnemonic = false }, 0, 0);
        private readonly Label _result = UiTheme.StyleStatus(new Label { AutoSize = true, UseMnemonic = false });
        private readonly Button _scan = MakeAction(Loc.Tr("Показать приложения"), true, WcIconKind.Refresh);
        private readonly Button _stop = MakeAction(Loc.Tr("Остановить поиск"), false);
        private readonly Button _mark = MakeAction(Loc.Tr("Отметить пакет"), false);
        private readonly Button _apply = MakeAction(Loc.Tr("Удалить отмеченные…"), false, WcIconKind.RecycleBin);
        private readonly Button _settings = MakeAction(Loc.Tr("Перейти в параметры…"), false);
        private readonly Button _removeSystem = MakeAction(Loc.Tr("Удалить системное…"), false, WcIconKind.Warning);
        private readonly Button _check = MakeAction(Loc.Tr("Проверить итог"), false, WcIconKind.Search);
        private readonly TextBox _details = UiTheme.StyleLog(new TextBox { AccessibleName = Loc.Tr("Сведения о приложении и итоги") });
        private readonly DataGridView _grid = new()
        {
            AccessibleName = Loc.Tr("Установленные приложения"),
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            ReadOnly = true, EditMode = DataGridViewEditMode.EditProgrammatically, MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, RowHeadersVisible = false,
            BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, Font = UiTheme.Body,
            BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, VirtualMode = true, Dock = DockStyle.Fill, StandardTab = true
        };

        private readonly HashSet<AppRecord> _marked = [];
        private readonly Dictionary<AppImage, Bitmap?> _icons = [];
        private readonly Bitmap _neutral = InventoryIcon.Neutral();
        private bool _loadingIcon;
        private AppSnapshot? _snapshot;
        private AppRecord[] _shown = [];
        private CancellationTokenSource? _pending;
        private bool _busy;
        private int _sortColumn = 2;
        private SortOrder _sortOrder = SortOrder.Ascending;
        private (AppRecord Item, string Sid, long At)? _handoff;
        private string _last = "";

        internal ApplicationsPage(Func<CancellationToken, AppSnapshot> read, Action<string, Action> confirm,
            Func<BrokerJobs.RemoveBloatwarePayload, BrokerResult> remove, Func<Task<bool>> openSettings)
        {
            (_read, _confirm, _remove, _openSettings) = (read, confirm, remove, openSettings);
            Dock = DockStyle.Fill;
            BackColor = UiTheme.Bg;
            var (layout, body) = MakePage(Loc.Tr("Приложения"),
                Loc.Tr("Отметьте галочкой безопасные приложения из магазина и обычные программы. Системные компоненты удаляются только отдельно с предупреждением."));
            Controls.Add(body);
            layout.RowStyles[3].Height = 116;
            var data = new TableLayoutPanel { RowCount = 4, ColumnCount = 1, BackColor = UiTheme.Bg };
            data.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 3; i++) data.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            data.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            AddToTlp(layout, data, 1);
            _origin.Items.AddRange([Loc.Tr("Все приложения"), "Win32", "MSI", "AppX / MSIX", Loc.Tr("Можно отметить")]);
            _origin.SelectedIndex = 0;
            _search.Width = 216;
            _search.Input.MaxLength = 180;
            _summary.Text = Loc.Tr("Нажмите «Показать приложения». Проверка ничего не удаляет.");
            _result.Visible = false;
            _stop.Visible = false;
            data.Controls.Add(MakeButtonRow(_search, _origin, _showSystem, _scan, _stop), 0, 0);
            data.Controls.Add(_summary, 0, 1);
            data.Controls.Add(_result, 0, 2);
            data.Controls.Add(_grid, 0, 3);
            data.SizeChanged += (_, _) => _summary.MaximumSize = _result.MaximumSize =
                new Size(Math.Max(140, data.ClientSize.Width - 10), 0);
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "✓", Width = 40, MinimumWidth = 36,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                SortMode = DataGridViewColumnSortMode.Programmatic, ReadOnly = true
            });
            _grid.Columns.Add(new DataGridViewImageColumn
            {
                HeaderText = "", Width = 38, MinimumWidth = 36, ImageLayout = DataGridViewImageCellLayout.Zoom,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                SortMode = DataGridViewColumnSortMode.NotSortable, ReadOnly = true
            });
            Column(Loc.Tr("Название"), 28, 128);
            Column(Loc.Tr("Издатель"), 19, 96);
            Column(Loc.Tr("Версия"), 11, 72);
            Column(Loc.Tr("Размер"), 11, 76);
            Column(Loc.Tr("Тип и область"), 15, 110);
            Column(Loc.Tr("Действие"), 13, 104);
            _grid.RowTemplate.Height = Math.Max(36, UiTheme.Body.Height + 14);
            TableTheme();
            UiTheme.ApplyDarkScrollbars(_grid);
            _grid.BackColorChanged += (_, _) => TableTheme();
            _grid.CellValueNeeded += (_, e) =>
            {
                if ((uint)e.RowIndex >= (uint)_shown.Length) return;
                var row = _shown[e.RowIndex];
                e.Value = e.ColumnIndex switch
                {
                    0 => "",
                    1 => row.Image != null && _icons.TryGetValue(row.Image, out var bmp) && bmp != null ? bmp : _neutral,
                    2 => row.Title,
                    3 => Fallback(row.Publisher),
                    4 => Fallback(row.Version),
                    5 => row.EstimatedBytes is { } b ? ByteSize.Format(b) : "—",
                    6 => Kind(row) + " · " + Scope(row),
                    7 => Route(row),
                    _ => ""
                };
            };
            _grid.CellPainting += (_, e) =>
            {
                if (e.ColumnIndex != 0 || (uint)e.RowIndex >= (uint)_shown.Length) return;
                var item = _shown[e.RowIndex];
                WcGridHelper.PaintCheckCell(_grid, e, item.Markable, _marked.Contains(item));
            };
            _grid.CellMouseClick += (_, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex == 0) ToggleAt(e.RowIndex);
            };
            _grid.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Space && _grid.CurrentCell?.RowIndex is int r)
                {
                    e.Handled = true;
                    ToggleAt(r);
                }
            };
            _grid.ColumnHeaderMouseClick += (_, e) => ToggleSort(e.ColumnIndex);
            _grid.CurrentCellChanged += (_, _) => UpdateSelection();
            _grid.Scroll += (_, _) => QueueIcons();
            _grid.SizeChanged += (_, _) => QueueIcons();
            _details.Font = UiTheme.Body;
            _details.WordWrap = true;
            AddToTlp(layout, MakeButtonRow(_mark, _apply, _settings, _removeSystem, _check), 2);
            AddToTlp(layout, _details, 3);
            _search.SearchChanged += (_, _) => Filter();
            _origin.SelectedIndexChanged += (_, _) => Filter();
            _showSystem.CheckedChanged += (_, _) => Filter();
            _scan.Click += async (_, _) => await LoadAsync(false);
            _stop.Click += (_, _) => Stop();
            _settings.Click += async (_, _) => await HandOffAsync();
            _removeSystem.Click += async (_, _) => await RemoveSystemAsync();
            _check.Click += async (_, _) => await LoadAsync(true);
            _mark.Click += (_, _) => Toggle();
            _apply.Click += (_, _) => ApplyMarked();
            VisibleChanged += (_, _) =>
            {
                if (!Visible) { Stop(); _marked.Clear(); UpdateSelection(); _grid.Invalidate(); }
                else QueueIcons();
            };
            Disposed += (_, _) => { _pending?.Cancel(); ClearIcons(); _neutral.Dispose(); };
            UpdateSelection();
        }

        private static string Fallback(string value) => value.Length == 0 ? "—" : value;
        private static string Kind(AppRecord item) => item.Type switch
        { AppType.Store => "AppX", AppType.Msi => "MSI", _ => "Win32" };
        private static string Scope(AppRecord item) => item.Origin switch
        {
            AppOrigin.Machine => Loc.Tr("Компьютер"),
            AppOrigin.Machine32 => Loc.Tr("ПК, 32 бита"),
            _ => Loc.Tr("Профиль")
        };

        private string Route(AppRecord item) => item.Route switch
        {
            AppRoute.Protected => AppInventorySensitive(item) ? Loc.Tr("Системный компонент") : Loc.Tr("Только просмотр"),
            AppRoute.WindowsSettings => _marked.Contains(item) ? Loc.Tr("Отмечено к удалению")
                : item.Type == AppType.Msi ? Loc.Tr("MSI · можно отметить") : Loc.Tr("Win32 · можно отметить"),
            _ => _marked.Contains(item) ? Loc.Tr("Отмечено к удалению") : Loc.Tr("Store · можно отметить")
        };

        private void Column(string title, int weight, int min) => _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = title, FillWeight = weight, MinimumWidth = min,
            SortMode = DataGridViewColumnSortMode.Programmatic, ReadOnly = true
        });

        private void TableTheme()
        {
            _grid.BackgroundColor = UiTheme.Surface;
            _grid.GridColor = UiTheme.SubtleBorder;
            _grid.DefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, SelectionBackColor = UiTheme.ActiveSection,
                SelectionForeColor = UiTheme.Text, Padding = new Padding(4, 1, 3, 1), Font = UiTheme.Body
            };
            _grid.AlternatingRowsDefaultCellStyle.BackColor = UiTheme.AlternateRow;
            _grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                ForeColor = UiTheme.Muted, BackColor = UiTheme.Panel, Font = UiTheme.BodyBold,
                SelectionForeColor = UiTheme.Muted, SelectionBackColor = UiTheme.Panel, Padding = new Padding(5, 6, 2, 6)
            };
        }

        private void ClearIcons()
        {
            foreach (var icon in _icons.Values) icon?.Dispose();
            _icons.Clear();
        }

        private async void QueueIcons()
        {
            if (_loadingIcon || IsDisposed || Disposing || !Visible || !IsHandleCreated || _snapshot == null) return;
            _loadingIcon = true;
            try
            {
                while (!IsDisposed && !Disposing && Visible && _snapshot != null && _icons.Count < 512)
                {
                    int first = _grid.FirstDisplayedScrollingRowIndex;
                    if (first < 0) break;
                    var hint = _shown.Skip(first).Take(Math.Min(_grid.DisplayedRowCount(true) + 1, 60))
                        .Select(a => a.Image).FirstOrDefault(h => h != null && !_icons.ContainsKey(h));
                    if (hint == null) break;
                    var atStart = _snapshot;
                    var bmp = await Task.Run(() => InventoryIcon.Read(hint));
                    if (IsDisposed || Disposing || !ReferenceEquals(_snapshot, atStart))
                    { bmp?.Dispose(); continue; }
                    _icons[hint] = bmp;
                    _grid.InvalidateColumn(1);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException) { }
            finally { _loadingIcon = false; }
        }

        private AppRecord? Current => _grid.CurrentCell?.RowIndex is int i && (uint)i < (uint)_shown.Length ? _shown[i] : null;
        private void Stop()
        {
            if (_pending == null) return;
            _pending.Cancel();
            _stop.Enabled = false;
        }

        private void Status(string value)
        {
            _result.Text = value;
            _result.Visible = value.Length != 0;
        }

        internal void Bind(AppSnapshot snapshot)
        {
            _snapshot = snapshot;
            _marked.Clear();
            ClearIcons();
            Filter();
        }

        private void Filter()
        {
            if (_snapshot == null) return;
            _marked.Clear(); // Never carry invisible removals into a filtered view.
            var search = _search.SearchText.Trim();
            _grid.RowCount = 0;
            _shown = _snapshot.Items.Where(a => a.Matches(search)
                && (_showSystem.Checked || a.Route != AppRoute.Protected)
                && (_origin.SelectedIndex switch
                {
                    1 => a.Type == AppType.Desktop, 2 => a.Type == AppType.Msi,
                    3 => !a.Desktop, 4 => a.Markable, _ => true
                })).ToArray();
            SortShown();
            _grid.RowCount = _shown.Length;
            _grid.ClearSelection();
            _grid.CurrentCell = null;
            _grid.Invalidate();
            UpdateSelection();
            QueueIcons();
        }

        private void ToggleSort(int column)
        {
            if (_busy || _pending != null || _snapshot == null || column == 1) return;
            (_sortColumn, _sortOrder) = WcGridHelper.NextSort(_sortColumn, _sortOrder, column, numericDefaultDesc: column is 0 or 5);
            SortShown();
            _grid.ClearSelection();
            _grid.CurrentCell = null;
            _grid.Invalidate();
            UpdateSelection();
            QueueIcons();
        }

        private void SortShown()
        {
            if (_shown.Length <= 1)
            {
                WcGridHelper.UpdateSortGlyphs(_grid, _sortColumn, _sortOrder);
                return;
            }
            int dir = _sortOrder == SortOrder.Descending ? -1 : 1;
            Array.Sort(_shown, (a, b) =>
            {
                int cmp = _sortColumn switch
                {
                    0 => (_marked.Contains(a) ? 2 : a.Markable ? 1 : 0)
                        .CompareTo(_marked.Contains(b) ? 2 : b.Markable ? 1 : 0),
                    3 => string.Compare(a.Publisher, b.Publisher, StringComparison.CurrentCultureIgnoreCase),
                    4 => WcGridHelper.CompareVersions(a.Version, b.Version),
                    5 => (a.EstimatedBytes ?? -1L).CompareTo(b.EstimatedBytes ?? -1L),
                    6 => string.Compare(Kind(a) + Scope(a), Kind(b) + Scope(b), StringComparison.CurrentCultureIgnoreCase),
                    7 => string.Compare(Route(a), Route(b), StringComparison.CurrentCultureIgnoreCase),
                    _ => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase)
                };
                if (cmp != 0) return cmp * dir;
                cmp = string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase);
                return cmp != 0 ? cmp : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
            });
            WcGridHelper.UpdateSortGlyphs(_grid, _sortColumn, _sortOrder);
        }

        private void UpdateSelection()
        {
            if (IsDisposed || Disposing) return;
            var row = Current;
            bool idle = !_busy && _pending == null;
            _scan.Enabled = _search.Enabled = _origin.Enabled = _showSystem.Enabled = idle;
            _mark.Enabled = idle && row?.Markable == true &&
                (_marked.Count < AppRemoval.MaxBatch || _marked.Contains(row));
            _mark.Text = row != null && _marked.Contains(row) ? Loc.Tr("Снять отметку") : Loc.Tr("Отметить пакет");
            _apply.Enabled = idle && _marked.Count != 0;
            _settings.Enabled = idle && row?.Route == AppRoute.WindowsSettings && _marked.Count == 0;
            _removeSystem.Visible = _showSystem.Checked || row?.Route == AppRoute.Protected;
            _removeSystem.Enabled = idle && row?.Route == AppRoute.Protected;
            _check.Visible = _handoff != null;
            _check.Enabled = idle && _handoff != null;
            if (_snapshot != null)
            {
                var hiddenSystem = _showSystem.Checked ? 0 : _snapshot.Items.Count(a => a.Route == AppRoute.Protected);
                _summary.Text = hiddenSystem > 0
                    ? Loc.Tr($"Показано: {_shown.Length} из {_snapshot.Items.Length} (скрыто системных: {hiddenSystem}). Отмечено: {_marked.Count} из {AppRemoval.MaxBatch}. При фильтрации отметки сбрасываются.")
                    : Loc.Tr($"Показано: {_shown.Length} из {_snapshot.Items.Length}. Отмечено: {_marked.Count} из {AppRemoval.MaxBatch}. При фильтрации отметки сбрасываются.");
                if (_snapshot.Incomplete.Length != 0)
                    _summary.Text += " " + Loc.Tr("Неполный список: ") + string.Join(", ", _snapshot.Incomplete.Select(Source));
            }
            _details.Text = (row == null ? "" : Description(row)) +
                (_last == "" ? "" : (row == null ? "" : Environment.NewLine) + _last);
        }

        private static string Source(AppOrigin origin) => origin switch
        {
            AppOrigin.User => "HKCU", AppOrigin.Machine => "HKLM", AppOrigin.Machine32 => "HKLM (32)",
            _ => "AppX / MSIX"
        };

        internal static string Description(AppRecord row)
        {
            var text = string.Join(" · ", row.Title, Fallback(row.Publisher), Fallback(row.Version), Scope(row))
                + Environment.NewLine + Source(row.Origin) + " · " + row.Id;
            if (row.EstimatedBytes is { } bytes) text += " · " + Loc.Tr($"Оценка размера: {bytes / 1024 / 1024} МБ");
            return text + Environment.NewLine + (row.Route switch
            {
                AppRoute.StoreRemoval => Loc.Tr("Приложение Microsoft Store. Можно отметить для удаления из вашей учётной записи. Отката нет."),
                AppRoute.WindowsSettings => Loc.Tr("Обычное приложение (Win32/MSI). Можно отметить: MSI удаляется через Windows Installer, Win32 — через WinGet или параметры Windows."),
                _ when AppInventorySensitive(row) => Loc.Tr("Системный компонент или синхронизация. Удаление возможно только отдельно с правами администратора и предупреждением о безопасности."),
                _ => Loc.Tr("Системный или защищённый пакет. Для удаления используйте отдельную кнопку «Удалить системное…» с предупреждением.")
            });
        }

        private static bool AppInventorySensitive(AppRecord row) =>
            row.Title.Contains("OneDrive", StringComparison.OrdinalIgnoreCase) || row.Title.Contains("WebView", StringComparison.OrdinalIgnoreCase)
            || row.Title.Contains("Edge", StringComparison.OrdinalIgnoreCase);

        private void Toggle()
        {
            if (_grid.CurrentCell?.RowIndex is int rowIndex) ToggleAt(rowIndex);
        }

        private void ToggleAt(int rowIndex)
        {
            if (_busy || _pending != null || (uint)rowIndex >= (uint)_shown.Length) return;
            var item = _shown[rowIndex];
            if (!item.Markable)
            {
                Status(Loc.Tr("Системный компонент или защищённый пакет. Для удаления используйте кнопку «Удалить системное…»."));
                return;
            }
            if (!_marked.Remove(item))
            {
                if (_marked.Count >= AppRemoval.MaxBatch)
                {
                    Status(Loc.Tr($"За один раз можно отметить не более {AppRemoval.MaxBatch} пакетов."));
                    return;
                }
                _marked.Add(item);
            }
            Status("");
            _grid.InvalidateRow(rowIndex);
            UpdateSelection();
        }


        private async Task LoadAsync(bool review)
        {
            if (_pending != null || _busy || IsDisposed || Disposing) return;
            var handoff = review ? _handoff : null;
            if (review && (handoff == null || Environment.TickCount64 - handoff.Value.At > 1800000))
            {
                _handoff = null;
                Status(Loc.Tr("Срок проверки истёк. Загрузите список заново."));
                UpdateSelection();
                return;
            }
            using var op = _pending = new CancellationTokenSource();
            _handoff = null;
            _snapshot = null;
            _shown = [];
            _marked.Clear();
            _last = "";
            _grid.RowCount = 0;
            ClearIcons();
            _stop.Visible = _stop.Enabled = true;
            _summary.Text = Loc.Tr("Считываю список установленных приложений...");
            Status("");
            UpdateSelection();
            try
            {
                var found = await Task.Run(() => _read(op.Token), op.Token);
                op.Token.ThrowIfCancellationRequested();
                if (handoff is { } prev)
                {
                    var report = await Task.Run(() => AppFiles.Review(prev.Item, prev.Sid, found), op.Token);
                    op.Token.ThrowIfCancellationRequested();
                    _last = prev.Item.Title + ": " + Report(report, false);
                }
                if (!IsDisposed && !Disposing)
                {
                    Bind(found);
                    if (handoff != null) Status(Loc.Tr("Сверка регистрации: подробности внизу. Итог деинсталлятора неизвестен."));
                }
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && !Disposing) _summary.Text = Loc.Tr("Поиск остановлен. Список не обновлён.");
            }
            catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing) _summary.Text = e is UnauthorizedAccessException
                    ? Loc.Tr("Откройте OptiBox без повышения прав в своей учётной записи.")
                    : Loc.Tr("Не удалось сверить приложения. Итог не подтверждён.");
            }
            finally
            {
                _pending = null;
                if (!IsDisposed && !Disposing) { _stop.Visible = false; UpdateSelection(); }
            }
        }

        private async Task HandOffAsync()
        {
            if (!_settings.Enabled || Current is not { Desktop: true, Route: AppRoute.WindowsSettings } app || _snapshot == null) return;
            string sid = _snapshot.Sid;
            if (MessageBox.Show(this, Description(app) + "\n\n" +
                Loc.Tr("Открыть общий список приложений в параметрах Windows? Выберите нужную запись там. После завершения вернитесь и нажмите «Проверить итог».") +
                "\n\n" + Loc.Tr("Сохраните работу и данные приложения. Удаление может быть необратимым."),
                AppInfo.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _handoff = null;
            _busy = true;
            UpdateSelection();
            try
            {
                bool opened = await _openSettings();
                if (!IsDisposed && !Disposing && opened)
                {
                    _handoff = (app, sid, Environment.TickCount64);
                    Status(Loc.Tr($"Открыты параметры Windows. После завершения проверьте итог для «{app.Title}». Удаление не подтверждено."));
                }
                else if (!IsDisposed && !Disposing) Status(Loc.Tr("Не удалось открыть параметры Windows."));
            }
            catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException or AccessViolationException))
            {
                if (!IsDisposed && !Disposing) Status(Loc.Tr("Не удалось открыть параметры Windows."));
            }
            finally { _busy = false; UpdateSelection(); }
        }

        private static string SystemCommand(AppRecord app)
        {
            if (!app.Desktop && !string.IsNullOrWhiteSpace(app.Package))
            {
                var safeName = app.Package.Replace("'", "''");
                return $"Get-AppxPackage -Name '{safeName}' | Remove-AppxPackage";
            }
            if (app.Type == AppType.Msi && Guid.TryParseExact(app.Id, "B", out _))
                return $"msiexec.exe /x {app.Id}";
            return "";
        }

        private async Task RemoveSystemAsync()
        {
            if (!_removeSystem.Enabled || Current is not { Route: AppRoute.Protected } app || _snapshot == null) return;
            var command = SystemCommand(app);
            var copyBtn = new TaskDialogButton(Loc.Tr("Скопировать команду"));
            var settingsBtn = new TaskDialogButton(Loc.Tr("Открыть параметры Windows"));
            var cancelBtn = TaskDialogButton.Cancel;
            var page = new TaskDialogPage
            {
                Caption = AppInfo.Name,
                Heading = Loc.Tr("Предупреждение безопасности"),
                Text = Loc.Tr("Удаление системного или защищённого компонента может нарушить работу Windows, Microsoft Store, браузера или других программ. Откат не предусмотрен. Требуются права администратора.") +
                    "\n\n" + app.Title + " · " + Fallback(app.Publisher) + "\n" + app.Id +
                    (command.Length > 0 ? "\n\n" + Loc.Tr("Команда для PowerShell (от имени администратора):") + "\n" + command : ""),
                Icon = TaskDialogIcon.Warning,
                DefaultButton = cancelBtn,
                AllowCancel = true,
            };
            if (command.Length > 0) page.Buttons.Add(copyBtn);
            page.Buttons.Add(settingsBtn);
            page.Buttons.Add(cancelBtn);
            var choice = TaskDialog.ShowDialog(this, page);
            if (choice == copyBtn && command.Length > 0)
            {
                try
                {
                    Clipboard.SetText(command);
                    Status(Loc.Tr("Команда скопирована. Запустите PowerShell от имени администратора, только если уверены."));
                }
                catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException or AccessViolationException))
                {
                    Status(Loc.Tr("Не удалось скопировать команду в буфер обмена."));
                }
                return;
            }
            if (choice == settingsBtn)
            {
                _handoff = null;
                _busy = true;
                UpdateSelection();
                try
                {
                    bool opened = await _openSettings();
                    if (!IsDisposed && !Disposing && opened)
                    {
                        _handoff = (app, _snapshot.Sid, Environment.TickCount64);
                        Status(Loc.Tr($"Открыты параметры Windows. После завершения проверьте итог для «{app.Title}». Удаление не подтверждено."));
                    }
                    else if (!IsDisposed && !Disposing) Status(Loc.Tr("Не удалось открыть параметры Windows."));
                }
                catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException or AccessViolationException))
                {
                    if (!IsDisposed && !Disposing) Status(Loc.Tr("Не удалось открыть параметры Windows."));
                }
                finally { _busy = false; UpdateSelection(); }
            }
        }

        private void ApplyMarked()
        {
            if (!_apply.Enabled || _snapshot == null) return;
            var selection = _shown.Where(_marked.Contains).ToArray();
            var storeApps = selection.Where(a => !a.Desktop && a.Route == AppRoute.StoreRemoval).ToArray();
            var desktopApps = selection.Where(a => a.Desktop && a.Route == AppRoute.WindowsSettings).ToArray();
            if (storeApps.Length == 0 && desktopApps.Length == 0)
            {
                Status(Loc.Tr("Цель удаления не подтверждена. Обновите список приложений."));
                return;
            }
            BrokerJobs.RemoveBloatwarePayload? payload = null;
            if (storeApps.Length > 0)
            {
                payload = AppRemoval.Prepare(_snapshot, storeApps);
                if (payload == null) { Status(Loc.Tr("Цель удаления не подтверждена. Обновите список приложений.")); return; }
            }
            var lines = new List<string>();
            if (storeApps.Length > 0)
                lines.Add(Loc.Tr("Приложения Microsoft Store (понадобится UAC, отката нет):") + "\n" +
                    string.Join("\n", storeApps.Select(a => "• " + a.Title + " · " + Fallback(a.Publisher) + "\n  " + a.Id)));
            if (desktopApps.Length > 0)
                lines.Add(Loc.Tr("Обычные программы (MSI — Windows Installer, Win32 — WinGet или параметры Windows):") + "\n" +
                    string.Join("\n", desktopApps.Select(a => "• " + a.Title + " · " + Fallback(a.Publisher) + " (" + Kind(a) + ")\n  " + a.Id)));
            string preview = Loc.Tr("Удалить отмеченные приложения? Сохраните работу и данные приложений. Удаление может быть необратимым.") +
                "\n\n" + string.Join("\n\n", lines);
            _confirm(preview, () =>
            {
                if (storeApps.Length > 0 && payload != null) RemoveSelected(storeApps, payload, desktopApps);
                else Invoke(() => _ = RemoveDesktopAsync(desktopApps));
            });
        }

        // Runs only in the existing confirmed-operation pipeline (not on the UI thread).
        private void RemoveSelected(AppRecord[] selected, BrokerJobs.RemoveBloatwarePayload payload, AppRecord[] desktopAfter)
        {
            bool allow = false;
            Invoke(() =>
            {
                if (_busy || _pending != null || !Visible || !selected.All(_marked.Contains)) return;
                allow = true;
                _busy = true;
                _handoff = null;
                Status(Loc.Tr("Ждём ответа Windows. Не закрывайте приложение."));
                UpdateSelection();
            });
            if (!allow) return;
            AppSnapshot? after = null;
            string summary = Loc.Tr("Не удалось сверить приложения. Итог не подтверждён.");
            var notes = new List<string>();
            try
            {
                var response = _remove(payload);
                if (!response.HasResultReceipt)
                {
                    summary = response.Cancelled ? Loc.Tr("Запрос отменён. Повторите проверку списка.") : summary;
                    if (!response.Cancelled && !string.IsNullOrWhiteSpace(response.Error)) notes.Add(response.Error);
                    return;
                }
                var results = JsonSerializer.Deserialize<BrokerJobs.RemoveBloatwareResultDto>(response.ResultJson!);
                after = _read(CancellationToken.None);
                int verified = 0;
                for (int i = 0; i < selected.Length; i++)
                {
                    var item = selected[i];
                    bool receipt = AppRemoval.Confirmed(results, i, item);
                    var review = receipt ? AppFiles.Review(item, payload.ExpectedSid!, after) : new AppReview(AppCheck.Unknown);
                    if (receipt && review.Registration == AppCheck.Missing) verified++;
                    string line = item.Title + " · " + item.Id + ": " + Report(review, receipt);
                    if (!receipt && results?.Steps is { } steps && i < steps.Length) line += " " + steps[i].Reason;
                    notes.Add(line);
                }
                summary = (response.Cancelled ? Loc.Tr("Запрос отменён. ") : "") + Loc.Tr($"Удаление подтверждено: {verified} из {selected.Length}. Подробности внизу.");
            }
            catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException or AccessViolationException))
            { notes.Add(Loc.Tr("Повторите проверку списка перед новой попыткой.")); }
            finally
            {
                if (!IsDisposed && !Disposing && IsHandleCreated)
                    Invoke(() =>
                    {
                        _busy = false;
                        _last = string.Join(Environment.NewLine, notes);
                        if (after != null) Bind(after);
                        else
                        {
                            _snapshot = null;
                            _shown = [];
                            _marked.Clear();
                            _grid.RowCount = 0;
                            ClearIcons();
                            _summary.Text = Loc.Tr("Загрузите список заново.");
                        }
                        Status(summary);
                        UpdateSelection();
                        if (desktopAfter.Length > 0) _ = RemoveDesktopAsync(desktopAfter, appendNotes: true);
                    });
            }
        }

        private async Task RemoveDesktopAsync(AppRecord[] desktopApps, bool appendNotes = false)
        {
            if (_busy || IsDisposed || Disposing || desktopApps.Length == 0) return;
            _busy = true;
            _handoff = null;
            Status(Loc.Tr("Запускаем удаление обычных программ…"));
            UpdateSelection();
            var notes = new List<string>();
            bool needSettings = false;
            int done = 0;
            try
            {
                foreach (var item in desktopApps)
                {
                    if (item.Type == AppType.Msi && Guid.TryParseExact(item.Id, "B", out _))
                    {
                        var exitCode = await Task.Run(() =>
                        {
                            var psi = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                                UseShellExecute = false,
                            };
                            psi.ArgumentList.Add("/x");
                            psi.ArgumentList.Add(item.Id);
                            using var proc = System.Diagnostics.Process.Start(psi);
                            if (proc == null) return -1;
                            proc.WaitForExit();
                            return proc.ExitCode;
                        });
                        if (exitCode == 0 || exitCode == 3010)
                        {
                            done++;
                            notes.Add(item.Title + ": " + Loc.Tr("мастер MSI завершился успешно."));
                        }
                        else if (exitCode == 1602)
                            notes.Add(item.Title + ": " + Loc.Tr("удаление отменено пользователем."));
                        else
                            notes.Add(item.Title + ": " + Loc.Tr($"msiexec вернул код {exitCode}."));
                    }
                    else
                    {
                        var wg = await Task.Run(() => PackageUpdates.TryUninstallAsync(item.Title, item.Version));
                        if (wg is { Installed: true })
                        {
                            done++;
                            notes.Add(item.Title + ": " + wg.Detail);
                        }
                        else if (wg is { Cancelled: true })
                        {
                            notes.Add(item.Title + ": " + wg.Detail);
                        }
                        else if (wg is not null)
                        {
                            needSettings = true;
                            notes.Add(item.Title + ": " + wg.Detail + " " + Loc.Tr("Откройте параметры Windows для завершения."));
                        }
                        else
                        {
                            needSettings = true;
                            notes.Add(item.Title + ": " + Loc.Tr("пакет не найден в WinGet — открыты параметры Windows."));
                        }
                    }
                }
                if (needSettings)
                {
                    try { await _openSettings(); }
                    catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException or AccessViolationException)) { }
                }
            }
            catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException or AccessViolationException))
            {
                notes.Add(Loc.Tr("Не удалось завершить удаление. Проверьте список заново."));
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                {
                    _busy = false;
                    _last = appendNotes && _last.Length > 0
                        ? _last + Environment.NewLine + string.Join(Environment.NewLine, notes)
                        : string.Join(Environment.NewLine, notes);
                    _marked.Clear();
                    _grid.Invalidate();
                    Status(Loc.Tr($"Обработано программ: {done} из {desktopApps.Length}. Подробности внизу."));
                    UpdateSelection();
                }
            }
        }

        internal static string Report(AppReview review, bool nativeReceipt)
        {
            if (review.Registration == AppCheck.Unknown) return Loc.Tr("Итог не подтверждён.");
            if (review.Registration == AppCheck.Present) return Loc.Tr("Запись всё ещё присутствует. Удаление не подтверждено.");
            if (review.Registration == AppCheck.Changed) return Loc.Tr("Версия или запись изменилась. Удаление не подтверждено.");
            var result = nativeReceipt ? Loc.Tr("Пакет удалён для текущего пользователя.") :
                Loc.Tr("Запись не найдена. Это не подтверждает успешное удаление или перезагрузку.");
            if (review.RegistrationKey == TraceCheck.Exists) result += " " + Loc.Tr("Сохранился исходный ключ регистрации.");
            else if (review.RegistrationKey == TraceCheck.Unknown) result += " " + Loc.Tr("Исходный ключ не проверен.");
            return result + " " + (review.Folder switch
            {
                TraceCheck.Exists => Loc.Tr($"Сохранилась связанная папка: {review.FolderPath}. Она может быть общей или хранить данные. Ничего не удалено из неё."),
                TraceCheck.NotFound => Loc.Tr("Связанная папка не найдена. Другие места не проверялись."),
                _ => Loc.Tr("Папка не проверялась: нет подтверждённого локального пути или доступа.")
            });
        }
    }
}
