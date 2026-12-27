using Wc.Core.Clean;
using Wc.Core.Platform;

namespace Wc.App;

public sealed partial class MainForm
{
    private const string UserTempRuleId = "clean.system.user-temp";
    private readonly CleanEngine _quickCleaner = new();
    private readonly WcCheckBox _quickBrowserCaches = new();
    private readonly WcCheckBox _quickPermanent = new();
    private readonly Label _quickStatus = new();
    private readonly Label _quickDetails = new();
    private readonly Label _quickNote = new();
    private readonly TableLayoutPanel _quickProgressPanel = new();
    private readonly Label _quickProgressLabel = new();
    private readonly WcProgressBar _quickProgressBar = new();
    private Button _quickCheck = null!, _quickClean = null!, _quickFiles = null!, _quickRescan = null!, _quickCancel = null!;
    private CleanScan? _quickPlan;
    private CancellationTokenSource? _quickOperation;

    private Control BuildQuickCleanupCard()
    {
        var card = new WcSurfaceCard
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Ink,
            BorderColor = UiTheme.SubtleBorder,
            FoldedCorner = false,
            Padding = new Padding(28, 26, 172, 24),
            Margin = new Padding(0, 0, 0, 12),
        };
        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Ink,
            ColumnCount = 1,
            Margin = Padding.Empty,
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _quickStatus.Font = UiTheme.Display;
        _quickStatus.ForeColor = UiTheme.InkText;
        _quickDetails.Font = UiTheme.Body;
        _quickDetails.ForeColor = UiTheme.InkText;
        _quickNote.Font = UiTheme.Body;
        _quickNote.ForeColor = UiTheme.InkMuted;
        foreach (var label in new[] { _quickStatus, _quickDetails, _quickNote })
        {
            label.AutoSize = true;
            label.UseMnemonic = false;
            label.Margin = new Padding(0, 0, 0, 7);
            content.Controls.Add(label);
        }

        _quickBrowserCaches.Text = Loc.Tr("Добавить кэш закрытых браузеров");
        _quickBrowserCaches.ForeColor = UiTheme.InkText;
        _quickBrowserCaches.Margin = new Padding(0, 3, 0, 4);
        _quickBrowserCaches.AutoSize = true;
        _quickBrowserCaches.CheckedChanged += (_, _) =>
        {
            if (!_syncingBrowserCaches && _homeBrowserCaches is not null)
            {
                _syncingBrowserCaches = true;
                try { _homeBrowserCaches.Checked = _quickBrowserCaches.Checked; }
                finally { _syncingBrowserCaches = false; }
            }
            if (!_syncingBrowserCaches) ResetQuickPlan();
        };
        content.Controls.Add(_quickBrowserCaches);

        _quickPermanent.Text = Loc.Tr("Удалить навсегда (мимо корзины)");
        _quickPermanent.ForeColor = UiTheme.InkText;
        _quickPermanent.Margin = new Padding(0, 0, 0, 9);
        _quickPermanent.AutoSize = true;
        _quickPermanent.Checked = _settings.PermanentDeleteByDefault;
        _quickPermanent.Visible = false;
        _quickPermanent.CheckedChanged += (_, _) =>
        {
            if (!_syncingPermanentDefault)
            {
                _syncingPermanentDefault = true;
                try
                {
                    _settings.PermanentDeleteByDefault = _quickPermanent.Checked;
                    _chkPermanent.Checked = _quickPermanent.Checked;
                    _chkPermanentDefault.Checked = _quickPermanent.Checked;
                    SaveSettings();
                }
                finally { _syncingPermanentDefault = false; }
            }
            UpdateQuickModeUi();
        };
        content.Controls.Add(_quickPermanent);

        _quickProgressLabel.Font = UiTheme.Small;
        _quickProgressLabel.ForeColor = UiTheme.InkMuted;
        _quickProgressLabel.AutoSize = true;
        _quickProgressLabel.UseMnemonic = false;
        _quickProgressLabel.Dock = DockStyle.Top;
        _quickProgressLabel.Margin = new Padding(0, 0, 0, 4);

        _quickProgressBar.Dock = DockStyle.Fill;
        _quickProgressBar.Height = 12;
        _quickProgressBar.MinimumSize = new Size(0, 12);
        _quickProgressBar.TrackColor = UiTheme.InkTrack;
        _quickProgressBar.BorderColor = UiTheme.InkTrack;
        _quickProgressBar.FillColor = UiTheme.Mint;
        _quickProgressBar.Margin = new Padding(0, 2, 0, 0);

        _quickProgressPanel.BackColor = UiTheme.Ink;
        _quickProgressPanel.Dock = DockStyle.Top;
        _quickProgressPanel.ColumnCount = 1;
        _quickProgressPanel.RowCount = 2;
        _quickProgressPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _quickProgressPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _quickProgressPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
        _quickProgressPanel.AutoSize = true;
        _quickProgressPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _quickProgressPanel.Margin = new Padding(0, 2, 0, 10);
        _quickProgressPanel.Visible = false;
        _quickProgressPanel.Controls.Add(_quickProgressLabel, 0, 0);
        _quickProgressPanel.Controls.Add(_quickProgressBar, 0, 1);
        content.Controls.Add(_quickProgressPanel);

        _quickCheck = MakeAction(Loc.Tr("Проверить файлы"), accent: true, WcIconKind.Search);
        _quickCheck.MinimumSize = new Size(190, 44);
        _quickCheck.Click += async (_, _) => await RunQuickCleanupAsync(clean: false);
        _quickClean = MakeAction(Loc.Tr("Переместить в корзину"), accent: true, WcIconKind.Clean);
        _quickClean.MinimumSize = new Size(190, 44);
        _quickClean.Click += async (_, _) =>
        {
            if (_busy || _quickPlan is not { Items.Count: > 0 } plan) return;
            if (!ConfirmHomeAction(ConfirmQuickText(plan.Items.Count, plan.TotalBytes, _quickBrowserCaches.Checked, _quickPermanent.Checked))) return;
            if (!ReferenceEquals(plan, _quickPlan)) return;
            await RunQuickCleanupAsync(clean: true);
        };
        _quickFiles = MakeAction(Loc.Tr("Посмотреть файлы"), accent: false, WcIconKind.Journal);
        _quickFiles.Click += (_, _) =>
        {
            if (_quickPlan is not { } plan) return;
            using var dialog = new CleanPreviewDialog(plan);
            dialog.ShowDialog(this);
        };
        _quickRescan = MakeAction(Loc.Tr("Проверить снова"), accent: false);
        _quickRescan.Click += async (_, _) => await RunQuickCleanupAsync(clean: false);
        _quickCancel = MakeAction(Loc.Tr("Остановить"), accent: false);
        _quickCancel.Click += (_, _) => CancelQuickCleanup();
        var actions = MakeButtonRow(_quickCheck, _quickClean, _quickFiles, _quickRescan, _quickCancel);
        actions.BackColor = UiTheme.Ink;
        content.Controls.Add(actions);

        // Avoid reserving 172 logical pixels for decoration on a narrow display.
        void FitIllustration()
        {
            var roomy = ShowQuickIllustration(card.ClientSize.Width, card.DeviceDpi);
            var pad = card.Padding;
            var right = card.LogicalToDeviceUnits(roomy ? 172 : 22);
            if (pad.Right != right) card.Padding = new Padding(pad.Left, pad.Top, right, pad.Bottom);
        }
        card.ClientSizeChanged += (_, _) => FitIllustration();
        card.DpiChangedAfterParent += (_, _) => FitIllustration();
        card.Paint += (_, e) =>
        {
            if (!ShowQuickIllustration(card.ClientSize.Width, card.DeviceDpi)) return;
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var size = Math.Min(card.ClientSize.Height - card.Padding.Vertical, card.LogicalToDeviceUnits(118));
            if (size < 4) return;
            var rightInset = card.LogicalToDeviceUnits(28);
            var centerX = card.ClientSize.Width - (card.Padding.Right + rightInset) / 2;
            var disc = new Rectangle(centerX - size / 2, (card.ClientSize.Height - size) / 2, size, size);
            UiTheme.FillRoundedRect(g, disc, size / 2, UiTheme.InkHover, UiTheme.InkTrack);
            var inset = size / 5;
            WcIcons.Draw(g, WcIconKind.Clean, Rectangle.Inflate(disc, -inset, -inset), UiTheme.Accent);
        };
        card.Controls.Add(content);
        content.ClientSizeChanged += (_, _) =>
        {
            var width = Math.Max(120, content.ClientSize.Width);
            actions.MaximumSize = new Size(width, 0);
            _quickProgressLabel.MaximumSize = new Size(width, 0);
            foreach (var label in new[] { _quickStatus, _quickDetails, _quickNote })
                label.MaximumSize = new Size(width, 0);
        };
        ResetQuickPlan();
        return card;
    }

    internal static bool ShowQuickIllustration(int width, int dpi) =>
        width * 96L >= 780L * (dpi > 0 ? dpi : 96);

    internal static CleanRule[] SelectQuickCleanupRules(IEnumerable<CleanRule> allRules, bool includeBrowsers) =>
        allRules.Where(r => !r.RequiresAdmin && r.Risk == "low"
            && (r.Id == UserTempRuleId || (includeBrowsers && r.Id.StartsWith("clean.browser.", StringComparison.Ordinal))))
            .ToArray();

    internal static string ConfirmQuickText(int count, long bytes, bool includeBrowsers, bool permanent = false) =>
        (permanent
            ? Loc.Tr($"Удалить навсегда мимо корзины весь план: {count:N0} файлов ({ByteSize.Format(bytes)})?")
            : Loc.Tr($"Переместить в корзину весь план: {count:N0} файлов ({ByteSize.Format(bytes)})?"))
        + Environment.NewLine + (includeBrowsers
            ? Loc.Tr("Проверены временные файлы и кэш закрытых браузеров.")
            : Loc.Tr("Проверены только временные файлы вашего профиля."))
        + Environment.NewLine + (permanent
            ? Loc.Tr("Файлы будут удалены безвозвратно без помещения в корзину.")
            : Loc.Tr("Файлы в корзине занимают место до её очистки."));

    private void UpdateQuickModeUi()
    {
        if (_quickClean is null) return;
        var permanent = _quickPermanent.Checked;
        _quickClean.Text = permanent ? Loc.Tr("Удалить навсегда") : Loc.Tr("Переместить в корзину");
        if (_quickOperation is null && _quickPlan is { Items.Count: > 0 })
            _quickNote.Text = permanent
                ? Loc.Tr("Выбрано удаление мимо корзины. Восстановить удалённые файлы будет нельзя.")
                : Loc.Tr("Файлы перемещаются только в корзину. Неподтверждённые перемещения не засчитываются.");
    }

    private void SetQuickProgress(int? percent, string text, Color? tone = null)
    {
        _quickProgressPanel.Visible = true;
        _quickProgressLabel.Text = text;
        _quickProgressLabel.ForeColor = tone ?? UiTheme.InkMuted;
        _quickProgressBar.SetProgress(percent, tone ?? UiTheme.Mint);
    }

    private void ResetQuickPlan()
    {
        _quickPlan = null;
        if (_quickOperation is not null) return;
        _quickProgressPanel.Visible = false;
        UpdateQuickModeUi();
        ShowQuickStatus(
            Loc.Tr("Готово к проверке"),
            _quickBrowserCaches.Checked
                ? Loc.Tr("Проверим временные файлы старше суток и кэш закрытых браузеров.")
                : Loc.Tr("Проверим временные файлы вашего профиля старше суток."),
            Loc.Tr("Проверка только ищет файлы. Решение об очистке вы примете после просмотра результата."));
        UpdateQuickActions(running: false);
    }

    private void ShowQuickStatus(string title, string details, string note = "")
    {
        _quickStatus.Text = title;
        _quickDetails.Text = details;
        _quickNote.Text = note;
        _quickNote.Visible = note.Length > 0;
    }

    private void UpdateQuickActions(bool running)
    {
        var hasFiles = _quickPlan is { Items.Count: > 0 };
        _quickBrowserCaches.Visible = !running;
        _quickBrowserCaches.Enabled = !running;
        _quickPermanent.Visible = !running && hasFiles;
        _quickPermanent.Enabled = !running;
        _quickCheck.Visible = !running && !hasFiles;
        _quickClean.Visible = !running && hasFiles;
        _quickFiles.Visible = !running && hasFiles;
        _quickRescan.Visible = !running && hasFiles;
        _quickCancel.Enabled = running;
        _quickCancel.Visible = running;
        UpdateQuickModeUi();
    }

    private async Task RunQuickCleanupAsync(bool clean)
    {
        if (_busy)
        {
            _quickNote.Text = Loc.Tr("Дождитесь завершения текущей операции.");
            _quickNote.Visible = true;
            return;
        }

        var plan = _quickPlan;
        if (clean && plan is not { Items.Count: > 0 }) return;
        var includeBrowsers = _quickBrowserCaches.Checked;
        var rules = SelectQuickCleanupRules(_cleanRules, includeBrowsers);
        var exclusions = _settings.Exclusions;
        var permanent = _quickPermanent.Checked;
        var mode = permanent ? DeleteMode.Permanent : DeleteMode.Recycle;
        var owner = Handle;
        _quickPlan = null;
        using var operation = new CancellationTokenSource();
        _quickOperation = operation;
        _busy = true;
        Program.Trace($"quick-clean: start {(clean ? "clean" : "scan")} mode={mode} browsers={includeBrowsers} rules={rules.Length}");
        UpdateQuickActions(running: true);
        _quickCancel.Focus();
        ShowQuickStatus(clean ? Loc.Tr("Очищаем временные файлы") : Loc.Tr("Ищем временные файлы"),
            Loc.Tr("Можно дождаться результата или остановить операцию."));
        SetQuickProgress(clean ? 0 : null, clean
            ? Loc.Tr("Подготовка: 0% · осталось 100%")
            : Loc.Tr("Сканируем папки…"));

        void PostProgress(int? percent, string text)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || !ReferenceEquals(_quickOperation, operation) || operation.IsCancellationRequested) return;
                    SetQuickProgress(percent, text);
                });
            }
            catch { /* form closing */ }
        }

        try
        {
            long lastUiTick = 0;
            if (clean)
            {
                var receipt = await Task.Run(() => _quickCleaner.Clean(plan!, rules, plan!.Items.Select(i => i.Id),
                    mode, exclusions,
                    progress: (done, total) =>
                    {
                        var now = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (done < total && System.Diagnostics.Stopwatch.GetElapsedTime(lastUiTick, now).TotalMilliseconds < 80)
                            return;
                        lastUiTick = now;
                        var pct = total > 0 ? Math.Clamp((int)Math.Round(done * 100.0 / total), 0, 100) : 0;
                        PostProgress(pct, Loc.Tr($"Выполнено: {pct}% · осталось {100 - pct}%"));
                    },
                    cancelled: () => operation.IsCancellationRequested,
                    recycleWarningOwner: owner));
                if (!IsDisposed) ShowQuickReceipt(receipt, operation.IsCancellationRequested, permanent);
            }
            else
            {
                var scan = await Task.Run(() => _quickCleaner.Analyze(rules, exclusions,
                    progress: (done, total) =>
                    {
                        var pct = total > 1 ? Math.Clamp((int)Math.Round(done * 100.0 / total), 0, 100) : -1;
                        PostProgress(pct < 0 ? null : pct,
                            pct < 0
                                ? Loc.Tr("Завершение проверки…")
                                : Loc.Tr($"Проверено правил: {done} из {total} ({pct}% · осталось {100 - pct}%)"));
                    },
                    cancelled: () => operation.IsCancellationRequested,
                    itemProgress: (foundCount, foundBytes) =>
                    {
                        var now = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(lastUiTick, now).TotalMilliseconds < 80)
                            return;
                        lastUiTick = now;
                        PostProgress(rules.Length <= 1 ? null : (int?)null,
                            Loc.Tr($"Поиск: найдено {foundCount:N0} файлов ({ByteSize.Format(foundBytes)})…"));
                    }));
                if (!IsDisposed)
                {
                    if (!ReferenceEquals(exclusions, _settings.Exclusions))
                    {
                        _quickProgressPanel.Visible = false;
                        ShowQuickStatus(Loc.Tr("Список исключений изменился"), Loc.Tr("Запустите проверку ещё раз."));
                    }
                    else
                        ShowQuickScan(scan);
                }
            }
        }
        catch (Exception ex)
        {
            Program.Trace(ex.ToString());
            if (!IsDisposed)
            {
                SetQuickProgress(0, Loc.Tr("Ошибка операции"), UiTheme.Danger);
                ShowQuickStatus(Loc.Tr("Операция прервалась"), Loc.Tr("Запустите проверку ещё раз, чтобы увидеть, какие файлы остались."));
            }
        }
        finally
        {
            _quickOperation = null;
            _busy = false;
            if (!IsDisposed)
            {
                var returnFocus = _quickCancel.Focused;
                UpdateQuickActions(running: false);
                if (returnFocus) (_quickPlan is { Items.Count: > 0 } ? _quickFiles : _quickCheck).Focus();
            }
        }
    }

    private void CancelQuickCleanup()
    {
        if (_quickOperation is null) return;
        _quickOperation.Cancel();
        _quickCancel.Enabled = false;
        _quickDetails.Text = Loc.Tr("Останавливаемся. Это может занять несколько секунд.");
        SetQuickProgress(null, Loc.Tr("Остановка операции…"), UiTheme.Warning);
    }

    private void ShowQuickScan(CleanScan scan)
    {
        if (scan.Cancelled)
        {
            SetQuickProgress(0, Loc.Tr("Проверка остановлена"), UiTheme.Warning);
            ShowQuickStatus(Loc.Tr("Проверка остановлена"), Loc.Tr("Можно запустить её ещё раз."));
            return;
        }

        _quickPlan = scan.Items.Count > 0 ? scan : null;
        Program.Trace($"quick-clean: scan done items={scan.Items.Count} bytes={scan.TotalBytes} skippedRules={scan.SkippedRules.Count} truncated={scan.Truncated} cancelled={scan.Cancelled}");
        var notes = new List<string>();
        if (scan.SkippedRules.Count > 0)
            notes.Add(Loc.Tr("Открытые браузеры пропущены. Закройте их и повторите проверку, если хотите очистить их кэш."));
        if (scan.RejectedPaths.Count > 0)
            notes.Add(Loc.Tr("Некоторые папки пропущены из соображений безопасности."));
        if (scan.Truncated)
            notes.Add(Loc.Tr("Достигнут предел проверки. После очистки можно запустить её ещё раз."));

        if (_quickPlan is null)
        {
            SetQuickProgress(100, Loc.Tr("Проверка завершена · 100%"), UiTheme.Mint);
            ShowQuickStatus(Loc.Tr("Файлов для очистки не найдено"),
                Loc.Tr("Проверка завершена."), string.Join(" ", notes));
            return;
        }

        _quickProgressPanel.Visible = false;
        notes.Insert(0, _quickPermanent.Checked
            ? Loc.Tr("Выбрано удаление мимо корзины. Восстановить удалённые файлы будет нельзя.")
            : Loc.Tr("Файлы перемещаются только в корзину. Неподтверждённые перемещения не засчитываются."));
        ShowQuickStatus(Loc.Tr($"Найдено {ByteSize.Format(scan.TotalBytes)}"),
            Loc.Tr($"Файлов к очистке: {scan.Items.Count:N0}. Занятые и изменившиеся файлы будут пропущены."),
            string.Join(" ", notes));
    }

    private void ShowQuickReceipt(CleanReceipt receipt, bool cancelled, bool permanent)
    {
        cancelled |= receipt.Items.Any(i => i.Outcome == CleanOutcome.SkippedCancelled);
        var removed = receipt.Items.Count(i => i.Outcome == (permanent ? CleanOutcome.DeletedPermanent : CleanOutcome.DeletedRecycled));
        var failed = receipt.Items.Count(i => i.Outcome == CleanOutcome.Failed);
        var skipped = receipt.Items.Count - removed - failed;
        var title = cancelled ? Loc.Tr("Очистка остановлена")
            : failed > 0 || skipped > 0 ? Loc.Tr("Очистка завершена с пропусками")
            : Loc.Tr("Очистка завершена");
        var total = Math.Max(1, receipt.Items.Count);
        var donePct = cancelled ? Math.Clamp((int)Math.Round((removed + failed) * 100.0 / total), 0, 100) : 100;
        var tone = failed > 0 ? UiTheme.Danger : cancelled || skipped > 0 ? UiTheme.Warning : UiTheme.Mint;
        var barLabel = cancelled ? Loc.Tr($"Остановлено · {donePct}%")
            : failed > 0 ? Loc.Tr($"Завершено с ошибками: {failed:N0}")
            : Loc.Tr("Завершено · 100%");
        SetQuickProgress(donePct, barLabel, tone);

        var summary = permanent
            ? Loc.Tr($"Удалено навсегда: {removed:N0} ({ByteSize.Format(receipt.FreedBytes)}). Пропущено: {skipped:N0}. Ошибок: {failed:N0}.")
            : Loc.Tr($"Перемещено в корзину: {removed:N0} ({ByteSize.Format(receipt.RecycledBytes)}). Пропущено: {skipped:N0}. Ошибок: {failed:N0}.");
        Program.Trace($"quick-clean: clean done mode={(permanent ? "Permanent" : "Recycle")} removed={removed} skipped={skipped} failed={failed} bytes={(permanent ? receipt.FreedBytes : receipt.RecycledBytes)} cancelled={cancelled}");
        var note = removed > 0
            ? (permanent
                ? Loc.Tr("Удалённые файлы не помещались в корзину.")
                : Loc.Tr("Файлы в корзине занимают место до её очистки."))
            : "";
        if (receipt.ObservedFreeSpaceDeltaBytes is { } delta && delta != 0)
        {
            var sign = delta > 0 ? "+" : "-";
            var deltaText = Loc.Tr($"Наблюдаемое изменение свободного места на диске: {sign}{ByteSize.Format(delta > 0 ? delta : (delta == long.MinValue ? long.MaxValue : -delta))}.");
            note = note.Length > 0 ? $"{note} {deltaText}" : deltaText;
        }
        ShowQuickStatus(title, summary, note);
        if (!cancelled && removed > 0 && failed == 0)
            NoteMaintenanceDone(Loc.Tr("обычная очистка"));
    }
}
