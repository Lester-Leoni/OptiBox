using System.Diagnostics;
using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Systems;
using Wc.Core.Updates;

namespace Wc.App;

internal readonly record struct UpdateSelection(bool Drivers, int Count)
{
    public bool OverLimit => Drivers && Count > DriverUpdates.MaxSelection;
    public bool CanInstall => Count > 0 && !OverLimit;
}

public sealed partial class MainForm
{
    private Task<DriverScan>? _driverUpdateSearch;
    private Task<PackageScan>? _packageUpdateSearch;

    private void ShowUpdates(bool drivers)
    {
        if (_busy) return;
        using var dialog = new UpdatesDialog(this, drivers, _settings.AdvancedMode);
        dialog.ShowDialog(this);
    }

    internal static string CheckedUpdatesSummary(int count, DateTime checkedAt) => count switch
    {
        < 0 => Loc.Tr("Проверка не завершена."),
        0 => Loc.Tr($"{checkedAt:g} · подходящих обновлений не найдено."),
        _ => Loc.Tr($"{checkedAt:g} · найдено обновлений: {count}.")
    };

    internal static bool AllRequireManualWindowsUpdate(UpdateReport report) =>
        !report.Cancelled
        && report.Lines.Length > 0
        && report.Lines.All(x => x.Installed
            || string.Equals(x.Detail, Loc.Tr("Windows требует отдельного подтверждения."), StringComparison.Ordinal));

    private sealed class UpdatesDialog : Form
    {
        private readonly MainForm _owner;
        private readonly bool _drivers;
        private readonly Label _status;
        private readonly TableLayoutPanel _progressPanel = new()
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = 2,
            BackColor = UiTheme.Bg, Margin = new Padding(0, 6, 0, 2), Visible = false,
        };
        private readonly Label _progressDetail = UiTheme.StyleMuted(new Label
        {
            AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false, Margin = new Padding(0, 0, 0, 4),
        }, 0, 0);
        private readonly WcProgressBar _progressBar = new()
        {
            Dock = DockStyle.Fill, Height = 12, MinimumSize = new Size(0, 12), Margin = new Padding(0, 2, 0, 0),
        };
        private readonly TextBox _receipt = new()
        {
            Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
            BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Visible = false,
        };
        private readonly WcCheckList _checklist = new();
        private readonly Button _install;
        private readonly Button _stop;
        private readonly Button _exclude;
        private readonly Button _bulk;
        private readonly Button _clear;
        private readonly Button _fallback;
        private string _scopeNote = "";
        private Offer[] _offers = [];
        private bool _running;
        private volatile bool _cancel;
        private CancellationTokenSource? _searchCancellation;

        private sealed record Offer(string Title, string Subtitle, bool Suggested,
            PackageOffer? Package = null, DriverOffer? Driver = null);

        public UpdatesDialog(MainForm owner, bool drivers, bool advanced)
        {
            _owner = owner;
            _drivers = drivers;
            Text = drivers ? Loc.Tr("Обновления драйверов") : Loc.Tr("Обновления программ");
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(780, 500);
            MinimumSize = new Size(605, 430);
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            BackColor = UiTheme.Bg;
            Font = UiTheme.Body;
            UiTheme.ApplyTitleBar(this);

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 5,
                BackColor = UiTheme.Bg,
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(UiTheme.StyleHeading(new Label { Text = Text, AutoSize = true }), 0, 0);
            _status = UiTheme.StyleMuted(new Label { AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false }, 0, 0);
            _status.MaximumSize = new Size(610, 0);
            layout.ClientSizeChanged += (_, _) =>
            {
                var w = Math.Max(120, layout.ClientSize.Width - layout.Padding.Horizontal - _status.Margin.Horizontal);
                _status.MaximumSize = new Size(w, 0);
                _progressDetail.MaximumSize = new Size(w, 0);
            };
            layout.Controls.Add(_status, 0, 1);

            _progressPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _progressPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _progressPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
            _progressPanel.Controls.Add(_progressDetail, 0, 0);
            _progressPanel.Controls.Add(_progressBar, 0, 1);
            layout.Controls.Add(_progressPanel, 0, 2);

            var listHost = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 8) };
            _checklist.Dock = DockStyle.Fill;
            _checklist.AccessibleName = Text;
            _receipt.AccessibleName = Loc.Tr("Результаты обновления");
            UiTheme.ApplyDarkScrollbars(_receipt);
            listHost.Controls.Add(_receipt);
            listHost.Controls.Add(_checklist);
            layout.Controls.Add(listHost, 0, 3);

            _install = MakeAction(Loc.Tr("Установить выбранные"), accent: true);
            _install.MinimumSize = new Size(0, 36);
            _install.Click += async (_, _) =>
            {
                try { await InstallAsync(); }
                catch (Exception ex)
                {
                    if (!IsDisposed) _status.Text = Loc.Tr($"[ОШИБКА] {ex.Message}");
                }
            };
            _install.Enabled = false;
            _stop = HomeAction(Loc.Tr("Закрыть"), StopOrClose);
            CancelButton = _stop;
            _exclude = HomeAction(Loc.Tr("Исключить программу"), TogglePackageExclusion);
            _exclude.Visible = advanced && !drivers;
            _exclude.Enabled = false;
            _fallback = HomeAction(Loc.Tr("Открыть Windows Update"), OpenWindowsUpdate);
            _fallback.Visible = drivers;
            _bulk = HomeAction(drivers ? Loc.Tr("Выбрать назначенные") : Loc.Tr("Выбрать все"),
                () => SelectBatch(true));
            _clear = HomeAction(Loc.Tr("Снять все"), () => SelectBatch(false));
            _bulk.Enabled = _clear.Enabled = false;
            layout.Controls.Add(MakeButtonRow(_bulk, _clear, _exclude, _install, _stop, _fallback), 0, 4);
            Controls.Add(layout);

            _checklist.ItemCheck += (_, e) =>
            {
                // Excluded rows can be selected for "Include", but never look queued.
                if (_running || OfferAt(e.Index) is not { } offer || Excluded(offer))
                    e.NewValue = e.CurrentValue;
            };
            _checklist.ChecksChanged += (_, _) => RefreshSelection();
            _checklist.SelectedIndexChanged += (_, _) => UpdateExclusionButton();
            Shown += async (_, _) => await SearchAsync();
            FormClosing += (_, e) =>
            {
                if (!_running || e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true;
                StopOrClose();
            };
        }

        private async Task SearchAsync()
        {
            _owner.SetUpdateSummary(_drivers, Loc.Tr("Проверка не завершена."));
            SetRunning(true, Loc.Tr("Проверяем наличие обновлений…"));
            SetDialogProgress(null, _drivers
                ? Loc.Tr("Опрашиваем Windows Update…")
                : Loc.Tr("Опрашиваем каталог WinGet…"));
            using var cancellation = new CancellationTokenSource();
            _searchCancellation = cancellation;
            var completed = false;
            try
            {
                if (_drivers)
                {
                    if (_owner._driverUpdateSearch is not { IsCompleted: false })
                        _owner._driverUpdateSearch = Task.Run(() => DriverUpdates.Scan());
                    var found = await _owner._driverUpdateSearch.WaitAsync(TimeSpan.FromMinutes(3), cancellation.Token);
                    _scopeNote = Loc.Tr("Windows Update • Необязательные драйверы отмечаются по одному.");
                    if (found.Skipped > 0)
                        _scopeNote += " " + Loc.Tr($"Вне списка: {found.Skipped} (прошивки или непроверенные записи).");
                    _offers = found.Offers.Select(x => new Offer(UpdateFlow.SingleLine(x.Title),
                        string.Join(" · ", new[] { x.DeviceModel, x.Manufacturer, x.DeviceClass, x.Date.ToString("d", Loc.Culture) }
                            .Where(s => !string.IsNullOrWhiteSpace(s))),
                        x.Recommended, Driver: x)).ToArray();
                }
                else
                {
                    if (_owner._packageUpdateSearch is not { IsCompleted: false })
                        _owner._packageUpdateSearch = Task.Run(PackageUpdates.Search);
                    var found = await _owner._packageUpdateSearch.WaitAsync(TimeSpan.FromMinutes(2), cancellation.Token);
                    _scopeNote = Loc.Tr("WinGet • Только установленные программы.");
                    if (found.UnknownVersions + found.Ambiguous > 0)
                        _scopeNote += " " + Loc.Tr($"Не включены: версия неизвестна — {found.UnknownVersions}, совпадение не подтверждено — {found.Ambiguous}.");
                    _offers = found.Offers.Select(x => new Offer(x.Name, $"{x.InstalledVersion} → {x.Version} · {x.Id} · WinGet",
                        true, Package: x)).ToArray();
                }
                if (IsDisposed) return;
                completed = true;
                HideDialogProgress();
                FillList();
                Program.Trace($"updates: scan source={(_drivers ? "wu" : "winget")} count={_offers.Length}");
                _owner.SetUpdateSummary(_drivers, CheckedUpdatesSummary(_offers.Length, DateTime.Now));
                RefreshSelection();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (!IsDisposed)
                {
                    _status.Text = Loc.Tr("Ожидание результатов остановлено.");
                    SetDialogProgress(0, Loc.Tr("Проверка остановлена"), UiTheme.Warning);
                }
            }
            catch (Exception ex)
            {
                Program.Trace($"updates: scan error source={(_drivers ? "wu" : "winget")} hr=0x{ex.HResult:X8}");
                if (!IsDisposed)
                {
                    _status.Text = ex.HResult == unchecked((int)0x80040154) && !_drivers
                        ? Loc.Tr("Нужен установленный и актуальный Microsoft App Installer.")
                        : Loc.Tr($"Поиск обновлений не завершён. {ex.Message}");
                    SetDialogProgress(0, Loc.Tr("Сбой при проверке обновлений"), UiTheme.Danger);
                }
            }
            finally
            {
                _searchCancellation = null;
                if (!IsDisposed)
                {
                    if (!completed && _progressPanel.Visible && _running && _status.Text == Loc.Tr("Проверяем наличие обновлений…"))
                        HideDialogProgress();
                    SetRunning(false);
                }
            }
        }

        private bool Excluded(Offer x) => x.Package is { } package
            && _owner._settings.ExcludedPackageUpdates.Contains(package.Id, StringComparer.OrdinalIgnoreCase);

        private void FillList()
        {
            _checklist.ClearItems();
            foreach (var offer in _offers)
            {
                var excluded = Excluded(offer);
                var isRuntime = offer.Package is { } pkg && PackageUpdates.IsOwnRuntimePackage(pkg);
                _checklist.AddItem(new WcCheckListItem(offer.Title, Subtitle: offer.Subtitle,
                    RightHint: excluded ? Loc.Tr("Исключено")
                        : isRuntime ? Loc.Tr("Закроет OptiBox")
                        : DriverHint(offer),
                    RightHintColor: isRuntime && !excluded ? UiTheme.Warning : UiTheme.Muted), isChecked: false);
            }
        }

        private static string? DriverHint(Offer offer) => offer.Driver switch
        {
            { Optional: true } => Loc.Tr("Необязательное"),
            { Recommended: true } => Loc.Tr("Назначено Windows"),
            { } => Loc.Tr("Только вручную"),
            null => null,
        };

        private Offer[] Selected() => _offers.Where((x, i) => UpdateFlow.Allowed(_drivers, Excluded(x),
            _checklist.GetItemChecked(i), x.Package is not null, x.Driver is not null)).ToArray();

        private Offer? OfferAt(int index) => (uint)index < (uint)_offers.Length ? _offers[index] : null;

        private void RefreshSelection()
        {
            var state = new UpdateSelection(_drivers, Selected().Length);
            _install.Enabled = !_running && state.CanInstall;
            string note = _offers.Length == 0 ? Loc.Tr("Подходящие обновления не найдены.")
                : Loc.Tr($"показано: {_offers.Length} · отмечено: {state.Count}");
            if (state.OverLimit)
                note += ". " + Loc.Tr($"За один раз выберите не больше {DriverUpdates.MaxSelection} драйверов.");
            _status.Text = _scopeNote + Environment.NewLine + note;
            _clear.Enabled = !_running && state.Count > 0;
            _bulk.Enabled = !_running && _offers.Any(x => !Excluded(x) && x.Suggested);
        }

        private void SelectBatch(bool select)
        {
            if (_running) return;
            _checklist.BeginUpdate();
            try
            {
                for (var i = 0; i < _offers.Length; i++)
                {
                    var offer = _offers[i];
                    bool marked = select && (UpdateFlow.SelectForBatch(Excluded(offer), offer.Suggested)
                        || (offer.Driver is not null && _checklist.GetItemChecked(i)));
                    _checklist.SetItemChecked(i, marked, raiseEvent: false);
                }
            }
            finally { _checklist.EndUpdate(); }
            RefreshSelection();
        }

        private void TogglePackageExclusion()
        {
            var index = _checklist.SelectedIndex;
            if (_running || OfferAt(index) is not { Package: { } package } offer) return;
            var exclude = !Excluded(offer);
            var ids = _owner._settings.ExcludedPackageUpdates;
            _owner._settings.ExcludedPackageUpdates = exclude ? [..ids, package.Id]
                : ids.Where(id => !id.Equals(package.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
            _owner.SaveSettings();
            var selections = Enumerable.Range(0, _offers.Length).Select(_checklist.GetItemChecked).ToArray();
            FillList();
            for (var i = 0; i < selections.Length; i++)
                _checklist.SetItemChecked(i, i != index && selections[i], raiseEvent: false);
            _checklist.SelectedIndex = index;
            RefreshSelection();
            UpdateExclusionButton();
        }

        private void UpdateExclusionButton()
        {
            var offer = OfferAt(_checklist.SelectedIndex);
            _exclude.Enabled = !_running && offer?.Package is not null;
            _exclude.Text = offer is not null && Excluded(offer)
                ? Loc.Tr("Вернуть в обновления") : Loc.Tr("Исключить программу");
        }

        private async Task InstallAsync()
        {
            var selected = Selected();
            if (_running || selected.Length == 0) return;
            if (new UpdateSelection(_drivers, selected.Length).OverLimit)
            {
                RefreshSelection();
                return;
            }
            // Search and selection never imply consent to change installed software.
            var question = _drivers
                ? Loc.Tr($"Установить выбранные обновления драйверов ({selected.Length})? Может потребоваться перезагрузка.")
                : Loc.Tr($"Установить выбранные обновления программ ({selected.Length})?");
            if (!ReviewSelection(selected, question)) return;
            _owner.SetUpdateSummary(_drivers, Loc.Tr("После установки проверьте обновления ещё раз."));
            SetRunning(true, Loc.Tr("Готовим установку…"));
            SetDialogProgress(_drivers ? null : 0, _drivers
                ? Loc.Tr("Ожидание подтверждения и подготовки…")
                : Loc.Tr("Запуск установки: 0% · осталось 100%"));
            UpdateReport report;
            try
            {
                if (_drivers)
                {
                    var drivers = selected.Select(x => x.Driver!).ToArray();
                    var payload = JsonSerializer.Serialize(drivers.Select(x => x.Selection).ToArray());
                    void Progress(string text, int percent)
                    {
                        if (IsDisposed || Disposing) return;
                        if (_cancel && _owner._operationSessionDir is not null && _owner._btnCancelOp.Enabled)
                            _owner.RequestCancelOperation();
                        _status.Text = text;
                        SetDialogProgress(percent < 0 ? null : percent,
                            percent < 0 ? text : Loc.Tr($"{percent}% · осталось {100 - percent}% · {text}"));
                    }
                    _owner.OperationProgressChanged += Progress;
                    try
                    {
                        var result = await _owner.RunHomeBrokerAsync(new BrokerJobRunner.JobRequest(
                            WcCapability.InstallDriverUpdates, payload));
                        report = UpdateFlow.Drivers(drivers, result);
                    }
                    finally { _owner.OperationProgressChanged -= Progress; }
                }
                else
                {
                    long lastUiTick = 0;
                    var ordered = PackageUpdates.SortForUpgrade(selected.Select(x => x.Package!).ToArray());
                    report = await UpdateFlow.ProgramsAsync(ordered,
                        () => _cancel, (package, terms, onProg) => Task.Run(() =>
                            PackageUpdates.InstallAsync(package, () => _cancel, terms, onProg)),
                        package => Task.Run(() => PackageUpdates.ReadAgreements(package)),
                        ConfirmPackageTerms, (percent, position, name, detail) =>
                        {
                            var now = Stopwatch.GetTimestamp();
                            if (percent > 0 && percent < 100 && Stopwatch.GetElapsedTime(lastUiTick, now).TotalMilliseconds < 80)
                                return;
                            lastUiTick = now;
                            if (IsDisposed || Disposing || !IsHandleCreated) return;
                            BeginInvoke(() =>
                            {
                                if (IsDisposed || Disposing || _cancel) return;
                                _status.Text = Loc.Tr($"{position}/{selected.Length} · {name}");
                                SetDialogProgress(percent, Loc.Tr($"{percent}% · осталось {100 - percent}% · {detail}"));
                            });
                        });
                }
            }
            catch (Exception)
            {
                report = new(selected.Select(x => new UpdateLine(x.Title, false,
                    Loc.Tr("Результат не подтверждён. Проверьте обновления заново."))).ToArray(), false, _cancel);
            }
            if (IsDisposed || Disposing) return;
            _offers = [];
            _checklist.ClearItems();
            _exclude.Visible = _bulk.Visible = _clear.Visible = _checklist.Visible = _install.Visible = false;
            _receipt.Text = string.Join(Environment.NewLine, report.Lines.Select((row, index) => $"{index + 1}. {row}"));
            _receipt.Visible = true;
            foreach (var row in report.Lines)
                UpdateHistoryService.Record(_drivers ? "Windows Update" : "WinGet", row.Title, row.Installed, row.Detail);
            var installedCount = report.Lines.Count(x => x.Installed);
            var manualWindowsUpdateOnly = _drivers
                && installedCount < report.Lines.Length
                && AllRequireManualWindowsUpdate(report);
            var endTone = report.Cancelled || manualWindowsUpdateOnly ? UiTheme.Warning
                : installedCount < report.Lines.Length ? UiTheme.Danger : UiTheme.Success;
            var endPct = report.Cancelled
                ? Math.Clamp((int)Math.Round(installedCount * 100.0 / Math.Max(1, report.Lines.Length)), 0, 100)
                : 100;
            SetDialogProgress(endPct, report.Cancelled
                ? Loc.Tr($"Остановлено · {endPct}%")
                : manualWindowsUpdateOnly
                    ? Loc.Tr($"Требуется действие в Windows Update ({report.Lines.Length - installedCount})")
                    : installedCount < report.Lines.Length
                        ? Loc.Tr($"Завершено с ошибками ({installedCount} из {report.Lines.Length})")
                        : Loc.Tr("Готово · 100%"), endTone);
            _status.Text = report.Summary + " " + Loc.Tr("Итог есть в журнале до закрытия OptiBox. Отката обновлений здесь нет.");
            _owner.SetUpdateSummary(_drivers, report.Summary);
            Program.Trace($"updates: done source={(_drivers ? "wu" : "winget")} ok={installedCount} total={report.Lines.Length} cancelled={report.Cancelled} manualWu={manualWindowsUpdateOnly}");
            foreach (var row in report.Lines)
            {
                if (!row.Installed) Program.Trace($"updates: item {row}");
            }
            // Session log only. Never inject an irreversible installer event into the
            // reversible DPAPI journal, and never store installer arguments or URLs.
            _owner.AppendLog(_owner._logJournal, $"{Text} · {report.Summary} " + Loc.Tr("Без отката в OptiBox."));
            foreach (var row in report.Lines) _owner.AppendLog(_owner._logJournal, row.ToString());
            SetRunning(false);
        }

        private bool ReviewSelection(Offer[] selected, string question)
        {
            var note = _drivers
                ? Loc.Tr("Источник: Windows Update. Потребуется подтверждение прав и проверка точки восстановления.")
                : Loc.Tr("Источник: WinGet. Программы могут закрыться. Может потребоваться перезагрузка.");
            if (!_drivers && !Wc.Core.Platform.NativeProcess.IsElevated())
                note += Environment.NewLine + Loc.Tr("OptiBox запущен без прав администратора: часть установщиков запросит UAC, а пакеты вроде WSL или системных MSI могут потребовать запуска от имени администратора.");
            if (!_drivers && selected.Any(x => x.Package is { } pkg && PackageUpdates.IsOwnRuntimePackage(pkg)))
                note += Environment.NewLine + Loc.Tr("Внимание: обновление .NET 10 может закрыть OptiBox (Windows Restart Manager) — оно поставлено в конец очереди.");
            var rows = selected.Select(x => x.Title + " • " + UpdateFlow.SingleLine(x.Subtitle) +
                (x.Package is { } pkg && PackageUpdates.IsOwnRuntimePackage(pkg) ? " • " + Loc.Tr("Закроет OptiBox")
                    : DriverHint(x) is { } hint ? " • " + hint : ""));
            return Review(question, note + Environment.NewLine + Environment.NewLine +
                string.Join(Environment.NewLine, rows), Loc.Tr("Установить выбранные"), Loc.Tr("Назад"));
        }

        private bool ConfirmPackageTerms(PackageOffer package, string[] terms) =>
            Review($"{package.Name} · {package.Version}", string.Join(Environment.NewLine + Environment.NewLine, terms),
                Loc.Tr("Принять и обновить"), Loc.Tr("Пропустить"), Loc.Tr("Условия обновления"));

        private bool Review(string caption, string text, string yes, string no, string? title = null)
        {
            using var dialog = new Form
            {
                Text = title ?? this.Text, ClientSize = new Size(670, 410),
                StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
                MinimizeBox = false, MaximizeBox = false, MinimumSize = new Size(490, 300),
                BackColor = UiTheme.Bg, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            };
            UiTheme.ApplyTitleBar(dialog);
            var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Padding = new Padding(14) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(UiTheme.StyleTitle(new Label
            {
                Text = caption, Dock = DockStyle.Fill, AutoSize = true, MaximumSize = new Size(425, 0), UseMnemonic = false,
            }), 0, 0);
            var content = new TextBox
            {
                Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
                BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Font = UiTheme.Body,
                Text = text,
            };
            UiTheme.ApplyDarkScrollbars(content);
            layout.Controls.Add(content, 0, 1);
            var accept = MakeAction(yes, accent: true);
            accept.DialogResult = DialogResult.OK;
            var skip = MakeAction(no, accent: false);
            skip.DialogResult = DialogResult.Cancel;
            layout.Controls.Add(MakeButtonRow(accept, skip), 0, 2);
            dialog.Controls.Add(layout);
            dialog.CancelButton = skip;
            dialog.ActiveControl = skip;
            return dialog.ShowDialog(this) == DialogResult.OK;
        }

        private void SetRunning(bool running, string? message = null)
        {
            _running = running;
            if (running) _cancel = false;
            if (message is not null) _status.Text = message;
            _stop.Text = running ? Loc.Tr("Остановить") : Loc.Tr("Закрыть");
            _stop.Enabled = true;
            _checklist.Enabled = !running;
            _fallback.Enabled = !running;
            _bulk.Enabled = !running && _offers.Any(x => !Excluded(x) && x.Suggested);
            _clear.Enabled = !running && Selected().Length > 0;
            _install.Enabled = !running && new UpdateSelection(_drivers, Selected().Length).CanInstall;
            UpdateExclusionButton();
        }

        private void StopOrClose()
        {
            if (!_running) { Close(); return; }
            _cancel = true;
            _stop.Enabled = false;
            _searchCancellation?.Cancel();
            if (_owner._operationSessionDir is not null) _owner.RequestCancelOperation();
            _status.Text = Loc.Tr("Остановка после текущего шага…");
            SetDialogProgress(null, Loc.Tr("Остановка после текущего шага…"), UiTheme.Warning);
        }

        private void SetDialogProgress(int? percent, string text, Color? tone = null)
        {
            _progressPanel.Visible = true;
            _progressDetail.Text = text;
            _progressDetail.ForeColor = tone ?? UiTheme.Muted;
            _progressBar.SetProgress(percent, tone);
        }

        private void HideDialogProgress() => _progressPanel.Visible = false;

        private void OpenWindowsUpdate()
        {
            if (_running) return;
            try { Process.Start(new ProcessStartInfo("ms-settings:windowsupdate") { UseShellExecute = true })?.Dispose(); }
            catch (Exception ex) { _status.Text = ex.Message; }
        }
    }
}
