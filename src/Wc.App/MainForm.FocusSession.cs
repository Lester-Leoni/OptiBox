using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S6: Focus Session card, lifecycle and crash-safe restore.
/// Restore core is synchronous (no SynchronizationContext deadlock) and called either via
/// Task.Run from UI flows or directly from OnFormClosing. Only proven per-job Ok results
/// and re-read live power state are recorded in the manifest.</summary>
public sealed partial class MainForm
{
    private readonly Label _focusCardStatus = new();
    private readonly Label _focusBanner = new();
    private readonly ToolStripMenuItem _trayFocusSession = new();
    private Button? _focusStartButton;
    private Button? _focusEndButton;
    private System.Windows.Forms.Timer? _focusTimer;
    private FocusSessionManifest? _focusManifest;
    private volatile bool _focusSessionActive;
    private int _focusSessionEnding;
    private bool _focusAutoTriggered;
    private bool _focusStartupChecked;

    private Control BuildFocusSessionCard()
    {
        var card = MakeToolCard(Loc.Tr("Фокус-сессия (профиль тишины и питания)"),
            Loc.Tr("Временно переключает выбранный план питания (через журнальный брокер), ставит на паузу собственные фоновые проверки OptiBox, отключает только явно выбранные не-системные задачи Планировщика и мягко закрывает выбранные программы без Kill. Службы Windows и Windows Update, Defender и сеть не трогаются."));
        var body = (TableLayoutPanel)card.Controls[0];

        var flagCheck = UiTheme.StyleCheck(new WcCheckBox
        {
            Text = Loc.Tr("Разрешить фокус-сессии (риск-флаг EnableFocusSession, по умолчанию выкл.)"),
            AutoSize = true,
            Checked = _settings.FeatureFlags.EnableFocusSession,
        });
        var syncingFlag = false;
        flagCheck.CheckedChanged += (_, _) =>
        {
            if (syncingFlag) return;
            if (flagCheck.Checked)
            {
                var yes = OnUi(() => ConfirmHomeAction(Loc.Tr("Включить возможность фокус-сессии? Сессии будут запрашивать UAC для переключения плана питания и паузы выбранных задач.")));
                if (!yes)
                {
                    syncingFlag = true;
                    flagCheck.Checked = false;
                    syncingFlag = false;
                    return;
                }
            }
            _settings.FeatureFlags.EnableFocusSession = flagCheck.Checked;
            SaveSettings();
            UpdateFocusCardUi();
        };
        body.Controls.Add(flagCheck);

        _focusCardStatus.AutoSize = true;
        _focusCardStatus.ForeColor = UiTheme.Text;
        _focusCardStatus.UseMnemonic = false;
        body.Controls.Add(_focusCardStatus);

        _focusBanner.AutoSize = true;
        _focusBanner.MaximumSize = new Size(920, 0);
        _focusBanner.ForeColor = UiTheme.Warning;
        _focusBanner.UseMnemonic = false;
        _focusBanner.Visible = false;
        body.Controls.Add(_focusBanner);

        _focusStartButton = SysButton(Loc.Tr("Настроить и начать фокус-сессию…"), true, WcIconKind.Maintenance);
        _focusStartButton.Click += async (_, _) =>
        {
            try { await StartFocusSessionInteractiveAsync(); }
            catch (Exception ex) { if (!IsDisposed && !Disposing) UpdateFocusStatus(ex.Message, UiTheme.Danger); }
        };
        _focusEndButton = SysButton(Loc.Tr("Завершить и восстановить"), false, WcIconKind.Restore);
        _focusEndButton.Click += async (_, _) => await EndFocusSessionSafeAsync(false);
        var reopenButton = SysButton(Loc.Tr("Открыть ранее закрытые приложения…"), false, WcIconKind.Apps);
        reopenButton.Click += (_, _) => ShowReopenClosedAppsDialog();
        body.Controls.Add(MakeButtonRow(_focusStartButton, _focusEndButton, reopenButton));

        _trayFocusSession.Text = Loc.Tr("Завершить фокус-сессию (восстановить)");
        _trayFocusSession.Click += async (_, _) => await EndFocusSessionSafeAsync(false);
        UpdateFocusCardUi();
        return card;
    }

    private void UpdateFocusCardUi()
    {
        if (_focusStartButton is not null) _focusStartButton.Enabled = _settings.FeatureFlags.EnableFocusSession && !_focusSessionActive;
        if (_focusEndButton is not null) _focusEndButton.Enabled = _focusSessionActive;
        if (!_focusSessionActive)
            UpdateFocusStatus(Loc.Tr(_settings.FeatureFlags.EnableFocusSession
                ? "Фокус-сессия не активна."
                : "Фокус-сессия выключена флагом EnableFocusSession (включите галочкой выше, если нужна)."), UiTheme.Muted);
    }

    private void UpdateFocusStatus(string text, Color color)
    {
        if (IsDisposed || Disposing) return;
        _focusCardStatus.Text = text;
        _focusCardStatus.ForeColor = color;
    }

    private void InitializeFocusSessionStartup()
    {
        if (_focusStartupChecked) return;
        _focusStartupChecked = true;
        try
        {
            var store = new FocusSessionStore();
            if (store.TryRead(out var m, out _) && m is { IsActive: true })
            {
                _focusManifest = m;
                _focusSessionActive = true;
                _focusBanner.Visible = true;
                _focusBanner.ForeColor = DateTime.UtcNow > (m.PlannedEndUtc ?? DateTime.MaxValue).AddHours(24) ? UiTheme.Danger : UiTheme.Warning;
                _focusBanner.Text = Loc.Tr($"Обнаружена незавершённая фокус-сессия от {m.StartedUtc.ToLocalTime():dd.MM HH:mm} (питание и задачи могут быть изменены). Нажмите «Завершить и восстановить» или пункт в меню трея — автоматический UAC при запуске не запрашивается.");
                UpdateFocusStatus(Loc.Tr("Ожидает ручного подтверждения восстановления после предыдущего закрытия OptiBox."), UiTheme.Warning);
                if (_focusEndButton is not null) _focusEndButton.Enabled = true;
                if (_focusStartButton is not null) _focusStartButton.Enabled = false;
                if (!IsHandleCreated) return; // Balloon requires tray; tray exists, timer started on UI
                _tray.ShowBalloonTip(12_000, Loc.Tr("OptiBox: незавершённая фокус-сессия"), _focusBanner.Text, ToolTipIcon.Warning);
                StartFocusTimer();
            }
        }
        catch (Exception ex) { Program.Trace("focus startup manifest check: " + ex.Message); }
    }

    private void StartFocusTimer()
    {
        if (IsDisposed || Disposing) return;
        _focusTimer ??= new System.Windows.Forms.Timer { Interval = 5000 };
        _focusTimer.Tick -= FocusTimerTick;
        _focusTimer.Tick += FocusTimerTick;
        _focusTimer.Start();
    }

    private void FocusTimerTick(object? sender, EventArgs e)
    {
        if (IsDisposed || Disposing) return;
        if (!_focusSessionActive || _focusManifest is not { IsActive: true } m)
        {
            _focusTimer?.Stop();
            return;
        }
        if (!_focusAutoTriggered && m.PlannedEndUtc is { } end && DateTime.UtcNow >= end)
        {
            _focusAutoTriggered = true;
            _ = EndFocusSessionSafeAsync(false, automatic: true);
            return;
        }
        if (m.PlannedEndUtc is { } planned)
        {
            var left = planned - DateTime.UtcNow;
            if (left.TotalSeconds > 0)
                UpdateFocusStatus(Loc.Tr($"Фокус-сессия активна (осталось ~{Math.Ceiling(left.TotalMinutes)} мин)."), UiTheme.Success);
        }
        else UpdateFocusStatus(Loc.Tr("Фокус-сессия активна (без авто-завершения — до кнопки «Завершить»)."), UiTheme.Success);
    }

    private void DisposeFocusSessionResources()
    {
        _focusTimer?.Stop();
        _focusTimer?.Dispose();
        _focusTimer = null;
    }

    private bool PromptFocusSessionBeforeExit(FormClosingEventArgs e)
    {
        if (!_focusSessionActive || e.CloseReason != CloseReason.UserClosing) return true;
        if (_settings.ShouldHideOnClose(true, _exiting)) return true; // hide to tray: session stays alive in background

        var answer = MessageBox.Show(this,
            Loc.Tr("Фокус-сессия сейчас активна (изменены питание/задачи).\n\n«Да» — восстановить настройки и выйти (рекомендуется).\n«Нет» — оставить активной, восстановление будет предложено при следующем входе.\n«Отмена» — остаться в OptiBox."),
            Loc.Tr("Фокус-сессия активна"), MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
        if (answer == DialogResult.Cancel)
        {
            e.Cancel = true;
            _exiting = false;
            return false;
        }
        if (answer == DialogResult.Yes)
        {
            // Synchronous core: no deadlock on UI SynchronizationContext.
            try { RestoreFocusSync(false); }
            catch (Exception ex) { Program.Trace("focus restore on close: " + ex.Message); }
            _focusSessionActive = false; // user chose to exit; manifest on disk reflects remaining state for next start
        }
        return true;
    }

    private async Task StartFocusSessionInteractiveAsync()
    {
        if (!_settings.FeatureFlags.EnableFocusSession)
        {
            UpdateFocusStatus(Loc.Tr("Сначала включите флаг «Разрешить фокус-сессии»."), UiTheme.Warning);
            return;
        }
        UpdateFocusStatus(Loc.Tr("Читаем живой список планов питания, задач и процессов…"), UiTheme.Muted);
        var (plans, tasks, procs) = await Task.Run(() =>
            (PowerPlanService.List(), ServiceInventoryService.ReadScheduledTasks(), ProcessService.List(400)));
        if (IsDisposed || Disposing) return;

        using var dlg = new FocusSessionSetupDialog(plans, tasks, procs);
        if (dlg.ShowDialog(this) != DialogResult.OK) { UpdateFocusCardUi(); return; }

        var chosenPlanGuid = dlg.ChosenPowerPlanGuid;
        var durationMinutes = dlg.ChosenDurationMinutes;
        var chosenTasks = dlg.ChosenTaskPaths.ToArray();
        var chosenProcs = dlg.ChosenProcesses.ToArray();

        UpdateFocusStatus(Loc.Tr("Применяем настройки фокус-сессии одним пакетом агента…"), UiTheme.Muted);
        var summary = await Task.Run(() => StartFocusSync(chosenPlanGuid, durationMinutes, chosenTasks, chosenProcs));
        if (IsDisposed || Disposing) return;
        UpdateFocusStatus(summary, _focusSessionActive ? UiTheme.Success : UiTheme.Warning);
        SysLog(summary);
        if (_focusSessionActive) StartFocusTimer();
        UpdateFocusCardUi();
    }

    private string StartFocusSync(string? chosenPowerGuid, int? durationMinutes,
        string[] chosenTasks, ProcessRow[] chosenProcs)
    {
        var store = new FocusSessionStore();
        var plansBefore = PowerPlanService.List();
        var activeBefore = plansBefore.FirstOrDefault(p => p.Active)?.Guid ?? "";

        // Build currently-enabled non-protected task path list for planner
        var liveTasksBefore = ServiceInventoryService.ReadScheduledTasks();
        var enabledPaths = liveTasksBefore
            .Where(t => !string.Equals(t.State, "Disabled", StringComparison.OrdinalIgnoreCase))
            .Select(t => FocusSessionPlanner.FullTaskPath(t.TaskPath, t.TaskName)).ToArray();
        var taskPlan = FocusSessionPlanner.BuildPlan(enabledPaths, chosenTasks, FocusSessionPlanner.MaxTasks);

        var jobs = new List<BrokerJobRunner.JobRequest>();
        var powerJobIndex = -1;
        if (Guid.TryParse(chosenPowerGuid, out var chosenGuid) && Guid.TryParse(activeBefore, out var prevGuid)
            && chosenGuid != prevGuid)
        {
            jobs.Add(new BrokerJobRunner.JobRequest(WcCapability.SetPowerPlan,
                JsonSerializer.Serialize(new BrokerJobs.SetPowerPlanPayload(chosenGuid.ToString("D")), BrokerJson.Options)));
            powerJobIndex = jobs.Count - 1;
        }

        var taskJobIndices = new List<(int Index, string Path)>();
        foreach (var path in taskPlan.ToDisable)
        {
            jobs.Add(new BrokerJobRunner.JobRequest(WcCapability.SetStartupTask,
                JsonSerializer.Serialize(new BrokerJobs.SetStartupTaskPayload(path, false), BrokerJson.Options)));
            taskJobIndices.Add((jobs.Count - 1, path));
        }

        BrokerResult? batch = null;
        if (jobs.Count > 0)
        {
            try { batch = RunBroker(jobs.ToArray()); }
            catch (Exception ex) { batch = BrokerResult.Fail(ex.Message); }
        }

        var powerRequestedAndFailed = powerJobIndex >= 0 && !BrokerJobSucceeded(batch, powerJobIndex, jobs.Count);
        var liveActiveAfter = PowerPlanService.List().FirstOrDefault(p => p.Active)?.Guid ?? "";
        var prevValid = Guid.TryParse(activeBefore, out var pg) ? pg.ToString("D") : Guid.Empty.ToString("D");
        var appliedLive = Guid.TryParse(liveActiveAfter, out var ag) ? ag.ToString("D") : prevValid;

        // If the power job failed, restore baseline must be the still-current live plan, never the failed wish.
        var previousForRestore = powerRequestedAndFailed ? appliedLive : prevValid;

        var confirmedTasks = new List<string>();
        var failedTaskNotes = new List<string>();
        foreach (var (idx, path) in taskJobIndices)
        {
            if (BrokerJobSucceeded(batch, idx, jobs.Count)) confirmedTasks.Add(path);
            else failedTaskNotes.Add(Loc.Tr($"Задача {path} не была отключена агентом — в список восстановления не добавлена."));
        }

        var now = DateTime.UtcNow;
        var manifest = new FocusSessionManifest
        {
            SchemaVersion = 1,
            SessionId = Guid.NewGuid(),
            StartedUtc = now,
            PlannedEndUtc = durationMinutes.HasValue ? now.AddMinutes(durationMinutes.Value) : null,
            IsActive = true,
            PreviousPowerPlanGuid = previousForRestore,
            AppliedPowerPlanGuid = appliedLive,
            DisabledTaskPaths = confirmedTasks,
            SkippedAlreadyDisabledTaskPaths = taskPlan.AlreadyDisabled.ToList(),
            UnclosedAppNotes = failedTaskNotes.Concat(taskPlan.RejectedProtected.Select(p => Loc.Tr("Защищённая задача пропущена: ") + p)).Take(100).ToList(),
        };
        store.Save(manifest);
        _focusManifest = manifest;
        _focusAutoTriggered = false;
        _focusSessionActive = true;

        // Gentle close AFTER the crash-safe manifest is on disk. Never Kill, 60 s total budget.
        var budgetEnd = DateTime.UtcNow.AddSeconds(60);
        foreach (var p in chosenProcs.Take(FocusSessionPlanner.MaxProcesses))
        {
            if (DateTime.UtcNow >= budgetEnd) { manifest.UnclosedAppNotes.Add(Loc.Tr($"Пропущен по общему лимиту времени: {p.Name}")); break; }
            try
            {
                var imagePath = NativeProcess.GetImagePath(p.Pid) ?? p.ImagePath;
                var res = ProcessService.CloseGracefully(p.Pid, p.Name, p.StartTimeUtc, 4000);
                if (res.Ok)
                {
                    if (FocusSessionManifest.IsAllowedAppImage(imagePath, out _))
                        manifest.ClosedApps.Add(new ClosedAppInfo(p.Name, Path.GetFullPath(imagePath!)));
                    else
                        manifest.UnclosedAppNotes.Add(Loc.Tr($"Закрыт мягко, но повторный запуск недоступен (нет проверенного пути .exe): {p.Name}"));
                }
                else
                    manifest.UnclosedAppNotes.Add($"{p.Name} (PID {p.Pid}): {res.Detail}");
            }
            catch (Exception ex) { manifest.UnclosedAppNotes.Add($"{p.Name}: {ex.Message}"); }
            manifest.UnclosedAppNotes = manifest.UnclosedAppNotes.Take(100).ToList();
            try { store.Save(manifest); } catch { }
        }

        _focusBanner.Visible = true;
        _focusBanner.ForeColor = UiTheme.Success;
        _focusBanner.Text = Loc.Tr("Фокус-сессия активна: фоновые проверки OptiBox на паузе. Возврат — одной кнопкой ниже, в меню трея или через «Журнал → Откат» (изменения записаны в журнал брокера).");
        return Loc.Tr($"Фокус-сессия запущена: отключено задач {confirmedTasks.Count} (из запрошенных к отключению {taskPlan.ToDisable.Count}), закрыто мягко приложений {manifest.ClosedApps.Count} из {chosenProcs.Length}, не закрыто/осталось: {manifest.UnclosedAppNotes.Count} заметок. Манифест сохранён для защиты от сбоя.");
    }

    private async Task EndFocusSessionSafeAsync(bool openClosedApps, bool automatic = false)
    {
        if (Interlocked.CompareExchange(ref _focusSessionEnding, 1, 0) != 0) return;
        try
        {
            var (complete, detail) = await Task.Run(() => RestoreFocusSync(openClosedApps));
            if (IsDisposed || Disposing) return;
            _focusBanner.Visible = !complete;
            _focusBanner.ForeColor = complete ? UiTheme.Success : UiTheme.Warning;
            _focusBanner.Text = detail;
            UpdateFocusStatus(detail, complete ? UiTheme.Success : UiTheme.Warning);
            SysLog(detail);
            if (complete) _focusTimer?.Stop();
            UpdateFocusCardUi();
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing) UpdateFocusStatus(ex.Message, UiTheme.Danger);
        }
        finally
        {
            // Never loop automatic UAC prompts in background: an automatic attempt fires at most once per session.
            if (automatic) _focusAutoTriggered = true;
            Interlocked.Exchange(ref _focusSessionEnding, 0);
        }
    }

    internal static bool BrokerJobSucceeded(BrokerResult? batch, int jobIndex, int totalJobs)
    {
        if (batch is null || jobIndex < 0 || jobIndex >= totalJobs) return false;
        string? json = batch.AllResults.Count > jobIndex
            ? batch.AllResults[jobIndex]
            : (jobIndex == 0 ? batch.ResultJson : null);
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var dto = JsonSerializer.Deserialize<BrokerJobs.SimpleResultDto>(json, BrokerJson.Options);
            return dto?.Ok ?? false;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Fully synchronous restore — safe on UI thread (OnFormClosing) and in Task.Run.</summary>
    internal (bool Complete, string Detail) RestoreFocusSync(bool openClosedApps)
    {
        var store = new FocusSessionStore();
        var m = _focusManifest;
        if (m is not { IsActive: true })
        {
            if (!store.TryRead(out m, out _) || m is not { IsActive: true })
            {
                _focusSessionActive = false;
                return (true, Loc.Tr("Активная фокус-сессия не обнаружена — настройки уже восстановлены."));
            }
        }

        var notes = new List<string>();
        var liveTasks = ServiceInventoryService.ReadScheduledTasks();
        var stateByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in liveTasks)
            stateByPath[FocusSessionPlanner.FullTaskPath(t.TaskPath, t.TaskName)] = t.State ?? "";

        var currentPlan = PowerPlanService.List().FirstOrDefault(p => p.Active)?.Guid ?? "";
        var powerDecision = FocusRestorePlanner.BuildPowerRestore(m.PreviousPowerPlanGuid, m.AppliedPowerPlanGuid, currentPlan);

        var jobs = new List<BrokerJobRunner.JobRequest>();
        var taskJobIndices = new List<(int Index, string Path)>();
        var alreadyOkTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in m.DisabledTaskPaths.Distinct(StringComparer.OrdinalIgnoreCase).Take(10))
        {
            // Conflict-sensitive: if the task is no longer Disabled (user enabled it, or deleted) — do not touch.
            if (stateByPath.TryGetValue(path, out var st) && !string.Equals(st, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                alreadyOkTasks.Add(path);
                continue;
            }
            if (!stateByPath.ContainsKey(path)) { alreadyOkTasks.Add(path); continue; } // task no longer exists

            jobs.Add(new BrokerJobRunner.JobRequest(WcCapability.SetStartupTask,
                JsonSerializer.Serialize(new BrokerJobs.SetStartupTaskPayload(path, true), BrokerJson.Options)));
            taskJobIndices.Add((jobs.Count - 1, path));
        }

        var powerJobIndex = -1;
        if (powerDecision.NeedsChange && !string.IsNullOrWhiteSpace(powerDecision.TargetPowerGuid))
        {
            jobs.Add(new BrokerJobRunner.JobRequest(WcCapability.SetPowerPlan,
                JsonSerializer.Serialize(new BrokerJobs.SetPowerPlanPayload(powerDecision.TargetPowerGuid), BrokerJson.Options)));
            powerJobIndex = jobs.Count - 1;
        }

        BrokerResult? batch = null;
        if (jobs.Count > 0)
        {
            try { batch = RunBroker(jobs.ToArray()); }
            catch (Exception ex) { batch = BrokerResult.Fail(ex.Message); }
        }

        foreach (var path in alreadyOkTasks) m.DisabledTaskPaths.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        foreach (var (idx, path) in taskJobIndices)
        {
            if (BrokerJobSucceeded(batch, idx, jobs.Count))
                m.DisabledTaskPaths.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            else notes.Add(Loc.Tr($"Не удалось включить задачу {path}."));
        }

        var powerOk = true;
        if (powerDecision.PowerChangedManually)
        {
            notes.Add(Loc.Tr("План питания за время сессии был изменён вручную — оставлен текущий план (не перезаписан)."));
        }
        else if (powerJobIndex >= 0)
        {
            powerOk = BrokerJobSucceeded(batch, powerJobIndex, jobs.Count);
            if (powerOk) m.AppliedPowerPlanGuid = powerDecision.TargetPowerGuid;
            else notes.Add(Loc.Tr("Не удалось вернуть прежний план питания через брокер."));
        }

        var complete = m.DisabledTaskPaths.Count == 0 && powerOk;
        m.UnclosedAppNotes = notes.Take(100).ToList();
        m.IsActive = !complete;
        store.Save(m);

        _focusManifest = m;
        _focusSessionActive = !complete;
        _focusBanner.Visible = true;
        _focusBanner.ForeColor = complete ? UiTheme.Success : UiTheme.Warning;
        _focusBanner.Text = complete
            ? Loc.Tr("Фокус-сессия завершена: прежний план питания возвращён (или план был изменён вручную и сохранён), выбранные задачи включены. Закрытые программы можно открыть отдельной кнопкой ниже.")
            : Loc.Tr("Восстановление выполнено частично: ") + string.Join(" ", notes) + " " + Loc.Tr("Сессия остаётся активной — повторите «Завершить и восстановить» или откатите изменения через «Журнал».");

        if (openClosedApps && complete) OnUi(ShowReopenClosedAppsDialog);
        return (complete, _focusBanner.Text);
    }

    private void ShowReopenClosedAppsDialog()
    {
        var apps = _focusManifest?.ClosedApps ?? [];
        if (apps.Count == 0)
        {
            MessageBox.Show(this, Loc.Tr("В манифесте нет мягко закрытых приложений для повторного открытия."), Loc.Tr("Фокус-сессия"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dlg = new Form
        {
            Text = Loc.Tr("Открыть ранее закрытые приложения"),
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(680, 440),
            BackColor = UiTheme.Bg,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            MinimizeBox = false,
            ShowInTaskbar = false,
        };
        var list = new CheckedListBox { Dock = DockStyle.Top, Height = 290, CheckOnClick = true, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, BorderStyle = BorderStyle.FixedSingle };
        UiTheme.ApplyDarkScrollbars(list);
        foreach (var a in apps) list.Items.Add($"{a.Name} — {a.ImagePath}", true); // launching apps (not deleting): explicit pre-check shown to user
        var errorsLabel = UiTheme.StyleMuted(new Label { Dock = DockStyle.Top, Height = 50, UseMnemonic = false }, 0, 0);
        var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
        var open = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Открыть отмеченные"), AutoSize = true }, true);
        var close = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Закрыть"), AutoSize = true }, false);
        open.Click += (_, _) =>
        {
            var errors = new List<string>();
            var opened = 0;
            foreach (var idx in list.CheckedIndices.Cast<int>().ToArray())
            {
                if ((uint)idx >= (uint)apps.Count) continue;
                var (ok, psi, reason) = FocusAppRelauncher.BuildStartInfo(apps[idx].ImagePath);
                if (!ok || psi is null) { errors.Add($"{apps[idx].Name}: {reason}"); continue; }
                try { using var p = System.Diagnostics.Process.Start(psi); if (p is not null) opened++; else errors.Add(apps[idx].Name + ": не запущено"); }
                catch (Exception ex) { errors.Add($"{apps[idx].Name}: {ex.Message}"); }
            }
            errorsLabel.Text = errors.Count == 0
                ? Loc.Tr($"Открыто приложений: {opened}.") : Loc.Tr($"Открыто: {opened}; ошибок: {errors.Count}. ") + string.Join("; ", errors.Take(4));
        };
        close.Click += (_, _) => dlg.Close();
        row.Controls.Add(open);
        row.Controls.Add(close);
        dlg.Controls.Add(list);
        dlg.Controls.Add(errorsLabel);
        dlg.Controls.Add(row);
        dlg.ShowDialog(this);
    }

    internal void SetFocusSessionActiveForTest(bool value) => _focusSessionActive = value;
}
