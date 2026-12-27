using System.Text.Json;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Primitives;
using Wc.Core.Status;

namespace Wc.App;

public sealed partial class MainForm
{
    private Panel _pageHome = null!;
    private Panel _pageUpdates = null!;
    private Button _modeToggle = null!;
    private Button _advancedMaintenanceButton = null!;
    private Control _advancedMaintenanceTools = null!;
    private Button _privacyProfileButton = null!;
    private Label _privacySummary = null!;
    private UpdateCaptions _weeklyUpdates = null!, _pageUpdateCaptions = null!;
    private Label _homeResult = null!;
    private Control _quickCleanupCard = null!;
    private TableLayoutPanel _maintenanceQuickSlot = null!;
    private TableLayoutPanel _simpleQuickSlot = null!;
    private Control _simpleCleanupActions = null!;
    private CheckBox _homeBrowserCaches = null!;
    private bool _syncingBrowserCaches;
    private bool _syncingPermanentDefault;

    private Panel MaintenanceLandingPage => _settings.AdvancedMode ? _pageMaintenance! : _pageHome;

    internal static bool IsNavPageVisible(bool isHome, bool isSettings, bool advanced) =>
        isHome ? !advanced : advanced || isSettings;

    private void ApplyViewMode()
    {
        var advanced = _settings.AdvancedMode;
        SetModeCaptions(_currentMode, _modeToggle, advanced);
        foreach (var entry in _navEntries)
        {
            entry.Button.Visible = IsNavPageVisible(entry.Page == _pageHome, entry.Page == _pageSettings, advanced)
                || (!advanced && (entry.Page == _pageApps || entry.Page == _pageStartup || entry.Page == _pageSystemCenter));
        }
        foreach (var (header, buttons) in _navGroups)
            header.Visible = buttons.Any(b => b.Visible);

        _advancedMaintenanceButton.Visible = advanced;
        _advancedMaintenanceButton.Text = Loc.Tr("Расширенные инструменты");
        _advancedMaintenanceTools.Visible = false;
        SetSimpleCleanupOpen(false);
        UpdateAdvancedSettingsVisibility(advanced);
        NavigateTo(advanced ? _pageDashboard! : _pageHome, runEnterHook: false);
    }

    internal enum HomeTask
    {
        Standard, Back, Programs, Drivers, QuickCheck, DetailedCheck, Privacy, Icons, BlankIcon
    }

    internal sealed record UpdateCaptions(Label Programs, Label Drivers);
    internal sealed record WeeklyView(Panel Page, TableLayoutPanel QuickSlot, Control Standard,
        Label Result, Label PrivacySummary, Button PrivacyButton, UpdateCaptions Updates, CheckBox BrowserCaches);

    private Panel BuildSimpleHome()
    {
        var view = CreateWeeklyView(HandleHomeTask, _settings.PrivacyProfileSession.HasValue);
        _simpleCleanupActions = view.Standard;
        _simpleQuickSlot = view.QuickSlot;
        _privacyProfileButton = view.PrivacyButton;
        _privacySummary = view.PrivacySummary;
        _homeResult = view.Result;
        _weeklyUpdates = view.Updates;
        _homeBrowserCaches = view.BrowserCaches;
        _homeBrowserCaches.CheckedChanged += (_, _) =>
        {
            if (_syncingBrowserCaches) return;
            _syncingBrowserCaches = true;
            try { _quickBrowserCaches.Checked = _homeBrowserCaches.Checked; }
            finally { _syncingBrowserCaches = false; }
        };
        return view.Page;
    }

    private void HandleHomeTask(HomeTask task)
    {
        if (_busy) return;
        SetHomeResult(null);
        switch (task)
        {
            case HomeTask.Standard: _ = StartSimpleCleanupAsync(); break;
            case HomeTask.Back: ReturnFromSimpleCleanup(); break;
            case HomeTask.Programs: ShowUpdates(drivers: false); break;
            case HomeTask.Drivers: ShowUpdates(drivers: true); break;
            case HomeTask.QuickCheck: _ = RunSystemCheckAsync(deep: false); break;
            case HomeTask.DetailedCheck: _ = RunSystemCheckAsync(deep: true); break;
            case HomeTask.Privacy: _ = RunPrivacyProfileAsync(); break;
            case HomeTask.Icons: _ = RunIconTaskAsync(IconIntent.ShowHidden); break;
            case HomeTask.BlankIcon: _ = RunIconTaskAsync(IconIntent.RefreshOne); break;
        }
    }

    // No service calls here: the first view is built from local state, never from a background scan.
    internal static WeeklyView CreateWeeklyView(Action<HomeTask> run, bool hasPrivacySession)
    {
        var (page, grid, layout) = BuildHomeGrid(Loc.Tr("Обслуживание компьютера"),
            Loc.Tr("Проверка ничего не меняет. Вы решаете, что сделать после неё."));
        var browserCaches = new WcCheckBox
        {
            Name = "HomeBrowserCaches",
            Text = Loc.Tr("Добавить кэш закрытых браузеров"),
            ForeColor = UiTheme.InkText,
            AutoSize = true,
            Margin = new Padding(0, 2, 0, 6),
        };
        var standard = HomeCard(Loc.Tr("Обычная очистка"),
            Loc.Tr("Проверим временные файлы старше суток. Папки «Документы», «Изображения» и «Загрузки» не трогаем."),
            WcIconKind.Clean, true, out _,
            [TaskButton(Loc.Tr("Проверить файлы"), HomeTask.Standard, run, primary: true)],
            extraOption: browserCaches);
        grid.Controls.Add(standard);
        var quick = CreateQuickCleanupSlot();
        quick.Visible = false;
        quick.Controls.Add(TaskButton(Loc.Tr("К обслуживанию"), HomeTask.Back, run), 0, 0);
        grid.Controls.Add(quick);
        var updates = AddUpdateCards(grid, run);

        var system = HomeCard(Loc.Tr("Проверка системы"),
            Loc.Tr("Место на дисках и временные файлы. Подробно: ещё и Defender."),
            WcIconKind.Diagnostics, false, out _,
            [TaskButton(Loc.Tr("Быстрая"), HomeTask.QuickCheck, run),
            TaskButton(Loc.Tr("Подробная"), HomeTask.DetailedCheck, run)]);
        var privacyButton = TaskButton("", HomeTask.Privacy, run);
        var privacy = HomeCard(Loc.Tr("Приватность Windows"), "", WcIconKind.Privacy, false,
            out var privacySummary, [privacyButton]);
        SetPrivacyCaptions(privacyButton, privacySummary, hasPrivacySession);
        grid.Controls.Add(HomeCardPair(system, privacy));

        var icons = HomeCard(Loc.Tr("Значки Windows"),
            Loc.Tr("Верните скрытые значки или выберите файл с белым значком."),
            WcIconKind.Restore, false, out _,
            [TaskButton(Loc.Tr("Показать скрытые"), HomeTask.Icons, run),
            TaskButton(Loc.Tr("Белые значки…"), HomeTask.BlankIcon, run)]);
        grid.Controls.Add(icons);

        var result = UiTheme.StyleMuted(new Label { AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false }, 0, 0);
        result.AccessibleName = Loc.Tr("Результат обслуживания");
        result.AccessibleRole = AccessibleRole.StatusBar;
        result.Visible = false;
        layout.Controls.Add(result, 0, 2);
        layout.SizeChanged += (_, _) => result.MaximumSize = new Size(Math.Max(1, layout.ClientSize.Width - 32), 0);
        return new WeeklyView(page, quick, standard, result, privacySummary, privacyButton, updates, browserCaches);
    }

    private static Button TaskButton(string text, HomeTask task, Action<HomeTask> run, bool primary = false)
    {
        var button = HomeAction(text, () => run(task), primary);
        button.Name = "Home" + task;
        if (button is WcActionButton pill && primary) pill.IconKind = WcIconKind.Search;
        return button;
    }

    private static TableLayoutPanel CreateQuickCleanupSlot()
    {
        var slot = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg, Margin = Padding.Empty,
        };
        slot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return slot;
    }

    private void SetSimpleCleanupOpen(bool open)
    {
        var slot = open ? _simpleQuickSlot : _maintenanceQuickSlot;
        if (_quickCleanupCard.Parent != slot) slot.Controls.Add(_quickCleanupCard, 0, open ? 1 : 0);
        _simpleCleanupActions.Visible = !open;
        _simpleQuickSlot.Visible = open;
    }

    private void ReturnFromSimpleCleanup()
    {
        if (_busy) return;
        var fromQuick = _simpleQuickSlot.Visible;
        SetSimpleCleanupOpen(false);
        if (fromQuick) _simpleCleanupActions.SelectNextControl(null, true, true, true, false);
    }

    private async Task StartSimpleCleanupAsync()
    {
        if (_busy) return;
        // Carry over the explicit browser-cache choice made on the main card before scanning.
        _syncingBrowserCaches = true;
        try { _quickBrowserCaches.Checked = _homeBrowserCaches.Checked; }
        finally { _syncingBrowserCaches = false; }
        SetSimpleCleanupOpen(true);
        NavigateTo(_pageHome, runEnterHook: false);
        await RunQuickCleanupAsync(clean: false);
    }

    private Panel BuildUpdatesPage()
    {
        var (page, grid, _) = BuildHomeGrid(Loc.Tr("Обновления"),
            Loc.Tr("Сначала проверьте обновления. Установка начнётся только после подтверждения."));
        _pageUpdateCaptions = AddUpdateCards(grid, HandleHomeTask);
        return page;
    }

    private static UpdateCaptions AddUpdateCards(TableLayoutPanel grid, Action<HomeTask> run)
    {
        var apps = HomeCard(Loc.Tr("Программы"), Loc.Tr("WinGet проверит установленные программы."),
            WcIconKind.Apps, false, out var appCaption,
            [TaskButton(Loc.Tr("Проверить обновления программ"), HomeTask.Programs, run)]);
        var drivers = HomeCard(Loc.Tr("Драйверы"), Loc.Tr("Поиск через Windows Update без установки."),
            WcIconKind.Refresh, false, out var driverCaption,
            [TaskButton(Loc.Tr("Проверить обновления драйверов"), HomeTask.Drivers, run)]);
        grid.Controls.Add(HomeCardPair(apps, drivers));
        return new UpdateCaptions(appCaption, driverCaption);
    }

    private void SetUpdateSummary(bool drivers, string message)
    {
        if (IsDisposed || Disposing) return;
        var source = drivers ? "Windows Update" : "WinGet";
        foreach (var view in new[] { _weeklyUpdates, _pageUpdateCaptions })
        {
            var caption = drivers ? view.Drivers : view.Programs;
            caption.Text = $"{source} · {message}";
        }
    }

    internal static bool StackWeeklyCards(int width, int dpi) =>
        width * 96L < 644L * (dpi > 0 ? dpi : 96);

    private static Control HomeCardPair(Control first, Control second)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 2, RowCount = 2, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = UiTheme.Bg, Margin = Padding.Empty,
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        row.Controls.Add(first, 0, 0);
        row.Controls.Add(second, 1, 0);

        // Keep the same controls and tab order on narrow windows and high-DPI monitors.
        bool stacked = false;
        void Arrange()
        {
            bool next = StackWeeklyCards(row.ClientSize.Width, row.DeviceDpi);
            if (stacked == next) return;
            stacked = next;
            row.SuspendLayout();
            row.SetCellPosition(second, next ? new(0, 1) : new(1, 0));
            row.SetColumnSpan(first, next ? 2 : 1);
            row.SetColumnSpan(second, next ? 2 : 1);
            row.ResumeLayout(performLayout: true);
        }
        row.ClientSizeChanged += (_, _) => Arrange();
        row.DpiChangedAfterParent += (_, _) => Arrange();
        return row;
    }

    private static (Panel Page, TableLayoutPanel Grid, TableLayoutPanel Layout) BuildHomeGrid(string title, string description)
    {
        var (layout, page) = MakePage(title, description);
        layout.RowStyles[3].Height = 0;
        var scroll = new Panel { AutoScroll = true, BackColor = UiTheme.Bg };
        UiTheme.ApplyDarkScrollbars(scroll);
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(0, 4, 0, 4), BackColor = UiTheme.Bg,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroll.Controls.Add(grid);
        AddToTlp(layout, scroll, 1);
        return (page, grid, layout);
    }

    private static Button HomeAction(string text, Action action, bool primary = false)
    {
        var button = MakeAction(text, accent: primary);
        button.MinimumSize = new Size(0, 36);
        button.Click += (_, _) => action();
        return button;
    }

    private static Control HomeCard(string title, string copy, WcIconKind icon, bool featured,
        out Label caption, Control[] buttons, Control? extraOption = null)
    {
        var surface = new WcSurfaceCard
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            AccessibleRole = AccessibleRole.Grouping, AccessibleName = title,
            Padding = featured ? new Padding(20, 16, 20, 14) : new Padding(14, 11, 14, 9),
            Margin = new Padding(3, 0, 5, 8), BackColor = featured ? UiTheme.Ink : UiTheme.Panel,
            BorderColor = featured ? UiTheme.Ink : UiTheme.SubtleBorder,
        };
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, BackColor = surface.BackColor, Margin = Padding.Empty,
        };
        var leading = featured ? 58 : 43;
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, leading));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var glyph = new PictureBox
        {
            Size = featured ? new Size(44, 44) : new Size(32, 32),
            Margin = new Padding(1, 2, 0, 0),
        };
        glyph.Paint += (_, e) =>
        {
            e.Graphics.Clear(surface.BackColor);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var color = featured ? UiTheme.Mint : UiTheme.Accent;
            UiTheme.FillRoundedRect(e.Graphics, glyph.ClientRectangle, 8, Color.FromArgb(26, color));
            var inset = glyph.LogicalToDeviceUnits(featured ? 8 : 6);
            WcIcons.Draw(e.Graphics, icon, Rectangle.Inflate(glyph.ClientRectangle, -inset, -inset), color);
        };
        var heading = new Label
        {
            Text = title, Font = featured ? UiTheme.Title : UiTheme.SectionHeading,
            ForeColor = featured ? UiTheme.InkText : UiTheme.Text, AutoSize = true, UseMnemonic = false,
            Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 3),
        };
        var description = new Label
        {
            Text = copy, Font = UiTheme.Body, ForeColor = featured ? UiTheme.InkMuted : UiTheme.Muted,
            AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false, Margin = new Padding(0, 0, 0, 6),
        };
        caption = description;
        var actions = MakeButtonRow(buttons);
        actions.WrapContents = true;
        actions.BackColor = surface.BackColor;
        actions.Margin = new Padding(0, 2, 0, 0);
        body.Controls.Add(glyph, 0, 0);
        body.SetRowSpan(glyph, 2);
        body.Controls.Add(heading, 1, 0);
        body.Controls.Add(description, 1, 1);
        var nextRow = 2;
        if (extraOption is not null)
        {
            body.Controls.Add(extraOption, 1, nextRow);
            nextRow++;
        }
        body.Controls.Add(actions, 0, nextRow);
        body.SetColumnSpan(actions, 2);
        if (featured)
        {
            body.ColumnCount = 3;
            body.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            buttons[0].MinimumSize = new Size(180, 44);
        }
        var inline = false;
        void FitCard()
        {
            var available = Math.Max(1, body.ClientSize.Width);
            bool next = featured && !StackWeeklyCards(available, body.DeviceDpi);
            if (inline != next)
            {
                inline = next;
                body.SuspendLayout();
                body.SetColumnSpan(actions, inline ? 1 : 3);
                body.SetRowSpan(actions, inline ? nextRow : 1);
                body.SetCellPosition(actions, inline ? new(2, 0) : new(0, nextRow));
                actions.Dock = inline ? DockStyle.None : DockStyle.Fill;
                actions.Anchor = inline ? AnchorStyles.Right : AnchorStyles.Top | AnchorStyles.Left;
                body.ResumeLayout(performLayout: true);
            }
            var trailing = inline ? buttons[0].PreferredSize.Width + buttons[0].Margin.Horizontal + body.LogicalToDeviceUnits(16) : 0;
            var textSize = new Size(Math.Max(1, available - body.LogicalToDeviceUnits(leading) - trailing), 0);
            heading.MaximumSize = textSize;
            description.MaximumSize = textSize;
            if (extraOption is not null) extraOption.MaximumSize = textSize;
            actions.MaximumSize = new Size(available, 0);
        }
        body.ClientSizeChanged += (_, _) => FitCard();
        body.DpiChangedAfterParent += (_, _) => FitCard();
        surface.Controls.Add(body);
        return surface;
    }

    private async Task<BrokerResult?> RunHomeBrokerAsync(params BrokerJobRunner.JobRequest[] jobs)
    {
        if (_busy) return null;
        _busy = true;
        BeginOperationUi();
        try { return await Task.Run(() => RunBroker(jobs)); }
        catch (Exception ex)
        {
            SetHomeResult(ex.Message);
            return null;
        }
        finally
        {
            _busy = false;
            if (!IsDisposed) EndOperationUi();
        }
    }

    private void SetHomeResult(string? text)
    {
        if (IsDisposed || _homeResult is null) return;
        _homeResult.Text = text ?? string.Empty;
        _homeResult.Visible = !string.IsNullOrWhiteSpace(text);
    }

    private bool ConfirmHomeAction(string text) => MessageBox.Show(this, text, Text,
        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private async Task RunSystemCheckAsync(bool deep)
    {
        if (_busy) return;
        var exclusions = _settings.Exclusions.ToArray();
        var includeBrowserCaches = _quickBrowserCaches.Checked;
        _busy = true;
        SetHomeResult(Loc.Tr("Проверяем состояние компьютера…"));
        var openCleanup = false;
        try
        {
            var (report, canClean) = await Task.Run(() =>
            {
                var volumes = StorageVolume.ReadLocal();
                var reboot = PendingReboot.Read();
                var lines = HardwareInfo.ToSummaryLines(HardwareInfo.Read()).ToList();
                lines.AddRange(volumes.Select(v => Loc.Tr($"Диск {v.Letter} · свободно {Mb(v.FreeBytes)} из {Mb(v.TotalBytes)}")));
                lines.Add(reboot.Pending ? Loc.Tr("Windows ожидает перезагрузку.") : Loc.Tr("Windows не сообщает о необходимости перезагрузки."));
                if (deep)
                {
                    var defender = SystemStatusService.DefenderRealtimeBit();
                    lines.Add(Loc.Tr($"Защита Microsoft Defender: {SystemStatusService.OnOffText(defender)}"));
                }
                var rules = SelectQuickCleanupRules(_cleanRules, includeBrowserCaches);
                var scan = _quickCleaner.Analyze(rules, exclusions);
                lines.Add(includeBrowserCaches ? Loc.Tr($"Временные файлы и кэш: {Mb(scan.TotalBytes)}.")
                    : Loc.Tr($"Временные файлы пользователя: {Mb(scan.TotalBytes)}."));
                if (deep) lines.Add(Loc.Tr("Причина возможного замедления не установлена. Это проверка места и состояния системы."));
                return (string.Join(Environment.NewLine, lines), scan.Items.Count > 0);
            });
            if (!IsDisposed && canClean)
                openCleanup = ConfirmHomeAction(report + Environment.NewLine + Environment.NewLine
                    + Loc.Tr("Открыть обычную очистку?"));
            else if (!IsDisposed)
                MessageBox.Show(this, report, Loc.Tr("Проверка системы"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { SetHomeResult(ex.Message); }
        finally { _busy = false; }
        if (IsDisposed) return;
        if (_homeResult.Text == Loc.Tr("Проверяем состояние компьютера…")) SetHomeResult(null);
        if (!openCleanup) return;
        await StartSimpleCleanupAsync();
    }

    internal static void SetPrivacyCaptions(Button button, Label summary, bool hasSession)
    {
        // A saved session is evidence of a previous request, not the live Windows policy.
        summary.Text = hasSession
            ? Loc.Tr("Настройки диагностики менялись в OptiBox. Можно запросить возврат.")
            : Loc.Tr("Можно ограничить отправку данных диагностики в Microsoft.");
        button.Text = hasSession ? Loc.Tr("Вернуть как было") : Loc.Tr("Настроить диагностику");
    }

    private async Task RunPrivacyProfileAsync()
    {
        if (_busy) return;
        const string profileEntryId = "privacy.telemetry.required-only";
        var session = _settings.PrivacyProfileSession;
        const string diagnosticPolicy = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\DataCollection";
        if (session is { } selectedSession)
        {
            try
            {
                if (!_engine.Journal.TryLoadSessionForDisplay(selectedSession, out var entries, out _)
                    || entries.Count == 0 || entries.Any(entry => entry.CatalogEntryId != profileEntryId))
                {
                    SetHomeResult(Loc.Tr("Сессия профиля приватности недоступна. Проверьте журнал."));
                    return;
                }
            }
            catch (Exception ex)
            {
                SetHomeResult(ex.Message);
                return;
            }
        }
        if (!session.HasValue && RegistryService.ReadValue(diagnosticPolicy, "AllowTelemetry")?.Raw is 0 or 1)
        {
            SetHomeResult(Loc.Tr("Необязательная диагностика уже ограничена."));
            return;
        }
        if (!ConfirmHomeAction(session.HasValue
            ? Loc.Tr("Вернуть настройки диагностики к состоянию до применения профиля?")
            : Loc.Tr("Ограничить сбор данных Windows уровнем обязательной диагностики?"))) return;
        var job = session is { } id
            ? new BrokerJobRunner.JobRequest(WcCapability.RevertSession, JsonSerializer.Serialize(new BrokerJobs.RevertSessionPayload(id)))
            : new BrokerJobRunner.JobRequest(WcCapability.ApplyCatalogBatch,
                JsonSerializer.Serialize(new BrokerJobs.ApplyBatchPayload([profileEntryId])));
        var result = await RunHomeBrokerAsync(job);
        if (result is null || IsDisposed) return;
        if (!result.Ok && result.ResultJson is null)
        {
            SetHomeResult(result.Error);
            return;
        }
        if (session.HasValue)
        {
            var revert = BrokerResponse.Parse<BrokerJobs.RevertResultDto>(result.ResultJson);
            if (revert is null) { SetHomeResult(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
            var restored = result.Ok && revert.Items.Length > 0 && revert.Items.All(i => i.Outcome is "Restored" or "AlreadyRestored");
            if (restored) _settings.PrivacyProfileSession = null;
            SetHomeResult(restored ? Loc.Tr("Настройки диагностики восстановлены.")
                : Loc.Tr("Настройки восстановлены частично. Подробности в журнале."));
        }
        else
        {
            var applied = BrokerResponse.Parse<BrokerJobs.ApplyBatchResultDto>(result.ResultJson);
            if (applied is null) { SetHomeResult(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
            if (applied.SessionId != Guid.Empty && applied.Entries.Any(entry => entry.Applied > 0))
                _settings.PrivacyProfileSession = applied.SessionId;
            SetHomeResult(applied.Entries.Length == 1 && applied.Entries.All(e => e.Failed + e.Refused + e.NotApplicable == 0)
                ? Loc.Tr("Настроен уровень обязательной диагностики Windows.")
                : applied.JournalNote ?? result.Error ?? Loc.Tr("Проверьте результат применения в журнале."));
        }
        SaveSettings();
        SetPrivacyCaptions(_privacyProfileButton, _privacySummary, _settings.PrivacyProfileSession.HasValue);
    }
}
