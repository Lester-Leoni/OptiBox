using System.Diagnostics;
using System.Text.Json;
using Wc.Core;
using Wc.Core.Clean;
using Wc.Core.Customize;
using Wc.Core.Elevation;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

public sealed partial class MainForm
{
    private readonly TextBox _logSystem = UiTheme.StyleLog(new TextBox { AccessibleName = Loc.Tr("Журнал Центра Windows") });
    private readonly Label _sysWuStatus = new(), _sysDiskStatus = new(), _sysDriverStatus = new(),
        _sysRepairStatus = new(), _sysPowerStatus = new(), _sysAutomationStatus = new();
    private WcComboBox _sysPowerPlans = null!, _sysOemLinks = null!, _sysInterval = null!,
        _sysServiceBox = null!, _sysServiceStartup = null!;
    private WcCheckBox _sysBackgroundChecks = null!;
    private readonly CheckedListBox _sysWuOffers = new() { Height = 90, CheckOnClick = true, BackColor = UiTheme.Panel, ForeColor = UiTheme.Text, BorderStyle = BorderStyle.FixedSingle, AccessibleName = Loc.Tr("Доступные обновления Windows") };
    private WcCheckBox _sysWuWriteEnabled = null!;
    private WindowsUpdateOffer[] _sysWuOfferRows = [];
    private WcCheckBox _sysScheduledEnabled = null!;
    private WcComboBox _sysScheduledHour = null!, _sysScheduledPreset = null!, _sysScheduledDays = null!;
    private WcCheckBox _sysNotifyLowDisk = null!, _sysNotifyUpdates = null!;
    private System.Windows.Forms.Timer? _backgroundTimer;
    private readonly SemaphoreSlim _backgroundCheckGate = new(1, 1);
    private int _powerPlansLoadSeq;

    private static Label SysLabel() => UiTheme.StyleMuted(new Label
    {
        AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 4),
    }, 0, 0);

    private static Button SysButton(string text, bool accent = false, WcIconKind icon = WcIconKind.None) =>
        MakeAction(text, accent, icon);

    private void SysLog(string text) => OnUi(() => AppendLog(_logSystem, text));

    private async Task RunToolAsync(Button button, Func<Task> action)
    {
        if (!button.Enabled || button.IsDisposed) return;
        button.Enabled = false;
        try { await RunSysUi(action); }
        finally { if (!button.IsDisposed) button.Enabled = true; }
    }

    private async Task RunSysUi(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            SysLog(Loc.Tr("[ОШИБКА] ") + ex.Message);
        }
    }

    private static void OpenSysUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); }
        catch { /* shell may be unavailable */ }
    }

    private Panel BuildSystemCenterPage()
    {
        var (tlp, page) = MakePage(Loc.Tr("ЦЕНТР WINDOWS"),
            Loc.Tr("Обновления Windows, диск и очистка, драйверы, ремонт ОС, питание, службы и автоматизация — в одном месте. Опасные операции требуют подтверждения; чтение состояния безопасно."));
        tlp.RowStyles[3].Height = 120;
        _logSystem.Multiline = true;
        _logSystem.ReadOnly = true;
        _logSystem.ScrollBars = ScrollBars.Vertical;

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = UiTheme.Bg };
        UiTheme.ApplyDarkScrollbars(scroll);
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg, Padding = new Padding(0, 4, 0, 8),
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stack.Controls.Add(BuildWindowsUpdateCard());
        stack.Controls.Add(BuildDiskCard());
        stack.Controls.Add(BuildStorageHealthCard());
        stack.Controls.Add(BuildFocusSessionCard());
        stack.Controls.Add(BuildInstallSnapshotCard());
        stack.Controls.Add(BuildProcessesCard());
        stack.Controls.Add(BuildCleanupExtrasCard());
        stack.Controls.Add(BuildDriversCard());
        stack.Controls.Add(BuildRepairCard());
        stack.Controls.Add(BuildPowerCard());
        stack.Controls.Add(BuildManageCard());
        stack.Controls.Add(BuildSystemExtrasCard());
        stack.Controls.Add(BuildFeaturePackCard());
        stack.Controls.Add(BuildAutomationCard());
        scroll.Controls.Add(stack);
        AddToTlp(tlp, scroll, 1);
        AddToTlp(tlp, _logSystem, 3);
        return page;
    }

    private Control BuildWindowsUpdateCard()
    {
        var card = MakeToolCard(Loc.Tr("Обновления Windows"),
            Loc.Tr("Статус, последние проверки/установки, ожидающие обновления и история. Пауза и активные часы настраиваются в параметрах Windows Update."));
        var body = (TableLayoutPanel)card.Controls[0];
        _sysWuStatus.Text = Loc.Tr("Нажмите «Проверить состояние», чтобы прочитать статус Windows Update.");
        body.Controls.Add(_sysWuStatus);
        var btnCheck = SysButton(Loc.Tr("Проверить состояние"), true, WcIconKind.Refresh);
        var btnOpen = SysButton(Loc.Tr("Открыть Центр обновлений"), false, WcIconKind.Search);
        var btnHistory = SysButton(Loc.Tr("История обновлений"), false, WcIconKind.Journal);
        btnCheck.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysWuStatus.Text = Loc.Tr("Опрашиваем Windows Update…"));
            var snap = await Task.Run(WindowsUpdateService.Read);
            OnUi(() =>
            {
                var pending = snap.PendingCount < 0 ? Loc.Tr("н/д") : snap.PendingCount.ToString();
                _sysWuStatus.Text = Loc.Tr($"Ожидают установки: {pending}. Последняя проверка: {ValueOrDash(snap.LastDetect)}. Последняя установка: {ValueOrDash(snap.LastInstall)}. Активные часы: {ValueOrDash(snap.ActiveHours)}. Пауза до: {ValueOrDash(snap.PauseUntil)}.");
                foreach (var t in snap.PendingTitles) SysLog("   • " + t);
                if (!string.IsNullOrWhiteSpace(snap.Error)) SysLog(Loc.Tr("[ОШИБКА] ") + snap.Error);
                foreach (var h in snap.History) SysLog("   " + h);
            });
        });
        btnOpen.Click += (_, _) => OpenSysUri("ms-settings:windowsupdate");
        btnHistory.Click += (_, _) =>
        {
            var entries = UpdateHistoryService.Read(30);
            if (entries.Count == 0) SysLog(Loc.Tr("Локальная история обновлений пуста."));
            foreach (var e in entries)
                SysLog($"   {e.Utc.ToLocalTime():yyyy-MM-dd HH:mm} · {e.Source} · {e.Title} · {(e.Installed ? Loc.Tr("установлено") : Loc.Tr("не подтверждено"))} · {e.Detail}");
        };
        body.Controls.Add(MakeButtonRow(btnCheck, btnOpen, btnHistory));

        // W3: write side (explicit selection, restore-point gated, EULA never auto-accepted)
        body.Controls.Add(_sysWuOffers);
        _sysWuWriteEnabled = new WcCheckBox
        {
            Text = Loc.Tr("Разрешить установку обновлений Windows (необратимо; создаётся точка восстановления)"),
            AutoSize = true,
            Checked = _settings.FeatureFlags.EnableWindowsUpdateWrites,
        };
        _sysWuWriteEnabled.CheckedChanged += (_, _) =>
        {
            _settings.FeatureFlags.EnableWindowsUpdateWrites = _sysWuWriteEnabled.Checked;
            SaveSettings();
        };
        body.Controls.Add(_sysWuWriteEnabled);
        var btnOffers = SysButton(Loc.Tr("Показать доступные"), false, WcIconKind.Refresh);
        var btnInstall = SysButton(Loc.Tr("Установить выбранные…"), false, WcIconKind.Check);
        var btnHours = SysButton(Loc.Tr("Активные часы…"), false, WcIconKind.Journal);
        var btnPause = SysButton(Loc.Tr("Пауза обновлений…"), false, WcIconKind.Warning);
        var btnWuRepair = SysButton(Loc.Tr("Починить компоненты (DISM+SFC)"), false, WcIconKind.Maintenance);
        btnOffers.Click += async (_, _) => await RunToolAsync(btnOffers, async () =>
        {
            OnUi(() => _sysWuStatus.Text = Loc.Tr("Опрашиваем список доступных обновлений…"));
            var search = await Task.Run(() => WindowsUpdateCenterService.SearchDetailed(false));
            OnUi(() =>
            {
                _sysWuOfferRows = search.Offers.ToArray();
                _sysWuOffers.Items.Clear();
                foreach (var o in _sysWuOfferRows)
                    _sysWuOffers.Items.Add($"{o.Title} · {o.Kb} · {ByteSize.Format(o.MaxDownloadSizeBytes)}{(o.Downloaded ? " · " + Loc.Tr("загружено") : "")}");
                _sysWuStatus.Text = search.Incomplete
                    ? Loc.Tr($"Список обновлений неполный. Получено: {_sysWuOfferRows.Length}.") + " " +
                        (search.Error ?? Loc.Tr($"Всего: {search.Total}."))
                    : _sysWuOfferRows.Length == 0
                    ? Loc.Tr("Доступных обновлений не найдено.")
                    : Loc.Tr($"Доступно обновлений: {_sysWuOfferRows.Length}. Отметьте нужные и нажмите «Установить выбранные».");
            });
        });
        btnInstall.Click += (_, _) =>
        {
            if (!_settings.FeatureFlags.EnableWindowsUpdateWrites)
            {
                SysLog(Loc.Tr("Сначала включите «Разрешить установку обновлений Windows»."));
                return;
            }
            var selected = new List<BrokerJobs.UpdateSelectionDto>();
            for (var i = 0; i < _sysWuOfferRows.Length && i < _sysWuOffers.Items.Count; i++)
            {
                if (_sysWuOffers.GetItemChecked(i))
                    selected.Add(new BrokerJobs.UpdateSelectionDto(_sysWuOfferRows[i].UpdateId, _sysWuOfferRows[i].RevisionNumber));
            }
            if (selected.Count == 0) { SysLog(Loc.Tr("Отметьте хотя бы одно обновление.")); return; }
            var titles = _sysWuOfferRows.Where((_, i) => i < _sysWuOffers.Items.Count && _sysWuOffers.GetItemChecked(i)).Select(o => "• " + o.Title).ToArray();
            ConfirmThenRun(Loc.Tr($"Установить выбранные обновления Windows ({selected.Count})?\n{string.Join(Environment.NewLine, titles)}\n\nБудет создана точка восстановления; лицензии не принимаются автоматически; перезагрузка не выполняется."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.InstallWindowsUpdates,
                    JsonSerializer.Serialize(new BrokerJobs.InstallWindowsUpdatesPayload(selected.ToArray()))));
                var dto = BrokerResponse.Parse<WindowsUpdateInstallResult>(res.ResultJson);
                if (dto is null) { SysLog(res.Error ?? Loc.Tr("Установка обновлений не выполнена.")); return; }
                OnUi(() => { _sysWuStatus.Text = dto.Detail; SysLog(dto.Detail); });
                foreach (var line in dto.PerUpdate) SysLog("   " + line);
                foreach (var line in dto.PerUpdate)
                {
                    var installed = line.StartsWith(Loc.Tr("установлено:"), StringComparison.Ordinal);
                    UpdateHistoryService.Record("Windows Update", line, installed, dto.Detail);
                }
            });
        };
        btnHours.Click += (_, _) =>
        {
            var text = OnUi(() => PromptText(Loc.Tr("Активные часы Windows Update"),
                Loc.Tr("Укажите диапазон в часах, например 9-18 (начало и конец, 0–23; часы должны различаться).")));
            if (string.IsNullOrWhiteSpace(text)) return;
            var parts = text.Split(['-', '–', '—', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], out var start) || !int.TryParse(parts[1], out var end)
                || start is < 0 or > 23 || end is < 0 or > 23 || start == end)
            {
                SysLog(Loc.Tr("Активные часы: укажите два разных часа в диапазоне 0–23, например 9-18."));
                return;
            }
            ConfirmThenRun(Loc.Tr($"Задать активные часы Windows Update: {start:D2}:00–{end:D2}:00? Потребуется UAC; изменение обратимо через журнал."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ConfigureWindowsUpdate,
                    JsonSerializer.Serialize(new BrokerJobs.ConfigureWindowsUpdatePayload("ActiveHours", start, end))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                OnUi(() => { _sysWuStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Активные часы не изменены."); SysLog(_sysWuStatus.Text); });
            });
        };
        btnPause.Click += (_, _) =>
        {
            var text = OnUi(() => PromptText(Loc.Tr("Пауза обновлений Windows"),
                Loc.Tr("На сколько дней приостановить обновления? Допустимо 0–35 (0 — снять паузу).")));
            if (!int.TryParse(text, out var days) || days is < 0 or > 35)
            {
                SysLog(Loc.Tr("Пауза обновлений: введите число дней от 0 до 35."));
                return;
            }
            ConfirmThenRun(Loc.Tr($"{(days == 0 ? Loc.Tr("Снять паузу обновлений") : Loc.Tr($"Приостановить обновления на {days} дн."))}? Потребуется UAC; изменение обратимо через журнал."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ConfigureWindowsUpdate,
                    JsonSerializer.Serialize(new BrokerJobs.ConfigureWindowsUpdatePayload("Pause", Days: days))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                OnUi(() => { _sysWuStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Пауза обновлений не изменена."); SysLog(_sysWuStatus.Text); });
            });
        };
        btnWuRepair.Click += (_, _) => ConfirmThenRun(Loc.Tr("Запустить DISM RestoreHealth и SFC /scannow? Может занять до 20 минут; потребуется UAC."), () =>
        {
            var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RunOsRepair,
                JsonSerializer.Serialize(new BrokerJobs.OsRepairPayload("WuRepair"))));
            var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
            var text = dto?.Detail ?? res.Error ?? Loc.Tr("Операция ремонта не выполнена.");
            OnUi(() => { _sysWuStatus.Text = text; SysLog(text); });
        });
        body.Controls.Add(MakeButtonRow(btnOffers, btnInstall));
        body.Controls.Add(MakeButtonRow(btnHours, btnPause, btnWuRepair));
        return card;
    }

    private static string ValueOrDash(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private Control BuildDiskCard()
    {
        var card = MakeToolCard(Loc.Tr("Диск и очистка"),
            Loc.Tr("Топ-папки по размеру, Windows.old, DriverStore, кэш обновлений и эскизов; анализ больших файлов/дубликатов, очистка выбранной папки в корзину."));
        var body = (TableLayoutPanel)card.Controls[0];
        _sysDiskStatus.Text = Loc.Tr("Нажмите «Анализ диска», чтобы увидеть крупнейшие папки и известные цели очистки.");
        body.Controls.Add(_sysDiskStatus);
        var btnDisk = SysButton(Loc.Tr("Анализ диска"), true, WcIconKind.Disk);
        var btnStorage = SysButton(Loc.Tr("Большие файлы и дубликаты"), false, WcIconKind.Search);
        var btnCustom = SysButton(Loc.Tr("Очистить выбранную папку…"), false, WcIconKind.Clean);
        var btnDup = SysButton(Loc.Tr("Удалить дубликаты в корзину…"), false, WcIconKind.RecycleBin);

        btnDisk.Click += async (_, _) => await RunSysUi(async () =>
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            OnUi(() => _sysDiskStatus.Text = Loc.Tr("Считаем размеры папок…"));
            var snap = await Task.Run(() => DiskUsageService.Read(root, 10));
            OnUi(() =>
            {
                var freePct = snap.TotalBytes > 0 ? snap.FreeBytes * 100.0 / snap.TotalBytes : 0;
                _sysDiskStatus.Text = Loc.Tr($"Диск {snap.Root}: свободно {ByteSize.Format(snap.FreeBytes)} из {ByteSize.Format(snap.TotalBytes)} ({freePct:F1}%).");
                foreach (var f in snap.TopFolders.Take(8)) SysLog($"   {ByteSize.Format(f.Bytes),10}  {f.Name} ({f.Files})");
                foreach (var t in snap.Targets) SysLog($"   {ByteSize.Format(t.Bytes),10}  {t.Title} — {t.Hint}");
            });
        });
        btnStorage.Click += (_, _) =>
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            using var dlg = new StorageAnalysisDialog(root, _settings.Exclusions);
            dlg.ShowDialog(this);
        };
        btnCustom.Click += async (_, _) => await RunSysUi(async () =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Папка для очистки (файлы старше суток, только в корзину)"), ShowNewFolderButton = false };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            if (!CustomFolderCleanService.IsAllowedFolder(dlg.SelectedPath, out var reason))
            {
                SysLog(Loc.Tr("Папка отклонена политикой безопасности: ") + reason);
                return;
            }
            var folder = Path.GetFullPath(dlg.SelectedPath);
            var rule = CustomFolderCleanService.BuildRule(folder);
            var exclusions = OnUi(() => _settings.Exclusions.ToArray()) ?? [];
            var engine = new CleanEngine();
            var scan = await Task.Run(() => engine.Analyze([rule], exclusions));
            if (scan.Cancelled) { SysLog(Loc.Tr("Проверка остановлена.")); return; }
            if (scan.Items.Count == 0) { SysLog(Loc.Tr("В выбранной папке нет файлов старше суток.")); return; }
            var question = Loc.Tr($"Переместить в корзину {scan.Items.Count:N0} файлов ({ByteSize.Format(scan.TotalBytes)}) из папки:\n{folder}?");
            if (!OnUi(() => ConfirmHomeAction(question))) return;
            var owner = Handle;
            var receipt = await Task.Run(() => engine.Clean(scan, [rule], scan.Items.Select(i => i.Id),
                DeleteMode.Recycle, exclusions, recycleWarningOwner: owner));
            var moved = receipt.Items.Count(i => i.Outcome == CleanOutcome.DeletedRecycled);
            SysLog(Loc.Tr($"Перемещено в корзину: {moved} ({ByteSize.Format(receipt.RecycledBytes)}); пропущено: {receipt.Items.Count - moved}."));
        });
        btnDup.Click += async (_, _) => await RunSysUi(async () =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Папка для поиска дубликатов"), ShowNewFolderButton = false };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var folder = dlg.SelectedPath;
            OnUi(() => _sysDiskStatus.Text = Loc.Tr("Ищем дубликаты по содержимому…"));
            var result = await Task.Run(() => DuplicateFinder.Find(folder, minBytes: 1024));
            if (result.Groups.Count == 0) { SysLog(Loc.Tr("Дубликаты не найдены.")); return; }

            var selectedPaths = OnUi(() =>
            {
                using var review = new DuplicateReviewDialog(result.Groups);
                return review.ShowDialog(this) == DialogResult.OK ? review.SelectedPathsToRecycle : Array.Empty<string>();
            });
            if (selectedPaths.Count == 0)
            {
                SysLog(Loc.Tr("Отменено пользователем / ничего не выбрано — дубликаты не перемещались."));
                return;
            }

            OnUi(() => _sysDiskStatus.Text = Loc.Tr($"Перемещаем в Корзину выбранные копии: {selectedPaths.Count}…"));
            var owner = Handle;
            var outcomes = await Task.Run(() => DuplicateCleaner.Recycle(selectedPaths, owner));
            var moved = outcomes.Count(o => o.Outcome == DeleteOutcome.DeletedRecycled);
            var unsafeCount = outcomes.Count(o => o.Outcome == DeleteOutcome.Unsafe);
            var failedCount = outcomes.Count(o => o.Outcome == DeleteOutcome.Failed);
            var missingCount = outcomes.Count(o => o.Outcome == DeleteOutcome.NotFound);
            var otherNotMoved = outcomes.Count - moved - unsafeCount - failedCount - missingCount;
            var summary = Loc.Tr($"Дубликаты: перемещено в Корзину {moved} из {outcomes.Count} ({ByteSize.Format(outcomes.Sum(o => o.Bytes))}).")
                + " " + Loc.Tr($"Не перемещено: {outcomes.Count - moved} (отклонено политикой: {unsafeCount}, ошибок: {failedCount}, не найдено: {missingCount}, прочих: {otherNotMoved}). Откат — через Корзину Windows.");
            OnUi(() => _sysDiskStatus.Text = summary);
            SysLog(summary);
        });
        body.Controls.Add(MakeButtonRow(btnDisk, btnStorage, btnCustom, btnDup));
        var btnCleanMgr = SysButton(Loc.Tr("Очистка диска Windows"), false, WcIconKind.WinSxS);
        var btnThumb = SysButton(Loc.Tr("Кэш эскизов в корзину"), false, WcIconKind.Clean);
        var btnStore = SysButton(Loc.Tr("Сбросить кэш Microsoft Store"), false, WcIconKind.Apps);
        var btnLeftovers = SysButton(Loc.Tr("Остатки Store-приложений"), false, WcIconKind.Search);
        var btnLeftoverClean = SysButton(Loc.Tr("Удалить выбранные остатки в Корзину…"), false, WcIconKind.RecycleBin);
        btnLeftoverClean.Enabled = false;
        var leftoverRows = new LeftoverFolder[0];
        btnCleanMgr.Click += (_, _) => OpenSysUri("cleanmgr.exe");
        btnLeftovers.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysDiskStatus.Text = Loc.Tr("Ищем папки удалённых Store-приложений…"));
            var rows = await Task.Run(LeftoverService.FindOrphanedPackageFolders);
            OnUi(() =>
            {
                leftoverRows = rows.ToArray();
                btnLeftoverClean.Enabled = leftoverRows.Length > 0;
                _sysDiskStatus.Text = rows.Count == 0
                    ? Loc.Tr("Остатков Store-приложений не найдено.")
                    : Loc.Tr($"Найдено остатков: {rows.Count} ({ByteSize.Format(rows.Sum(r => r.Bytes))}). Можно выбрать папки и переместить их содержимое в Корзину после повторной проверки.");
                foreach (var r in rows.Take(20)) SysLog($"   {ByteSize.Format(r.Bytes),10}  {r.Name} ({r.Files})");
            });
        });
        btnLeftoverClean.Click += async (_, _) => await RunSysUi(async () =>
        {
            if (leftoverRows.Length == 0) return;
            var snapshot = leftoverRows.ToArray();
            var items = snapshot.Select(r => new PathChecklistItem(r.Path, r.Name, r.Bytes, r.Files,
                Loc.Tr("Папка не числится среди зарегистрированных AppX-пакетов текущего пользователя"))).ToArray();

            var picked = OnUi(() =>
            {
                using var review = new PathChecklistDialog(
                    Loc.Tr("Проверка остатков Store-приложений"),
                    Loc.Tr("По умолчанию ничего не выбрано. Перед очисткой каждая отмеченная папка повторно проверяется: она должна быть непосредственной папкой пакета в %LOCALAPPDATA%\\Packages, не ссылкой и снова не принадлежать установленному пакету. Перемещаются файлы внутри папки (в Корзину); пустые оболочки папок могут остаться."),
                    items,
                    Loc.Tr("Переместить выбранные остатки в Корзину"));
                return review.ShowDialog(this) == DialogResult.OK ? review.SelectedPaths.ToArray() : Array.Empty<string>();
            });
            if (picked.Length == 0)
            {
                SysLog(Loc.Tr("Остатки Store-приложений: отменено или ничего не выбрано — удаление не выполнялось."));
                return;
            }

            OnUi(() => _sysDiskStatus.Text = Loc.Tr("Повторно проверяем, что выбранные пакеты всё ещё удалены…"));
            var filter = await Task.Run(() => LeftoverService.FilterStillOrphaned(picked));
            foreach (var rejected in filter.Rejected.Take(10)) SysLog(Loc.Tr("Пропущено после повторной проверки: ") + rejected);
            if (filter.Verified.Count == 0)
            {
                SysLog(Loc.Tr("Ни одна выбранная папка не прошла повторную проверку (пакет мог быть переустановлен) — удаление не выполнялось."));
                OnUi(() => btnLeftoverClean.Enabled = false);
                return;
            }

            var rules = LeftoverService.BuildLeftoverRules(filter.Verified);
            var exclusions = OnUi(() => _settings.Exclusions.ToArray()) ?? [];
            var engine = new CleanEngine();
            var scan = await Task.Run(() => engine.Analyze(rules, exclusions));
            if (scan.Cancelled) { SysLog(Loc.Tr("Проверка остановлена.")); return; }
            if (scan.Items.Count == 0)
            {
                SysLog(Loc.Tr("В проверенных папках не осталось файлов для перемещения (папки пусты или пути в списке исключений)."));
                return;
            }

            var owner = Handle;
            var requestedCount = scan.Items.Count;
            var receipt = await Task.Run(() => engine.Clean(scan, rules, scan.Items.Select(i => i.Id),
                DeleteMode.Recycle, exclusions, recycleWarningOwner: owner));
            var moved = receipt.Items.Count(i => i.Outcome == CleanOutcome.DeletedRecycled);
            var failedCount = receipt.Items.Count(i => i.Outcome == CleanOutcome.Failed);
            var notMoved = requestedCount - moved;
            var cleanOk = failedCount == 0 && !scan.Cancelled && receipt.AuditWriteFailures == 0
                && receipt.AuditSkippedCount == 0 && notMoved == 0;
            var msg = cleanOk
                ? Loc.Tr($"Остатки Store: перемещено в Корзину {moved} из {requestedCount} файлов ({ByteSize.Format(receipt.RecycledBytes)}). Откат — через Корзину Windows.")
                : Loc.Tr($"Перемещено в Корзину {moved} из {requestedCount}; часть папок осталась (например, заняты процессом или нужна переустановка пакета). Файлов не перемещено: {notMoved}, ошибок: {failedCount}, сбоев записи аудита: {receipt.AuditWriteFailures}, пропущено аудитом: {receipt.AuditSkippedCount}.");
            OnUi(() => _sysDiskStatus.Text = msg);
            SysLog(msg);
        });
        btnThumb.Click += async (_, _) => await RunSysUi(async () =>
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Explorer");
            if (!Directory.Exists(dir)) { SysLog(Loc.Tr("Папка кэша эскизов не найдена.")); return; }
            var files = Directory.EnumerateFiles(dir, "thumbcache_*.db")
                .Where(f => !SafeFileOps.IsReparsePoint(f)).Take(200).ToArray();
            if (files.Length == 0) { SysLog(Loc.Tr("Файлы кэша эскизов не найдены.")); return; }
            if (!OnUi(() => ConfirmHomeAction(Loc.Tr($"Переместить в корзину файлы кэша эскизов ({files.Length})? Проводник может держать часть файлов — занятые будут пропущены.")))) return;
            var owner = Handle;
            var outcomes = await Task.Run(() => DuplicateCleaner.Recycle(files, owner));
            var moved = outcomes.Count(o => o.Outcome == DeleteOutcome.DeletedRecycled);
            SysLog(Loc.Tr($"Кэш эскизов: в корзине {moved} из {outcomes.Count}."));
        });
        btnStore.Click += async (_, _) => await RunSysUi(async () =>
        {
            if (!OnUi(() => ConfirmHomeAction(Loc.Tr("Сбросить кэш Microsoft Store? Откроется Microsoft Store; личные данные и установленные приложения не удаляются.")))) return;
            var exe = Path.Combine(Environment.SystemDirectory, "wsreset.exe");
            if (!File.Exists(exe)) { SysLog(Loc.Tr("wsreset.exe не найден.")); return; }
            var result = await Task.Run(() => ProcessProbe.RunWithExit(exe, [], 60_000));
            SysLog(result is { ExitCode: 0 } ? Loc.Tr("Кэш Microsoft Store сброшен.") : Loc.Tr("Сброс кэша Microsoft Store не подтверждён."));
        });
        body.Controls.Add(MakeButtonRow(btnCleanMgr, btnThumb, btnStore, btnLeftovers));
        var btnDiskMap = SysButton(Loc.Tr("Карта папок (диаграмма)…"), false, WcIconKind.Disk);
        btnDiskMap.Click += (_, _) => { using var map = new DiskMapDialog(_settings.Exclusions); map.ShowDialog(this); };
        var btnCloudFoot = SysButton(Loc.Tr("Облачный след места…"), false, WcIconKind.Apps);
        btnCloudFoot.Click += (_, _) => { using var cloud = new CloudFootprintDialog(); cloud.ShowDialog(this); };
        body.Controls.Add(MakeButtonRow(btnLeftoverClean, btnDiskMap, btnCloudFoot));
        return card;
    }

    private Control BuildDriversCard()
    {
        var card = MakeToolCard(Loc.Tr("Драйверы"),
            Loc.Tr("Инвентарь установленных драйверов, резервная копия через pnputil, удаление выбранного oemNN.inf после бэкапа и переходы к сайтам производителей."));
        var body = (TableLayoutPanel)card.Controls[0];
        _sysDriverStatus.Text = Loc.Tr("Нажмите «Показать драйверы» для чтения списка установленных драйверов.");
        body.Controls.Add(_sysDriverStatus);
        var btnList = SysButton(Loc.Tr("Показать драйверы"), true, WcIconKind.Search);
        var btnExport = SysButton(Loc.Tr("Экспортировать драйверы…"), false, WcIconKind.Journal);
        var btnDelete = SysButton(Loc.Tr("Удалить пакет драйвера…"), false, WcIconKind.Warning);
        btnList.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysDriverStatus.Text = Loc.Tr("Читаем список драйверов…"));
            var rows = await Task.Run(DriverInventoryService.ReadInstalled);
            OnUi(() =>
            {
                _sysDriverStatus.Text = rows.Count == 0 ? Loc.Tr("Список драйверов недоступен.") : Loc.Tr($"Установлено драйверов: {rows.Count}. Показаны первые 40 в журнале.");
                foreach (var r in rows.Take(40)) SysLog($"   {r.DeviceClass} · {r.DeviceName} · {r.DriverVersion} · {r.InfName}");
            });
        });
        btnExport.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Папка для резервной копии драйверов"), ShowNewFolderButton = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var target = dlg.SelectedPath;
            ConfirmThenRun(Loc.Tr($"Экспортировать все сторонние драйверы в:\n{target}?"), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ExportDrivers,
                    JsonSerializer.Serialize(new BrokerJobs.DriverMaintenancePayload("Export", target))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Экспорт драйверов не выполнен."));
            });
        };
        btnDelete.Click += (_, _) =>
        {
            var inf = OnUi(() => PromptText(Loc.Tr("Удалить пакет драйвера"),
                Loc.Tr("Введите имя пакета вида oemNN.inf. Сначала будет запрошена папка резервной копии; без неё удаление запрещено.")));
            if (string.IsNullOrWhiteSpace(inf)) return;
            using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Папка ранее выполненного экспорта OptiBox (с подписанным файлом манифеста драйверов)"), ShowNewFolderButton = false };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var backup = dlg.SelectedPath;
            ConfirmThenRun(Loc.Tr($"Удалить пакет {inf} из DriverStore? Потребуется UAC; резервная копия: {backup}. Неиспользуемый драйвер можно вернуть через pnputil."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.DeleteDriverPackage,
                    JsonSerializer.Serialize(new BrokerJobs.DriverMaintenancePayload("DeletePackage", backup, inf.Trim()))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Удаление пакета драйвера не выполнено."));
            });
        };
        _sysOemLinks = new WcComboBox { Width = 300, AccessibleName = Loc.Tr("Сайт производителя") };
        foreach (var (name, _) in DriverInventoryService.OemLinks) _sysOemLinks.Items.Add(name);
        _sysOemLinks.SelectedIndex = 0;
        var btnOem = SysButton(Loc.Tr("Открыть сайт OEM"), false, WcIconKind.NetworkDns);
        btnOem.Click += (_, _) =>
        {
            var idx = _sysOemLinks.SelectedIndex;
            if ((uint)idx < (uint)DriverInventoryService.OemLinks.Count)
                OpenSysUri(DriverInventoryService.OemLinks[idx].Uri);
        };
        body.Controls.Add(MakeButtonRow(btnList, btnExport, btnDelete));
        body.Controls.Add(MakeButtonRow(_sysOemLinks, btnOem));

        // W10: problem devices, DriverStore list and restore from a backup folder
        var btnProblems = SysButton(Loc.Tr("Проблемные устройства"), false, WcIconKind.Warning);
        var btnStore = SysButton(Loc.Tr("Список DriverStore"), false, WcIconKind.Search);
        var btnRestore = SysButton(Loc.Tr("Восстановить из бэкапа…"), false, WcIconKind.Refresh);
        btnProblems.Click += async (_, _) => await RunSysUi(async () =>
        {
            var rows = await Task.Run(DriverCenterService.ReadProblemDevices);
            OnUi(() =>
            {
                _sysDriverStatus.Text = rows.Count == 0
                    ? Loc.Tr("Проблемных устройств не найдено.")
                    : Loc.Tr($"Проблемных устройств: {rows.Count}. Показаны первые 30 в журнале.");
                foreach (var r in rows.Take(30)) SysLog($"   [{r.ErrorCode}] {r.Name} · {r.DeviceClass} · {r.Status}");
            });
        });
        btnStore.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysDriverStatus.Text = Loc.Tr("Читаем список пакетов DriverStore…"));
            var rows = await Task.Run(DriverCenterService.ListStore);
            OnUi(() =>
            {
                _sysDriverStatus.Text = rows.Count == 0
                    ? Loc.Tr("Список DriverStore недоступен.")
                    : Loc.Tr($"Пакетов в DriverStore: {rows.Count}. Показаны первые 40 в журнале.");
                foreach (var r in rows.Take(40))
                    SysLog($"   {r.PublishedName} · {r.OriginalName} · {r.Provider} · {r.Version} · {r.Date} · {ByteSize.Format(r.SizeBytes)}");
            });
        });
        btnRestore.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = Loc.Tr("Папка с резервной копией драйверов (.inf)"), ShowNewFolderButton = false };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var backup = dlg.SelectedPath;
            ConfirmThenRun(Loc.Tr($"Установить драйверы из папки резервной копии:\n{backup}\n? Потребуется UAC; pnputil /add-driver /install."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RestoreDriverPackage,
                    JsonSerializer.Serialize(new BrokerJobs.DriverMaintenancePayload("RestoreFromBackup", backup))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                OnUi(() => { _sysDriverStatus.Text = dto?.Detail ?? res.Error ?? Loc.Tr("Восстановление драйверов не выполнено."); SysLog(_sysDriverStatus.Text); });
            });
        };
        var btnFirmware = SysButton(Loc.Tr("Прошивка — только OEM…"), false, WcIconKind.NetworkDns);
        btnFirmware.Click += (_, _) =>
        {
            SysLog(DriverCenterService.FirmwareHandoffNote);
            var idx = _sysOemLinks.SelectedIndex;
            if ((uint)idx < (uint)DriverInventoryService.OemLinks.Count)
                OpenSysUri(DriverInventoryService.OemLinks[idx].Uri);
        };
        body.Controls.Add(MakeButtonRow(btnProblems, btnStore, btnRestore, btnFirmware));
        return card;
    }

    private Control BuildRepairCard()
    {
        var card = MakeToolCard(Loc.Tr("Ремонт и диагностика ОС"),
            Loc.Tr("Dirty-bit, диски, minidump и свежие ошибки System; запуск SFC, DISM ScanHealth/RestoreHealth и CHKDSK /scan с подтверждением UAC."));
        var body = (TableLayoutPanel)card.Controls[0];
        _sysRepairStatus.Text = Loc.Tr("Нажмите «Проверить состояние ОС» для чтения диагностики.");
        body.Controls.Add(_sysRepairStatus);
        var btnStatus = SysButton(Loc.Tr("Проверить состояние ОС"), true, WcIconKind.Diagnostics);
        var btnSfc = SysButton("SFC /scannow", false, WcIconKind.Maintenance);
        var btnDismScan = SysButton("DISM ScanHealth", false, WcIconKind.Maintenance);
        var btnDismRestore = SysButton("DISM RestoreHealth", false, WcIconKind.Maintenance);
        var btnChkdsk = SysButton("CHKDSK /scan", false, WcIconKind.Disk);
        btnStatus.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysRepairStatus.Text = Loc.Tr("Собираем состояние ОС…"));
            var status = await Task.Run(OsRepairStatusService.Read);
            OnUi(() =>
            {
                _sysRepairStatus.Text = Loc.Tr($"Dirty-bit: {status.Dirty}. Диски: {status.Disks.Length}, minidump: {status.Minidumps.Length}, ошибок System за 3 дня: {status.RecentErrors.Length}.");
                foreach (var d in status.Disks) SysLog("   " + d);
                foreach (var d in status.Minidumps) SysLog("   dump: " + d);
                foreach (var e in status.RecentErrors.Take(5)) SysLog("   " + e);
                if (!string.IsNullOrWhiteSpace(status.Error)) SysLog(Loc.Tr("[ОШИБКА] ") + status.Error);
            });
        });
        void RunRepair(string op, string title)
        {
            ConfirmThenRun(Loc.Tr($"{title}: запустить операцию? Может занять несколько минут; потребуется UAC."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.RunOsRepair,
                    JsonSerializer.Serialize(new BrokerJobs.OsRepairPayload(op))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                var text = dto?.Detail ?? res.Error ?? Loc.Tr("Операция ремонта не выполнена.");
                OnUi(() => { _sysRepairStatus.Text = text; SysLog(title + ": " + text); });
            });
        }
        btnSfc.Click += (_, _) => RunRepair("SfcScan", "SFC /scannow");
        btnDismScan.Click += (_, _) => RunRepair("DismScanHealth", "DISM ScanHealth");
        btnDismRestore.Click += (_, _) => RunRepair("DismRestoreHealth", "DISM RestoreHealth");
        btnChkdsk.Click += (_, _) => RunRepair("ChkdskScan", "CHKDSK /scan");
        body.Controls.Add(MakeButtonRow(btnStatus, btnSfc, btnDismScan, btnDismRestore, btnChkdsk));
        return card;
    }

    private Control BuildPowerCard()
    {
        var card = MakeToolCard(Loc.Tr("Питание и производительность"),
            Loc.Tr("Схемы питания, отчёт о батарее и быстрый переход к персонализации (эффекты, HAGS, Game Mode, Storage Sense — в разделе «Персонализация»)."));
        var body = (TableLayoutPanel)card.Controls[0];
        _sysPowerStatus.Text = Loc.Tr("Выберите схему питания и нажмите «Применить схему» (потребуется UAC).");
        body.Controls.Add(_sysPowerStatus);
        _sysPowerPlans = new WcComboBox { Width = 320, AccessibleName = Loc.Tr("Схема питания") };
        var btnRefresh = SysButton(Loc.Tr("Обновить схемы"), false, WcIconKind.Refresh);
        var btnApply = SysButton(Loc.Tr("Применить схему"), true, WcIconKind.Check);
        var btnBattery = SysButton(Loc.Tr("Отчёт о батарее…"), false, WcIconKind.Journal);
        var btnPowerSettings = SysButton(Loc.Tr("Параметры питания"), false, WcIconKind.Search);
        var btnTweaks = SysButton(Loc.Tr("Эффекты и производительность…"), false, WcIconKind.BrandToolbox);
        btnRefresh.Click += (_, _) => RefreshPowerPlans();
        btnApply.Click += (_, _) =>
        {
            var idx = _sysPowerPlans.SelectedIndex;
            if ((uint)idx >= (uint)_sysPowerPlans.Items.Count) return;
            var guid = _sysPowerPlans.Items[idx]?.ToString()?.Split('|')[0];
            if (string.IsNullOrWhiteSpace(guid)) return;
            ConfirmThenRun(Loc.Tr($"Переключить схему питания на «{_sysPowerPlans.Items[idx]}»?"), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetPowerPlan,
                    JsonSerializer.Serialize(new BrokerJobs.SetPowerPlanPayload(guid))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                var text = dto?.Detail ?? res.Error ?? Loc.Tr("Схема питания не изменена.");
                OnUi(() => { _sysPowerStatus.Text = text; SysLog(text); RefreshPowerPlans(); });
            });
        };
        btnBattery.Click += async (_, _) => await RunSysUi(async () =>
        {
            using var dlg = new SaveFileDialog { Filter = "HTML report (*.html)|*.html", FileName = "battery-report.html", OverwritePrompt = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var path = dlg.FileName;
            var result = await Task.Run(() => PowerPlanService.BatteryReport(path));
            SysLog(result.Detail);
        });
        btnPowerSettings.Click += (_, _) => OpenSysUri("ms-settings:powersleep");
        btnTweaks.Click += (_, _) => NavigateTo(_pageCustomize!);
        body.Controls.Add(MakeButtonRow(_sysPowerPlans, btnRefresh, btnApply));
        body.Controls.Add(MakeButtonRow(btnBattery, btnPowerSettings, btnTweaks));
        return card;
    }

    private Control BuildManageCard()
    {
        var card = MakeToolCard(Loc.Tr("Службы, задачи и приложения"),
            Loc.Tr("Быстрый доступ к системным менеджерам Windows: службы, планировщик заданий, приложения по умолчанию, автозапуск и список приложений."));
        var body = (TableLayoutPanel)card.Controls[0];
        var btnServices = SysButton(Loc.Tr("Службы Windows"), false, WcIconKind.Maintenance);
        var btnTasks = SysButton(Loc.Tr("Планировщик заданий"), false, WcIconKind.Journal);
        var btnDefaultApps = SysButton(Loc.Tr("Приложения по умолчанию"), false, WcIconKind.Apps);
        var btnStartup = SysButton(Loc.Tr("Автозапуск"), false, WcIconKind.Startup);
        var btnApps = SysButton(Loc.Tr("Приложения"), false, WcIconKind.Apps);
        btnServices.Click += (_, _) => OpenSysUri("services.msc");
        btnTasks.Click += (_, _) => OpenSysUri("taskschd.msc");
        btnDefaultApps.Click += (_, _) => OpenSysUri("ms-settings:defaultapps");
        btnStartup.Click += (_, _) => NavigateTo(_pageStartup!);
        btnApps.Click += (_, _) => NavigateTo(_pageApps!);
        body.Controls.Add(MakeButtonRow(btnServices, btnTasks, btnDefaultApps, btnStartup, btnApps));

        _sysServiceBox = new WcComboBox { Width = 320, AccessibleName = Loc.Tr("Служба") };
        _sysServiceStartup = new WcComboBox { Width = 150, AccessibleName = Loc.Tr("Тип запуска") };
        _sysServiceStartup.Items.AddRange(["Automatic", "Manual", "Disabled"]);
        _sysServiceStartup.SelectedIndex = 1;
        var btnLoadServices = SysButton(Loc.Tr("Показать службы"), false, WcIconKind.Refresh);
        var btnSetService = SysButton(Loc.Tr("Изменить запуск службы"), true, WcIconKind.Maintenance);
        btnLoadServices.Click += async (_, _) => await RunSysUi(async () =>
        {
            OnUi(() => _sysRepairStatus.Text = Loc.Tr("Читаем службы…"));
            var rows = await Task.Run(ServiceInventoryService.Read);
            OnUi(() =>
            {
                _sysServiceBox.Items.Clear();
                foreach (var r in rows) _sysServiceBox.Items.Add($"{r.Name}|{r.DisplayName} [{r.State}/{r.StartMode}]");
                if (rows.Count > 0) _sysServiceBox.SelectedIndex = 0;
                SysLog(Loc.Tr($"Служб: {rows.Count}. Показаны первые 40 в журнале."));
                foreach (var r in rows.Take(40)) SysLog($"   {r.Name} · {r.DisplayName} · {r.State}/{r.StartMode}");
            });
        });
        btnSetService.Click += (_, _) =>
        {
            var idx = _sysServiceBox.SelectedIndex;
            if ((uint)idx >= (uint)_sysServiceBox.Items.Count || _sysServiceStartup.SelectedItem is not string startup) return;
            var name = _sysServiceBox.Items[idx]?.ToString()?.Split('|')[0];
            if (string.IsNullOrWhiteSpace(name)) return;
            ConfirmThenRun(Loc.Tr($"Изменить тип запуска службы «{name}» на {startup}? Потребуется UAC; изменение обратимо через журнал."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetServiceStartup,
                    JsonSerializer.Serialize(new BrokerJobs.SetServiceStartupPayload(name, startup))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Служба не изменена."));
            });
        };
        var btnShowTasks = SysButton(Loc.Tr("Показать задачи"), false, WcIconKind.Journal);
        var btnToggleTask = SysButton(Loc.Tr("Переключить задачу…"), false, WcIconKind.Check);
        btnShowTasks.Click += async (_, _) => await RunSysUi(async () =>
        {
            var rows = await Task.Run(ServiceInventoryService.ReadScheduledTasks);
            SysLog(Loc.Tr($"Задач вне Microsoft: {rows.Count}. Показаны первые 40."));
            foreach (var r in rows.Take(40)) SysLog($"   {r.TaskPath}{r.TaskName} · {r.State}");
        });
        btnToggleTask.Click += (_, _) =>
        {
            var path = OnUi(() => PromptText(Loc.Tr("Задача планировщика"),
                Loc.Tr("Полный путь задачи вне \\Microsoft\\, например \\Vendor\\Updater. Затем выберите: «Да» — включить, «Нет» — отключить.")));
            if (string.IsNullOrWhiteSpace(path)) return;
            var taskPath = path.Trim();
            var enable = OnUi(() => MessageBox.Show(this, Loc.Tr($"Включить задачу {taskPath}? «Нет» — отключить."), AppInfo.Name,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes);
            ConfirmThenRun(Loc.Tr($"{(enable ? Loc.Tr("Включить") : Loc.Tr("Отключить"))} задачу {taskPath}? Потребуется UAC."), () =>
            {
                var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.SetStartupTask,
                    JsonSerializer.Serialize(new BrokerJobs.SetStartupTaskPayload(taskPath, enable))));
                var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(res.ResultJson);
                SysLog(dto?.Detail ?? res.Error ?? Loc.Tr("Задача не изменена."));
            });
        };
        body.Controls.Add(MakeButtonRow(_sysServiceBox, _sysServiceStartup, btnLoadServices, btnSetService));
        body.Controls.Add(MakeButtonRow(btnShowTasks, btnToggleTask));
        return card;
    }

    private Control BuildAutomationCard()
    {
        var card = MakeToolCard(Loc.Tr("Автоматизация и уведомления"),
            Loc.Tr("Фоновые проверки (не чаще выбранного интервала): низкое место на дисках, ожидающие обновления Windows, доступные обновления WinGet. Только чтение и уведомление — без автоматического удаления."));
        var body = (TableLayoutPanel)card.Controls[0];
        _sysAutomationStatus.Text = Loc.Tr("Фоновые проверки выключены по умолчанию.");
        body.Controls.Add(_sysAutomationStatus);
        _sysBackgroundChecks = new WcCheckBox { Text = Loc.Tr("Включить фоновые проверки и уведомления"), AutoSize = true, Checked = _settings.BackgroundChecksEnabled };
        _sysInterval = new WcComboBox { Width = 160, AccessibleName = Loc.Tr("Интервал проверок, часов") };
        foreach (var h in new[] { 1, 6, 12, 24, 72 }) _sysInterval.Items.Add(h);
        var currentInterval = new[] { 1, 6, 12, 24, 72 }.FirstOrDefault(h => h >= _settings.BackgroundCheckIntervalHours, 72);
        _sysInterval.SelectedItem = currentInterval;
        var btnSave = SysButton(Loc.Tr("Сохранить"), true, WcIconKind.Check);
        var btnCheckNow = SysButton(Loc.Tr("Проверить сейчас"), false, WcIconKind.Refresh);
        var btnAutoStart = SysButton(Loc.Tr("Автозапуск с Windows…"), false, WcIconKind.Startup);
        btnAutoStart.Click += (_, _) => NavigateTo(_pageSettings!);
        btnSave.Click += (_, _) =>
        {
            _settings.BackgroundChecksEnabled = _sysBackgroundChecks.Checked;
            _settings.BackgroundCheckIntervalHours = _sysInterval.SelectedItem is int h ? h : 24;
            SaveSettings();
            UpdateAutomationUi();
            StartBackgroundChecks();
            SysLog(Loc.Tr("Настройки автоматизации сохранены."));
        };
        btnCheckNow.Click += async (_, _) => await CheckBackgroundAsync(force: true);
        body.Controls.Add(_sysBackgroundChecks);
        body.Controls.Add(MakeButtonRow(_sysInterval, btnSave, btnCheckNow, btnAutoStart));

        // W4: configuration profile export / import (import only after preview + confirm)
        var btnCfgExport = SysButton(Loc.Tr("Экспорт настроек…"), false, WcIconKind.Journal);
        var btnCfgImport = SysButton(Loc.Tr("Импорт настроек…"), false, WcIconKind.Refresh);
        btnCfgExport.Click += (_, _) =>
        {
            using var dlg = new SaveFileDialog { Filter = "Профиль OptiBox (*.json)|*.json", FileName = "optibox-profile.json", OverwritePrompt = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var (ok, detail) = ConfigProfileService.Export(_settings, dlg.FileName);
            SysLog(detail);
        };
        btnCfgImport.Click += async (_, _) => await RunToolAsync(btnCfgImport, async () =>
        {
            using var dlg = new OpenFileDialog { Filter = "Профиль OptiBox (*.json)|*.json|Все файлы (*.*)|*.*", Multiselect = false };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var preview = ConfigProfileService.PreviewImport(dlg.FileName, _settings);
            if (!preview.Ok || preview.Document is null)
            {
                SysLog(Loc.Tr("[ОТКАЗ] ") + preview.Error);
                return;
            }
            var text = preview.Changes.Length == 0
                ? Loc.Tr("Профиль не изменит текущие настройки.")
                : Loc.Tr("Будут изменены настройки:") + Environment.NewLine + string.Join(Environment.NewLine, preview.Changes.Select(c => "• " + c));
            if (!OnUi(() => ConfirmHomeAction(text + Environment.NewLine + Environment.NewLine + Loc.Tr("Применить профиль?")))) return;
            var importedFlags = preview.Document.Settings.FeatureFlags ?? new FeatureFlagsSettings();
            var newlyEnabledRisks = new List<string>();
            if (importedFlags.EnableWindowsUpdateWrites && !_settings.FeatureFlags.EnableWindowsUpdateWrites) newlyEnabledRisks.Add("EnableWindowsUpdateWrites");
            if (importedFlags.EnableSecureWipe && !_settings.FeatureFlags.EnableSecureWipe) newlyEnabledRisks.Add("EnableSecureWipe");
            if (importedFlags.EnableOptionalFeatures && !_settings.FeatureFlags.EnableOptionalFeatures) newlyEnabledRisks.Add("EnableOptionalFeatures");
            if (importedFlags.EnableSysprep && !_settings.FeatureFlags.EnableSysprep) newlyEnabledRisks.Add("EnableSysprep");
            if (importedFlags.EnableFocusSession && !_settings.FeatureFlags.EnableFocusSession) newlyEnabledRisks.Add("EnableFocusSession");
            if (importedFlags.EnableInstallSnapshot && !_settings.FeatureFlags.EnableInstallSnapshot) newlyEnabledRisks.Add("EnableInstallSnapshot");
            if (newlyEnabledRisks.Count > 0 && !OnUi(() => ConfirmHomeAction(
                Loc.Tr("Профиль дополнительно включает рискованные возможности: ") + string.Join(", ", newlyEnabledRisks) +
                Environment.NewLine + Loc.Tr("Явно разрешить их включение?"))))
                return;

            var merged = preview.Proposed!;
            var result = await Task.Run(() => ConfigProfileService.ApplyPreferences(merged,
                s => ScheduledMaintenanceService.Configure(s, _agentPath), s => SettingsStore.Save(s)));
            SysLog(result.Detail);
            if (!result.Ok || IsDisposed || Disposing) return;
            CopySettingsInto(_settings, merged);
            UiTheme.Apply(this, _settings.DarkTheme);
            if (_settings.Widget.Enabled && _settings.FeatureFlags.EnableWidget) ShowWidget(); else HideWidget();
            _sysScheduledEnabled.Checked = merged.ScheduledMaintenanceEnabled;
            _sysScheduledHour.SelectedIndex = merged.ScheduledMaintenanceHour;
            _sysScheduledDays.SelectedIndex = merged.ScheduledMaintenanceDays - 1;
            _sysBackgroundChecks.Checked = merged.BackgroundChecksEnabled;
            if (!_sysInterval.Items.Contains(merged.BackgroundCheckIntervalHours)) _sysInterval.Items.Add(merged.BackgroundCheckIntervalHours);
            _sysInterval.SelectedItem = merged.BackgroundCheckIntervalHours;
            _sysNotifyLowDisk.Checked = merged.NotifyLowDisk;
            _sysNotifyUpdates.Checked = merged.NotifyUpdates;
            UpdateAutomationUi();
            StartBackgroundChecks();
            SysLog(Loc.Tr("Настройки сохранены. Твики применяются отдельно."));
            var importedTweaks = (preview.Document.Settings.EnabledTweaks ?? [])
                .Where(id => CustomizeService.Find(id) is not null).ToHashSet(StringComparer.Ordinal);
            if (preview.PendingTweaks.Length > 0)
            {
                var items = CustomizeService.Applicable()
                    .Where(d => preview.PendingTweaks.Contains(d.Id, StringComparer.Ordinal))
                    .Select(d => new BrokerJobs.CustomizeItemPayload(d.Id, importedTweaks.Contains(d.Id)))
                    .ToArray();
                if (items.Length > 0)
                    ConfirmThenRun(Loc.Tr($"Применить твики персонализации из профиля (включено: {importedTweaks.Count}, потребуется UAC)?"), () =>
                    {
                        var res = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ApplyCustomizations,
                            JsonSerializer.Serialize(new BrokerJobs.ApplyCustomizePayload(items))));
                        var dto = BrokerResponse.Parse<BrokerJobs.ApplyCustomizeResultDto>(res.ResultJson);
                        SysLog(dto is null
                            ? res.Error ?? Loc.Tr("Твики персонализации не применены.")
                            : Loc.Tr($"Твики: применено {dto.Applied}, пропущено {dto.Skipped}, отказов {dto.Refused}."));
                    });
            }
        });
        body.Controls.Add(MakeButtonRow(btnCfgExport, btnCfgImport));

        // W6: scheduled maintenance via Task Scheduler (opt-in, fixed action, \OptiBox\ folder)
        _sysScheduledEnabled = new WcCheckBox
        {
            Text = Loc.Tr("Плановая очистка по расписанию (Планировщик Windows; действие фиксировано: OptiBox --cli maintenance run)"),
            AutoSize = true,
            Checked = _settings.ScheduledMaintenanceEnabled,
        };
        _sysScheduledHour = new WcComboBox { Width = 90, AccessibleName = Loc.Tr("Час запуска") };
        for (var h = 0; h < 24; h++) _sysScheduledHour.Items.Add($"{h:D2}:00");
        _sysScheduledHour.SelectedIndex = Math.Clamp(_settings.ScheduledMaintenanceHour, 0, 23);
        _sysScheduledPreset = new WcComboBox { Width = 120, AccessibleName = Loc.Tr("Пресет обслуживания") };
        _sysScheduledPreset.Items.AddRange(["safe"]);
        _sysScheduledPreset.SelectedItem = "safe";
        _sysScheduledPreset.Enabled = false;
        _sysScheduledDays = new WcComboBox { Width = 110, AccessibleName = Loc.Tr("Интервал расписания, дней") };
        for (var d = 1; d <= 7; d++) _sysScheduledDays.Items.Add(d == 1 ? Loc.Tr("ежедневно") : Loc.Tr($"каждые {d} дн."));
        _sysScheduledDays.SelectedIndex = Math.Clamp(_settings.ScheduledMaintenanceDays, 1, 7) - 1;
        var btnScheduledApply = SysButton(Loc.Tr("Применить расписание"), false, WcIconKind.Check);
        btnScheduledApply.Click += async (_, _) =>
        {
            var hour = Math.Clamp(_sysScheduledHour.SelectedIndex, 0, 23);
            var days = Math.Clamp(_sysScheduledDays.SelectedIndex + 1, 1, 7);
            var enabled = _sysScheduledEnabled.Checked;
            if (enabled && !_settings.FeatureFlags.EnableCli)
            {
                _sysScheduledEnabled.Checked = false;
                SysLog(ScheduledMaintenanceService.CliRequired);
                return;
            }
            const string preset = ScheduledMaintenanceService.ScheduledPreset;
            btnScheduledApply.Enabled = false;
            try
            {
                var (ok, detail) = await Task.Run(() => enabled
                    ? ScheduledMaintenanceService.Install(_agentPath, preset, hour, days)
                    : ScheduledMaintenanceService.Uninstall());
                SysLog(detail);
                if (ok)
                {
                    _settings.ScheduledMaintenanceEnabled = enabled;
                    _settings.ScheduledMaintenanceHour = hour;
                    _settings.ScheduledMaintenanceDays = days;
                    _settings.ScheduledMaintenancePreset = preset;
                    SaveSettings();
                }
                else
                {
                    _sysScheduledEnabled.Checked = _settings.ScheduledMaintenanceEnabled;
                    _sysScheduledHour.SelectedIndex = _settings.ScheduledMaintenanceHour;
                    _sysScheduledDays.SelectedIndex = _settings.ScheduledMaintenanceDays - 1;
                }
                StartBackgroundChecks();
                UpdateAutomationUi();
            }
            catch (Exception ex) { SysLog(Loc.Tr("[ОШИБКА] ") + ex.Message); }
            finally { btnScheduledApply.Enabled = true; }
        };
        body.Controls.Add(MakeButtonRow(_sysScheduledEnabled));
        body.Controls.Add(MakeButtonRow(_sysScheduledHour, _sysScheduledDays, _sysScheduledPreset, btnScheduledApply));
        _sysNotifyLowDisk = new WcCheckBox { Text = Loc.Tr("Уведомлять о низком месте на дисках"), AutoSize = true, Checked = _settings.NotifyLowDisk };
        _sysNotifyLowDisk.CheckedChanged += (_, _) => { _settings.NotifyLowDisk = _sysNotifyLowDisk.Checked; SaveSettings(); };
        _sysNotifyUpdates = new WcCheckBox { Text = Loc.Tr("Уведомлять о доступных обновлениях"), AutoSize = true, Checked = _settings.NotifyUpdates };
        _sysNotifyUpdates.CheckedChanged += (_, _) => { _settings.NotifyUpdates = _sysNotifyUpdates.Checked; SaveSettings(); };
        body.Controls.Add(MakeButtonRow(_sysNotifyLowDisk, _sysNotifyUpdates));
        body.Controls.Add(BuildAgentTokenPanel());
        return card;
    }

    private void RefreshSystemCenter()
    {
        RefreshPowerPlans();
        UpdateAutomationUi();
    }

    private void RefreshPowerPlans()
    {
        if (_sysPowerPlans is null) return;
        var seq = Interlocked.Increment(ref _powerPlansLoadSeq);
        _ = RefreshPowerPlansAsync(seq);
    }

    private async Task RefreshPowerPlansAsync(int seq)
    {
        try
        {
            var plans = await Task.Run(PowerPlanService.List);
            OnUi(() =>
            {
                if (IsDisposed || seq != _powerPlansLoadSeq) return;
                _sysPowerPlans.Items.Clear();
                var active = 0;
                for (var i = 0; i < plans.Count; i++)
                {
                    var p = plans[i];
                    _sysPowerPlans.Items.Add($"{p.Guid}|{p.Name}{(p.Active ? " ★" : "")}");
                    if (p.Active) active = i;
                }
                if (plans.Count > 0) _sysPowerPlans.SelectedIndex = active;
                _sysPowerStatus.Text = plans.Count == 0
                    ? Loc.Tr("Схемы питания не прочитаны.")
                    : Loc.Tr($"Схем питания: {plans.Count}; активная: {plans[active].Name}.");
            });
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            SysLog(Loc.Tr("[ОШИБКА] ") + ex.Message);
        }
    }

    private void UpdateAutomationUi()
    {
        if (_sysAutomationStatus is null) return;
        var last = _settings.LastBackgroundCheckUtc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : Loc.Tr("ещё не выполнялась");
        var lastRun = ScheduledMaintenanceService.ReadLastRun();
        var lastRunText = lastRun is null
            ? Loc.Tr("плановая очистка ещё не запускалась")
            : lastRun.Describe();
        _sysAutomationStatus.Text = (_settings.BackgroundChecksEnabled
            ? Loc.Tr($"Фоновые проверки включены; интервал: {_settings.BackgroundCheckIntervalHours} ч; последняя: {last}.")
            : Loc.Tr("Фоновые проверки выключены."))
            + " " + Loc.Tr($"Порог низкого места: {_settings.LowDiskWarningPercent}%.")
            + " " + lastRunText + ".";
    }

    private void StartBackgroundChecks()
    {
        if (IsDisposed || Disposing) return;
        if (!ScheduledMaintenanceService.NeedsTimer(_settings.BackgroundChecksEnabled, _settings.ScheduledMaintenanceEnabled))
        {
            _backgroundTimer?.Stop();
            return;
        }
        _backgroundTimer ??= new System.Windows.Forms.Timer { Interval = 15 * 60 * 1000 };
        _backgroundTimer.Tick -= BackgroundTimerTick;
        _backgroundTimer.Tick += BackgroundTimerTick;
        _backgroundTimer.Start();
        _ = CheckBackgroundAsync(force: false);
    }

    private async void BackgroundTimerTick(object? sender, EventArgs e)
    {
        if (IsDisposed || Disposing) return;
        try { await CheckBackgroundAsync(force: false); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException)) { Program.Trace("background timer: " + ex.Message); }
    }

    private async Task CheckBackgroundAsync(bool force)
    {
        // Plan v3 S6: an active Focus Session pauses OptiBox's own background checks.
        if (_focusSessionActive) return;
        if (!await _backgroundCheckGate.WaitAsync(0)) return; // never overlap WU/WinGet probes
        try { await CheckBackgroundCoreAsync(force); }
        finally { if (!IsDisposed && !Disposing) _backgroundCheckGate.Release(); }
    }

    private async Task CheckBackgroundCoreAsync(bool force)
    {
        if (!_settings.BackgroundChecksEnabled && !force && !_settings.ScheduledMaintenanceEnabled) return;
        var findings = new List<string>();
        // W6: a finished scheduled run is reported once, even when background checks are off
        try
        {
            var lastRun = ScheduledMaintenanceService.ReadLastRun();
            if (lastRun is not null && lastRun.Utc > (_settings.LastNotifiedMaintenanceUtc ?? DateTime.MinValue))
            {
                findings.Add(lastRun.Describe());
                _settings.LastNotifiedMaintenanceUtc = lastRun.Utc;
                try { SaveSettings(); } catch { }
            }
        }
        catch { /* state file is best-effort */ }

        var last = _settings.LastBackgroundCheckUtc ?? DateTime.MinValue;
        var due = force || DateTime.UtcNow - last >= TimeSpan.FromHours(Math.Clamp(_settings.BackgroundCheckIntervalHours, 1, 168));
        if (!_settings.BackgroundChecksEnabled && !force) due = false;
        if (!due)
        {
            if (findings.Count > 0) ShowBackgroundFindings(findings);
            return;
        }
        try
        {
            if (_settings.NotifyLowDisk)
            {
                var volumes = await Task.Run(StorageVolume.ReadLocal);
                foreach (var v in volumes.Where(v => v.TotalBytes > 0))
                {
                    var pct = v.FreeBytes * 100.0 / v.TotalBytes;
                    if (pct < _settings.LowDiskWarningPercent)
                        findings.Add(Loc.Tr($"Диск {v.Letter}: свободно {pct:F1}% ({ByteSize.Format(v.FreeBytes)})."));
                }
            }
            if (_settings.NotifyUpdates)
            {
                var wu = await Task.Run(WindowsUpdateService.Read);
                if (wu.PendingCount > 0) findings.Add(Loc.Tr($"Windows Update: ожидают установки {wu.PendingCount} обновлений."));
                try
                {
                    var pkgs = await Task.Run(PackageUpdates.Search);
                    if (pkgs.Offers.Length > 0) findings.Add(Loc.Tr($"WinGet: доступны обновления программ: {pkgs.Offers.Length}."));
                }
                catch { /* WinGet may be unavailable; low-disk/WU findings still count */ }
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            findings.Add(Loc.Tr("[ОШИБКА] фоновая проверка: ") + ex.Message);
        }
        _settings.LastBackgroundCheckUtc = DateTime.UtcNow;
        try { SaveSettings(); } catch { }
        if (findings.Count == 0) return;
        ShowBackgroundFindings(findings);
    }

    private void ShowBackgroundFindings(List<string> findings)
    {
        var text = string.Join(" ", findings.Take(4));
        OnUi(() =>
        {
            UpdateAutomationUi();
            SysLog(text);
            try { _tray.ShowBalloonTip(10_000, Loc.Tr("OptiBox: требуется внимание"), text, ToolTipIcon.Info); } catch { }
        });
    }
}
