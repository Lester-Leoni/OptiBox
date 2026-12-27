using System.Text.Json;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Platform;

namespace Wc.App;

public sealed partial class MainForm
{
    private readonly TextBox _logMaint = UiTheme.StyleLog(new TextBox());
    private readonly Label _maintStatus = UiTheme.StyleMuted(new Label { AutoSize = true, UseMnemonic = false }, 0, 0);
    private readonly WcCheckBox _chkMaintBasic = new();
    private readonly WcCheckBox _chkMaintDeep = new();
    private readonly WcCheckBox _chkMaintBin = new();
    private readonly WcCheckBox _chkMaintDns = new();

    private static readonly string[] BasicSystemRuleIds =
    [
        "clean.system.user-temp",
        "clean.system.windows-temp",
        "clean.system.crashdumps",
        "clean.system.d3dscache",
        "clean.system.gpu-amd",
        "clean.system.gpu-nvidia",
    ];

    private static readonly string[] UpdateCacheRuleIds =
    [
        "clean.system.wu-cache",
        "clean.system.do-cache",
    ];

    private string[] FilterKnownRuleIds(IEnumerable<string> ids)
    {
        var known = _cleanRules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        return ids.Where(known.Contains).Distinct(StringComparer.Ordinal).ToArray();
    }

    private string[] GetBrowserRuleIds() =>
        _cleanRules.Where(r => string.Equals(r.Group, "Браузеры", StringComparison.Ordinal))
            .Select(r => r.Id).ToArray();

    // The standalone deep module is explicitly described as basic + extras.
    // The separately selectable package stages, on the other hand, are additive.
    internal static string[] MaintenanceRuleIds(bool basic, bool deep, IEnumerable<string> browserRuleIds)
    {
        var ids = new List<string>();
        if (basic) ids.AddRange(BasicSystemRuleIds);
        if (deep) { ids.AddRange(UpdateCacheRuleIds); ids.AddRange(browserRuleIds); }
        return ids.Distinct(StringComparer.Ordinal).ToArray();
    }

    private string[] GetDeepCleanRuleIds() =>
        FilterKnownRuleIds(MaintenanceRuleIds(true, true, GetBrowserRuleIds()));

    private Panel BuildMaintenancePage()
    {
        var (tlp, page) = MakePage(Loc.Tr("Очистка компьютера"),
            Loc.Tr("Удалите временные файлы и кэш, чтобы освободить место."));
        var scrollHost = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = UiTheme.Bg };
        UiTheme.ApplyDarkScrollbars(scrollHost);
        var host = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg,
            Margin = Padding.Empty,
        };
        host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _quickCleanupCard = BuildQuickCleanupCard();
        _maintenanceQuickSlot = CreateQuickCleanupSlot();
        _maintenanceQuickSlot.Controls.Add(_quickCleanupCard, 0, 0);
        host.Controls.Add(_maintenanceQuickSlot);
        var expand = MakeAction(Loc.Tr("Расширенные инструменты"), accent: false, WcIconKind.Maintenance);
        _advancedMaintenanceButton = expand;
        expand.Anchor = AnchorStyles.Left;
        host.Controls.Add(expand);

        var tools = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Bg,
            Margin = new Padding(0, 8, 0, 0),
            Visible = false,
        };
        _advancedMaintenanceTools = tools;
        tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        tools.Controls.Add(BuildOneClickMaintenanceCard());
        tools.Controls.Add(_maintStatus);
        tools.ClientSizeChanged += (_, _) => _maintStatus.MaximumSize = new Size(Math.Max(120, tools.ClientSize.Width - 18), 0);
        expand.Click += (_, _) =>
        {
            tools.Visible = !tools.Visible;
            expand.Text = tools.Visible ? Loc.Tr("Скрыть расширенные инструменты") : Loc.Tr("Расширенные инструменты");
            scrollHost.AutoScrollPosition = tools.Visible ? new Point(0, expand.Top) : Point.Empty;
        };

        var basicIds = FilterKnownRuleIds(BasicSystemRuleIds);
        var deepIds = GetDeepCleanRuleIds();
        var browserIds = GetBrowserRuleIds();

        var moduleCards = new Control[]
        {
            MakeMaintenanceModuleRow(
                WcIconKind.Clean,
                UiTheme.Accent,
                Loc.Tr("Очистка (базовая)"),
                Loc.Tr("Временные файлы пользователя и Windows, дампы сбоев CrashDumps, кэши шейдеров Direct3D / AMD / NVIDIA."),
                [
                    (Loc.Tr("ПРОСМОТР"), false, WcIconKind.Search, () => PreviewMaintenanceRules(basicIds, Loc.Tr("базовая очистка"))),
                    (Loc.Tr("План и очистка"), true, WcIconKind.Play, () => ConfirmThenRun(
                        Loc.Tr("Показать план базовой очистки? Удаление потребует отдельного подтверждения."),
                        () => RunRuleCleanupPackage(basicIds, withWinSxS: false, Loc.Tr("базовая очистка")))),
                ]),
            MakeMaintenanceModuleRow(
                WcIconKind.DeepClean,
                UiTheme.Warning,
                Loc.Tr("Глубокая очистка"),
                Loc.Tr("Базовая очистка + кэши обновлений Windows Update и Delivery Optimization + кэши браузеров + сжатие WinSxS (DISM)."),
                [
                    (Loc.Tr("ПРОСМОТР КЭШЕЙ"), false, WcIconKind.Search, () => PreviewMaintenanceRules(deepIds, Loc.Tr("глубокая очистка"))),
                    (Loc.Tr("План и очистка"), true, WcIconKind.Play, () => ConfirmThenRun(
                        Loc.Tr("Показать план глубокой очистки? После подтверждения будут проверены точка восстановления и удаляемые файлы, затем запустится очистка WinSxS."),
                        () => RunRuleCleanupPackage(deepIds, withWinSxS: true, Loc.Tr("глубокая очистка")))),
                ]),
            MakeMaintenanceModuleRow(
                WcIconKind.Browser,
                UiTheme.Accent,
                Loc.Tr("Кэши браузеров"),
                Loc.Tr("Chrome, Edge, Яндекс, Brave, Vivaldi, Opera, Firefox — только одноразовый кэш. Куки, история, пароли и открытые браузеры не затрагиваются."),
                [
                    (Loc.Tr("ПРОСМОТР"), false, WcIconKind.Search, () => PreviewMaintenanceRules(browserIds, Loc.Tr("кэши браузеров"))),
                    (Loc.Tr("План и очистка"), false, WcIconKind.Clean, () => ConfirmThenRun(
                        Loc.Tr("Показать план очистки кэшей браузеров? Удаление потребует отдельного подтверждения."),
                        () => RunRuleCleanupPackage(browserIds, withWinSxS: false, Loc.Tr("кэши браузеров")))),
                ]),
            MakeMaintenanceModuleRow(
                WcIconKind.WinSxS,
                UiTheme.Muted,
                Loc.Tr("Хранилище компонентов WinSxS (DISM)"),
                Loc.Tr("Системная очистка устаревших резервных копий обновлений Windows (/StartComponentCleanup)."),
                [
                    (Loc.Tr("ОЧИСТИТЬ"), false, WcIconKind.WinSxS, () => ConfirmThenRun(
                        Loc.Tr("Запустить сжатие хранилища компонентов WinSxS (DISM)? Операция может занять 1–3 минуты."),
                        RunStandaloneComponentCleanup)),
                ]),
            MakeMaintenanceModuleRow(
                WcIconKind.RecycleBin,
                UiTheme.Danger,
                Loc.Tr("Корзина Windows"),
                Loc.Tr("Безвозвратная очистка корзины на всех подключённых дисках."),
                [
                    (Loc.Tr("ОЧИСТИТЬ"), false, WcIconKind.RecycleBin, () => ConfirmThenRun(
                        BuildEmptyRecycleBinConfirm(),
                        () => EmptyRecycleBinToLog(LogMaint))),
                ]),
            MakeMaintenanceModuleRow(
                WcIconKind.NetworkDns,
                UiTheme.Success,
                Loc.Tr("Сетевой кэш DNS"),
                Loc.Tr("Сброс локальной таблицы DNS-преобразования (ipconfig /flushdns) без изменения настроек сети."),
                [
                    (Loc.Tr("СБРОСИТЬ"), false, WcIconKind.NetworkDns, () => ConfirmThenRun(
                        Loc.Tr("Сбросить системный кэш DNS (один запрос UAC)?"),
                        RunStandaloneDnsFlush)),
                ]),
        };

        foreach (var card in moduleCards)
        {
            card.Dock = DockStyle.Fill;
            tools.Controls.Add(card);
        }

        var logToggle = MakeAction(Loc.Tr("Журнал обслуживания"), accent: false, WcIconKind.Journal);
        logToggle.Anchor = AnchorStyles.Left;
        tools.Controls.Add(logToggle);
        var logOpen = false;
        _logMaint.Visible = false;
        logToggle.Click += (_, _) =>
        {
            logOpen = !logOpen;
            _logMaint.Visible = logOpen;
            logToggle.Text = logOpen ? Loc.Tr("Скрыть журнал обслуживания") : Loc.Tr("Журнал обслуживания");
        };
        _logMaint.Height = 122;
        _logMaint.Dock = DockStyle.Fill;
        tools.Controls.Add(_logMaint);
        host.Controls.Add(tools);
        scrollHost.Controls.Add(host);
        tlp.RowStyles[3].Height = 0;
        AddToTlp(tlp, scrollHost, 1);
        return page;
    }

    private Control BuildOneClickMaintenanceCard()
    {
        var card = new WcSurfaceCard
        {
            Dock = DockStyle.Fill,
            LeftAccentColor = UiTheme.Accent,
            BorderColor = Color.FromArgb(80, UiTheme.Accent),
            BackColor = UiTheme.Panel,
            Padding = new Padding(18, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 8),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var title = new Label
        {
            Text = Loc.Tr("Выбор этапов обслуживания"),
            Font = UiTheme.SectionHeading,
            ForeColor = UiTheme.Text,
            AutoSize = true,
            UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 3),
        };
        var sub = new Label
        {
            Text = Loc.Tr("Очистка в этом блоке удаляет файлы мимо корзины. Windows запросит права администратора."),
            Font = UiTheme.Small,
            ForeColor = UiTheme.Muted,
            AutoSize = true,
            UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 8),
        };
        grid.Controls.Add(title);
        grid.Controls.Add(sub);
        _chkMaintBasic.Text = Loc.Tr("Базовая очистка");
        _chkMaintDeep.Text = Loc.Tr("Глубокая очистка (WU + браузеры + WinSxS)");
        _chkMaintBin.Text = Loc.Tr("Корзина");
        _chkMaintDns.Text = Loc.Tr("Сброс DNS");
        foreach (var ch in new[] { _chkMaintBasic, _chkMaintDeep, _chkMaintBin, _chkMaintDns })
        {
            ch.ForeColor = UiTheme.Text;
            ch.AutoSize = true;
            ch.Margin = new Padding(0, 2, 0, 2);
            grid.Controls.Add(ch);
        }

        var btnAll = MakeAction(Loc.Tr("Запустить выбранные этапы"), accent: true, icon: WcIconKind.Maintenance);
        btnAll.MinimumSize = new Size(190, 42);
        btnAll.Anchor = AnchorStyles.Left;
        btnAll.Margin = new Padding(0, 9, 0, 4);
        btnAll.Enabled = false;
        btnAll.Click += (_, _) => ConfirmAndRunOneClickMaintenance();
        foreach (var ch in new[] { _chkMaintBasic, _chkMaintDeep, _chkMaintBin, _chkMaintDns })
            ch.CheckedChanged += (_, _) => btnAll.Enabled =
                _chkMaintBasic.Checked || _chkMaintDeep.Checked || _chkMaintBin.Checked || _chkMaintDns.Checked;
        grid.Controls.Add(btnAll);

        card.Controls.Add(grid);
        card.SizeChanged += (_, _) =>
        {
            sub.MaximumSize = new Size(Math.Max(120, card.ClientSize.Width - card.Padding.Horizontal), 0);
        };
        return card;
    }

    private Control MakeMaintenanceModuleRow(
        WcIconKind icon,
        Color iconColor,
        string title,
        string description,
        IReadOnlyList<(string Text, bool Accent, WcIconKind Icon, Action Click)> buttons)
    {
        var rowCard = new WcSurfaceCard
        {
            LeftAccentColor = iconColor,
            BackColor = UiTheme.Panel,
            Padding = new Padding(14, 8, 12, 8),
            Margin = new Padding(2, 0, 2, 6),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(400, 58),
        };

        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Panel,
            Margin = Padding.Empty,
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 42));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var iconBox = new PictureBox
        {
            Size = new Size(34, 34),
            Margin = new Padding(2, 2, 4, 0),
            BackColor = UiTheme.Panel,
        };
        iconBox.Paint += (_, e) =>
        {
            var tone = UiTheme.CurrentColor(iconColor);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            UiTheme.FillRoundedRect(e.Graphics, new Rectangle(0, 0, iconBox.Width, iconBox.Height), 8,
                Color.FromArgb(26, tone));
            WcIcons.Draw(e.Graphics, icon, new Rectangle(7, 7, 20, 20), tone);
        };
        row.Controls.Add(iconBox, 0, 0);

        var textCol = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            BackColor = UiTheme.Panel,
            Margin = new Padding(4, 0, 12, 0),
        };
        var lblTitle = new Label
        {
            Text = title,
            Font = UiTheme.BodyBold,
            ForeColor = UiTheme.Text,
            UseMnemonic = false,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 2),
        };
        var lblDesc = new Label
        {
            Text = description,
            Font = UiTheme.Small,
            ForeColor = UiTheme.Muted,
            UseMnemonic = false,
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            Margin = Padding.Empty,
        };
        textCol.Controls.Add(lblTitle);
        textCol.Controls.Add(lblDesc);
        row.Controls.Add(textCol, 1, 0);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = UiTheme.Panel,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 2, 0, 0),
        };
        foreach (var (bText, bAccent, bIcon, bClick) in buttons)
        {
            var btn = MakeAction(bText, bAccent, bIcon);
            btn.MinimumSize = new Size(124, 34);
            btn.Margin = new Padding(6, 0, 0, 0);
            btn.Click += (_, _) => bClick();
            actions.Controls.Add(btn);
        }
        row.Controls.Add(actions, 2, 0);

        rowCard.Controls.Add(row);
        rowCard.SizeChanged += (_, _) =>
        {
            var reserved = 84 + actions.Width;
            lblDesc.MaximumSize = new Size(Math.Max(220, rowCard.ClientSize.Width - reserved), 0);
        };
        return rowCard;
    }

    private void ConfirmAndRunOneClickMaintenance()
    {
        var (doBasic, doDeep, doBin, doDns) = OnUi(() =>
            (_chkMaintBasic.Checked, _chkMaintDeep.Checked, _chkMaintBin.Checked, _chkMaintDns.Checked));

        if (!doBasic && !doDeep && !doBin && !doDns)
        {
            LogMaint(Loc.Tr("Ни один этап обслуживания не отмечен."));
            return;
        }

        var parts = new List<string>();
        if (doBasic) parts.Add(Loc.Tr("базовая очистка (Temp, дампы, шейдеры)"));
        if (doDeep) parts.Add(Loc.Tr("глубокая очистка (WU/DO, браузеры, WinSxS)"));
        if (doBin) parts.Add(Loc.Tr("очистка корзины"));
        if (doDns) parts.Add(Loc.Tr("сброс кэша DNS"));

        var needsRestorePoint = doBasic || doDeep;
        var question = (needsRestorePoint
                ? Loc.Tr("Перед удалением вы увидите план файлов. После вашего подтверждения Windows должна подтвердить точку восстановления.\n\n")
                : "")
            + Loc.Tr("Будут выполнены этапы:") + "\n • " + string.Join("\n • ", parts)
            + "\n\n" + Loc.Tr("Запустить комплексное обслуживание?");

        ConfirmThenRun(question, () => RunOneClickMaintenance(doBasic, doDeep, doBin, doDns));
    }

    private void RunOneClickMaintenance(bool doBasic, bool doDeep, bool doBin, bool doDns)
    {
        var ruleIds = FilterKnownRuleIds(MaintenanceRuleIds(doBasic, doDeep, GetBrowserRuleIds()));
        if ((doBasic || doDeep) && ruleIds.Length == 0)
        {
            LogMaint(Loc.Tr("Подходящие правила не найдены в каталоге."));
            return;
        }
        RunReviewedMaintenance(ruleIds, doDeep, doBin, doDns, Loc.Tr("комплексное обслуживание"), LogMaint);
    }

    // Only a modal review of the scanned plan can produce this object. Rules and exclusions
    // are snapshots, not live preferences or a fresh "same session" scan in the execute batch.
    private sealed record ReviewedMaintenancePlan(Guid SessionId, string[] RuleIds, string[] Exclusions, int ItemCount);

    private bool ReviewMaintenanceFiles(string[] requestedRules, string label, Action<string> log,
        out ReviewedMaintenancePlan? reviewed)
    {
        reviewed = null;
        var rules = requestedRules.ToArray();
        var exclusions = OnUi(() => _settings.Exclusions.ToArray());
        if (exclusions is null) return false; // owner closed
        log(Loc.Tr($"Сканирование «{label}» ({rules.Length} правил)..."));
        var scan = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.CleanAnalyze,
            JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(rules, exclusions))));
        if (!scan.Ok || scan.Cancelled || string.IsNullOrEmpty(scan.ResultJson))
        {
            log(Loc.Tr($"[ОТКАЗ] {scan.Error ?? Loc.Tr("Проверка остановлена.")}"));
            return false;
        }
        var dto = BrokerResponse.Parse<BrokerJobs.CleanAnalyzeResultDto>(scan.ResultJson);
        if (dto is null || dto.Cancelled)
        {
            log(Loc.Tr("Проверка остановлена."));
            return false;
        }
        if (!OnUi(() => exclusions.SequenceEqual(_settings.Exclusions, StringComparer.OrdinalIgnoreCase)))
        {
            log(Loc.Tr("Исключения изменились. Запустите проверку ещё раз."));
            return false;
        }
        if (dto.ItemCount == 0)
        {
            log(Loc.Tr("Файлов для очистки не найдено"));
            return true; // no deletion job; remaining explicitly selected stages are separate
        }
        if (dto.SessionId == Guid.Empty || dto.ItemsPreview is not { Length: > 0 })
        {
            log(Loc.Tr("Запустите проверку ещё раз."));
            return false;
        }
        var consent = OnUi<Guid?>(() =>
        {
            var waiting = UseWaitCursor;
            UseWaitCursor = false;
            try
            {
                using var dlg = new CleanPreviewDialog(dto, allowConfirm: true);
                return dlg.ShowDialog(this) == DialogResult.OK ? dlg.ConfirmedSessionId : null;
            }
            finally { if (!IsDisposed && !Disposing) UseWaitCursor = waiting; }
        });
        if (consent != dto.SessionId)
        {
            log(Loc.Tr("План очистки не подтверждён. Удаление не выполнялось."));
            return false;
        }
        var elevated = GetElevatedRiskCleanRules(rules, _cleanRules);
        if (elevated.Length > 0 && !OnUi(() => ConfirmHomeAction(FormatElevatedRiskCleanWarning(elevated, permanent: true))))
        {
            log(Loc.Tr("План очистки не подтверждён. Удаление не выполнялось."));
            return false;
        }
        reviewed = new ReviewedMaintenancePlan(consent.Value, rules, exclusions, dto.ItemCount);
        return true;
    }

    internal static bool CleanReceiptCompleted(BrokerJobs.CleanExecuteResultDto? receipt) =>
        receipt is { Deleted: > 0, Failed: 0, Cancelled: 0 };

    private static T? MaintenanceReceipt<T>(BrokerResult result, int index) where T : class =>
        index >= 0 && index < result.AllResults.Count && result.AllResults[index] is { } json
            ? JsonSerializer.Deserialize<T>(json) : null;

    // Called on an unelevated worker thread. The broker only sees file cleanup after a
    // positive file-plan review. Bin cleanup always stays in the interactive user's process.
    private void RunReviewedMaintenance(string[] ruleIds, bool withWinSxS, bool emptyBin, bool flushDns,
        string label, Action<string> log, bool detailedLog = true)
    {
        ReviewedMaintenancePlan? plan = null;
        if (ruleIds.Length > 0)
        {
            if (!ReviewMaintenanceFiles(ruleIds, label, log, out plan)) return;
            if (plan is null && (withWinSxS || emptyBin || flushDns) &&
                !OnUi(() => ConfirmHomeAction(Loc.Tr("План файлов пуст. Выполнить остальные выбранные этапы?")))) return;
        }

        var jobs = new List<BrokerJobRunner.JobRequest>();
        var cleanIdx = -1;
        var dismIdx = -1;
        var dnsIdx = -1;
        if (plan is not null)
        {
            if (!OnUi(() => plan.Exclusions.SequenceEqual(_settings.Exclusions, StringComparer.OrdinalIgnoreCase)))
            {
                log(Loc.Tr("Исключения изменились. Запустите проверку ещё раз."));
                return;
            }
            jobs.Add(new(WcCapability.CreateRestorePoint, "{}"));
            cleanIdx = jobs.Count;
            jobs.Add(new(WcCapability.CleanExecute, JsonSerializer.Serialize(
                new BrokerJobs.CleanExecutePayload(plan.RuleIds, "Permanent", plan.SessionId, plan.Exclusions,
                    IncludeFullPathsInAudit: _settings.IncludeFullPathsInAudit, ExpectedItemCount: plan.ItemCount))));
        }
        if (withWinSxS) { dismIdx = jobs.Count; jobs.Add(new(WcCapability.ComponentCleanup, "{}")); }
        if (flushDns) { dnsIdx = jobs.Count; jobs.Add(new(WcCapability.FlushDns, "{}")); }

        var anyCompleted = false;
        if (jobs.Count > 0)
        {
            var result = RunBroker(jobs.ToArray());
            var allCompleted = result.Ok && !result.Cancelled;
            if (cleanIdx >= 0)
            {
                var rp = MaintenanceReceipt<BrokerJobs.RestorePointResultDto>(result, 0);
                if (rp is not null && detailedLog)
                    log(Loc.Tr($"Точка восстановления: {rp.Result} ({rp.Detail})."));
                var clean = MaintenanceReceipt<BrokerJobs.CleanExecuteResultDto>(result, cleanIdx);
                if (clean is not null)
                {
                    if (detailedLog) LogCleanReceiptTo(log, clean, permanent: true);
                    else log(Loc.Tr($"Удалено файлов: {clean.Deleted} · {Mb(clean.FreedBytes)} · пропущено: {clean.Skipped} · ошибки: {clean.Failed}"));
                }
                bool completed = CleanReceiptCompleted(clean);
                anyCompleted |= completed;
                allCompleted &= (rp?.Result is "created (verified)" or "fresh (existing)") && completed;
            }
            void ReadSimpleStage(int index, string stage)
            {
                if (index < 0) return;
                var dto = MaintenanceReceipt<BrokerJobs.SimpleResultDto>(result, index);
                if (dto is not null) log($"{stage}: {dto.Detail}");
                anyCompleted |= dto?.Ok == true;
                allCompleted &= dto?.Ok == true;
            }
            ReadSimpleStage(dismIdx, "WinSxS");
            ReadSimpleStage(dnsIdx, "DNS");
            if (!allCompleted)
            {
                if (!result.Ok || result.Cancelled)
                    log(Loc.Tr($"[ОТКАЗ] {result.Error}"));
                if (emptyBin) log(Loc.Tr("Корзина не очищалась: предыдущий этап не подтверждён."));
                else if (detailedLog) log(Loc.Tr("Выполнение не подтверждено по всем выбранным этапам."));
                return; // no success reminder on a missing, cancelled, failed, or all-skipped receipt
            }
        }
        if (emptyBin)
        {
            if (!EmptyCurrentUserBin(log)) return;
            anyCompleted = true;
        }
        if (anyCompleted) NoteMaintenanceDone(label);
    }

    private void PreviewMaintenanceRules(string[] ruleIds, string label)
    {
        if (ruleIds.Length == 0) { LogMaint(Loc.Tr("Подходящие правила не найдены в каталоге.")); return; }
        ConfirmThenRun(Loc.Tr($"Просканировать «{label}» ({ruleIds.Length} правил) и показать список файлов? (только чтение, один UAC)"), () =>
        {
            LogMaint(Loc.Tr($"Сканирование «{label}» ({ruleIds.Length} правил)..."));
            var exclusions = OnUi(() => _settings.Exclusions.ToArray());
            if (exclusions is null) return;
            var payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds, exclusions));
            var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.CleanAnalyze, payload));
            if (!result.Ok && !(result.Cancelled && result.ResultJson is not null))
            {
                LogMaint(Loc.Tr($"[ОТКАЗ] {result.Error}"));
                return;
            }
            var dto = BrokerResponse.Parse<BrokerJobs.CleanAnalyzeResultDto>(result.ResultJson);
            if (dto is null)
            {
                LogMaint(Loc.Tr("[ОШИБКА] ответ агента не разобран."));
                return;
            }
            LogMaint(Loc.Tr($"Найдено файлов: {dto.ItemCount}, можно освободить: {Mb(dto.TotalBytes)}."));
            foreach (var t in (dto.RuleTotals ?? []).Take(12))
                LogMaint(Loc.Tr($"   {Mb(t.Bytes),10}  {CatalogText.Title(t.RuleId, t.Title)} ({t.Files} файлов)"));
            OnUi(() =>
            {
                if (dto.ItemCount > 0)
                {
                    using var dlg = new CleanPreviewDialog(dto);
                    dlg.ShowDialog(this);
                }
                return 0;
            });
        });
    }

    private void RunRuleCleanupPackage(string[] ruleIds, bool withWinSxS, string label)
    {
        if (ruleIds.Length == 0) { LogMaint(Loc.Tr("Подходящие правила не найдены в каталоге.")); return; }
        RunReviewedMaintenance(ruleIds, withWinSxS, emptyBin: false, flushDns: false, label, LogMaint);
    }

    private void RunStandaloneComponentCleanup()
    {
        LogMaint(Loc.Tr("Сжатие хранилища WinSxS (DISM) через брокер..."));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.ComponentCleanup, "{}"));
        if (!result.HasResultReceipt) { LogMaint(Loc.Tr($"[ОТКАЗ] {result.Error}")); return; }
        var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(result.ResultJson);
        if (dto is null) { LogMaint(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        LogMaint(dto.Detail);
        if (dto.Ok) NoteMaintenanceDone(Loc.Tr("сжатие WinSxS"));
    }

    private void RunStandaloneDnsFlush()
    {
        LogMaint(Loc.Tr("Сброс кэша DNS через брокер..."));
        var result = RunBroker(new BrokerJobRunner.JobRequest(WcCapability.FlushDns, "{}"));
        if (!result.Ok) { LogMaint(Loc.Tr($"[ОТКАЗ] {result.Error}")); return; }
        var dto = BrokerResponse.Parse<BrokerJobs.SimpleResultDto>(result.ResultJson);
        if (dto is null) { LogMaint(Loc.Tr("[ОШИБКА] ответ агента не разобран.")); return; }
        LogMaint(dto.Detail);
        if (dto.Ok) NoteMaintenanceDone(Loc.Tr("сброс DNS"));
    }

    private static bool EmptyCurrentUserBin(Action<string> log)
    {
        // The caller already confirmed emptying their own bin on every drive.
        // SHEmptyRecycleBin uses the process identity; never send it through UAC.
        bool ok = SafeDeleter.EmptyRecycleBin();
        log(ok ? Loc.Tr("Корзина очищена.") : Loc.Tr("Windows не подтвердила очистку корзины."));
        return ok;
    }

    internal static string FormatEmptyRecycleBinConfirm(bool queryOk, long items, long bytes)
    {
        var binStats = queryOk
            ? Loc.Tr($"Сейчас в корзине: {items:N0} файлов ({ByteSize.Format(bytes)}).")
            : Loc.Tr("Размер корзины сейчас недоступен.");
        return Loc.Tr("Очистить корзину на ВСЕХ дисках?") + " " + binStats + " "
            + Loc.Tr("Все файлы в ней, включая удалённые вручную, будут удалены без возможности восстановления. Точка восстановления эти файлы не вернёт.");
    }

    private static string BuildEmptyRecycleBinConfirm()
    {
        var (ok, items, bytes) = SafeDeleter.QueryRecycleBin();
        return FormatEmptyRecycleBinConfirm(ok, items, bytes);
    }

    private void EmptyRecycleBinToLog(Action<string> writeLog)
    {
        if (EmptyCurrentUserBin(writeLog)) NoteMaintenanceDone(Loc.Tr("очистка корзины"));
    }

    private void LogMaint(string text) => OnUi(() =>
    {
        _maintStatus.Text = text;
        AppendLog(_logMaint, text);
        return 0;
    });
}
