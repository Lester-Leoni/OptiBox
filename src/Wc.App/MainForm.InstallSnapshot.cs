using System.Diagnostics;
using System.Text.Json;
using Wc.Core.Applications;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Platform;
using Wc.Core.Status;
using Wc.Core.Systems;

namespace Wc.App;

/// <summary>Plan v3 S7: Install Snapshot UI orchestration. Captures before/after snapshots off the
/// UI thread, tracks the installer process tree (including orphaned children after launcher exit),
/// and runs guided Recycle cleanup of ONLY collapsed new snapshot folders via the elevated broker.</summary>
public sealed partial class MainForm
{
    private readonly Label _installSnapStatus = new();
    private Button? _btnInstallTrack;
    private Button? _btnInstallStop;
    private CancellationTokenSource? _installTrackCts;
    private volatile bool _installTrackingActive;

    private Control BuildInstallSnapshotCard()
    {
        var card = MakeToolCard(Loc.Tr("Снимок установки и Win32-остатки"),
            Loc.Tr("Сравнивает снимки «до» и «после» установки по фиксированным папкам Program Files/AppData/ярлыкам, реестру Uninstall, службам и задачам — без kernel-драйвера. Очищает в Корзину только целые новые папки из снимка после ручного выбора и повторной проверки."));
        var body = (TableLayoutPanel)card.Controls[0];

        var flagCheck = UiTheme.StyleCheck(new WcCheckBox
        {
            Text = Loc.Tr("Разрешить отслеживание установок (флаг EnableInstallSnapshot, по умолчанию выкл.)"),
            AutoSize = true,
            Checked = _settings.FeatureFlags.EnableInstallSnapshot,
        });
        var syncFlag = false;
        flagCheck.CheckedChanged += (_, _) =>
        {
            if (syncFlag) return;
            if (flagCheck.Checked)
            {
                var yes = OnUi(() => ConfirmHomeAction(Loc.Tr("Включить снимок установки? Придётся выбирать и запускать сторонние установщики; OptiBox только сравнивает состояние и помогает убрать остатки в Корзину.")));
                if (!yes)
                {
                    syncFlag = true; flagCheck.Checked = false; syncFlag = false;
                    return;
                }
            }
            _settings.FeatureFlags.EnableInstallSnapshot = flagCheck.Checked;
            SaveSettings();
            UpdateInstallSnapButtons();
        };
        body.Controls.Add(flagCheck);

        _installSnapStatus.AutoSize = true;
        _installSnapStatus.ForeColor = UiTheme.Muted;
        _installSnapStatus.UseMnemonic = false;
        body.Controls.Add(_installSnapStatus);

        _btnInstallTrack = SysButton(Loc.Tr("Выбрать установщик и отслеживать…"), true, WcIconKind.Apps);
        _btnInstallTrack.Click += async (_, _) =>
        {
            _btnInstallTrack.Enabled = false;
            try { await TrackInstallInteractiveAsync(); }
            catch (Exception ex) { if (!IsDisposed && !Disposing) _installSnapStatus.Text = ex.Message; }
            finally { if (!IsDisposed && !Disposing) UpdateInstallSnapButtons(); }
        };
        _btnInstallStop = SysButton(Loc.Tr("Завершить отслеживание сейчас"), false, WcIconKind.Warning);
        _btnInstallStop.Enabled = false;
        _btnInstallStop.Click += (_, _) =>
        {
            if (!_installTrackingActive || _installTrackCts is null) return;
            if (MessageBox.Show(this, Loc.Tr("Установщик или его окно ещё видны? Снимок «после» может быть неполным. Завершить отслеживание сейчас и построить снимок «после»?"),
                Loc.Tr("Отслеживание установки"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                _installTrackCts.Cancel();
        };
        var btnOpen = SysButton(Loc.Tr("Открыть сохранённую сессию снимка…"), false, WcIconKind.Journal);
        btnOpen.Click += async (_, _) => await RunToolAsync(btnOpen, OpenSavedInstallSessionDialog);

        body.Controls.Add(MakeButtonRow(_btnInstallTrack, _btnInstallStop, btnOpen));
        UpdateInstallSnapButtons();
        return card;
    }

    private void UpdateInstallSnapButtons()
    {
        if (_btnInstallTrack is not null)
            _btnInstallTrack.Enabled = _settings.FeatureFlags.EnableInstallSnapshot && !_installTrackingActive;
        if (_btnInstallStop is not null) _btnInstallStop.Enabled = _installTrackingActive;
    }

    private async Task TrackInstallInteractiveAsync()
    {
        if (!_settings.FeatureFlags.EnableInstallSnapshot)
        {
            _installSnapStatus.Text = Loc.Tr("Сначала включите флаг EnableInstallSnapshot.");
            return;
        }
        if (_installTrackingActive) return;

        using var open = new OpenFileDialog
        {
            Title = Loc.Tr("Выберите установщик (.exe или .msi)"),
            Filter = "Установщики (*.exe;*.msi)|*.exe;*.msi|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        if (!InstallTrackerRunner.ValidateInstallerPath(open.FileName, out var fullPath, out var reason))
        {
            MessageBox.Show(this, reason, Loc.Tr("Снимок установки"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var info = await Task.Run(() =>
        {
            var fi = new FileInfo(fullPath);
            return (Size: fi.Length, Signature: ProcessSampler.SignatureStatusForPath(fullPath));
        });
        if (IsDisposed || Disposing) return;
        if (MessageBox.Show(this,
            Loc.Tr($"Установщик: {fullPath}\nРазмер: {ByteSize.Format(info.Size)}\nПодпись: {info.Signature}\n\nЗапускается программа установки с правами вашей учётной записи (или она сама запросит UAC). OptiBox отслеживает изменения и не управляет окнами установщика. Сначала строится снимок «до» (может занять до минуты), затем открывается установщик. Продолжить?"),
            Loc.Tr("Отслеживание установки"), MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1) != DialogResult.Yes)
            return;

        var trackingId = Guid.NewGuid().ToString("N");
        using var cts = new CancellationTokenSource();
        _installTrackCts = cts;
        _installTrackingActive = true;
        InstallTrackingSession? session;
        InstallDiffResult? diff;
        string saveError;
        bool aborted;
        try
        {
            UpdateInstallSnapButtons();
            _installSnapStatus.Text = Loc.Tr("Строим снимок «до» установки…");
            (session, diff, saveError, aborted) = await Task.Run(() => RunTrackingSession(trackingId, fullPath, info.Signature, cts.Token));
        }
        finally
        {
            _installTrackingActive = false;
            if (ReferenceEquals(_installTrackCts, cts)) _installTrackCts = null;
            if (!IsDisposed && !Disposing) UpdateInstallSnapButtons();
        }
        if (IsDisposed || Disposing) return;

        if (aborted || session is null || diff is null)
        {
            _installSnapStatus.Text = Loc.Tr("Отслеживание отменено до запуска установщика — ничего не изменено.");
            return;
        }

        _installSnapStatus.Text = Loc.Tr($"Снимки готовы. Новых папок: {diff.AddedRootFolders.Length}.") + (saveError.Length > 0 ? " " + saveError : "");
        SysLog(_installSnapStatus.Text);
        using var dlg = new InstallDiffDialog(session, diff);
        dlg.ShowDialog(this);
        await HandleInstallDiffActionsAsync(dlg, session);
    }

    private (InstallTrackingSession? Session, InstallDiffResult? Diff, string SaveError, bool AbortedBeforeLaunch) RunTrackingSession(
        string trackingId, string fullPath, string signature, CancellationToken ct)
    {
        var store = new InstallSnapshotStore();
        try { return CaptureInstall(store, trackingId, fullPath, signature, ct); }
        finally { store.DiscardDraft(trackingId); }
    }

    private (InstallTrackingSession?, InstallDiffResult?, string, bool) CaptureInstall(
        InstallSnapshotStore store, string trackingId, string fullPath, string signature, CancellationToken ct)
    {
        var startedUtc = DateTime.UtcNow;
        Action<string> progress = text =>
        {
            try { OnUi(() => { if (!IsDisposed) _installSnapStatus.Text = text; }); } catch { }
        };

        InstallSnapshot before;
        try { before = InstallSnapshotCapture.Capture(trackingId + "-before", progress, ct); }
        catch (OperationCanceledException) { return (null, null, "", true); }
        try { store.SaveDraftBefore(trackingId, before); } catch (Exception ex) { progress(Loc.Tr("Черновик снимка на диске не сохранён (продолжаем в памяти): ") + ex.Message); }

        if (ct.IsCancellationRequested) return (null, null, "", true);
        progress(Loc.Tr("Запускаем установщик и следим за его деревом процессов…"));
        var psi = InstallTrackerRunner.BuildInstallerStartInfo(fullPath);
        var stoppedEarly = false;
        var finishedUtc = DateTime.UtcNow;

        using (var rootProc = Process.Start(psi))
        {
            if (rootProc is null) return (null, null, "", true);
            try
            {
                var rootPid = rootProc.Id;
                var tracked = new HashSet<int> { rootPid };
                var deadline = DateTime.UtcNow.AddMinutes(60);
                DateTime? quietSince = null;

                while (true)
                {
                    try { ct.ThrowIfCancellationRequested(); }
                    catch (OperationCanceledException) { stoppedEarly = true; break; }
                    if (DateTime.UtcNow >= deadline) { stoppedEarly = true; break; }

                    var snap = NativeProcess.SnapshotProcessTree();
                    tracked = ProcessTreeMath.StepTrackedPids(snap, tracked);
                    var livePids = new HashSet<int>(snap.Select(x => x.Pid));
                    var rootAlive = livePids.Contains(rootPid) && !SafeHasExited(rootProc);
                    var anyTrackedAlive = tracked.Any(livePids.Contains);

                    if (!rootAlive && !anyTrackedAlive)
                    {
                        quietSince ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - quietSince.Value >= TimeSpan.FromSeconds(10)) break;
                    }
                    else quietSince = null;

                    // Interruptible 2-second wait instead of Thread.Sleep.
                    if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2))) { stoppedEarly = true; break; }
                }
            }
            catch (OperationCanceledException) { stoppedEarly = true; }
        }

        finishedUtc = DateTime.UtcNow;
        progress(Loc.Tr("Строим снимок «после» и вычисляем разницу…"));
        var after = InstallSnapshotCapture.Capture(trackingId + "-after", progress, CancellationToken.None);
        var session = new InstallTrackingSession(trackingId, fullPath, signature, startedUtc, finishedUtc, stoppedEarly, before, after);
        var saveErr = "";
        var diff = session.ComputeDiff();
        try { store.Save(session, diff); } catch (Exception ex) { saveErr = ex.Message; }
        return (session, diff, saveErr, false);
    }

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; } catch { return true; }
    }

    private async Task OpenSavedInstallSessionDialog()
    {
        var list = await Task.Run(() => new InstallSnapshotStore().ListCompleted());
        if (IsDisposed || Disposing) return;
        if (list.Count == 0)
        {
            MessageBox.Show(this, Loc.Tr("Сохранённых сессий снимка пока нет."), Loc.Tr("Снимок установки"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dlg = new Form
        {
            Text = Loc.Tr("Сохранённые сессии снимка установки"),
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(760, 420),
            BackColor = UiTheme.Bg,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            ShowInTaskbar = false,
        };
        UiTheme.ApplyTitleBar(dlg);
        var box = new ListBox { Dock = DockStyle.Fill, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, BorderStyle = BorderStyle.FixedSingle };
        UiTheme.ApplyDarkScrollbars(box);
        foreach (var s in list) box.Items.Add(Loc.Tr($"{s.FinishedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · новых папок: {s.AddedFolderCount} · {Path.GetFileName(s.InstallerPath)}"));
        var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
        var open = UiTheme.StyleAction(new WcActionButton { Text = Loc.Tr("Открыть"), AutoSize = true }, true);
        open.Click += (_, _) => dlg.DialogResult = DialogResult.OK;
        row.Controls.Add(open);
        dlg.Controls.Add(box);
        dlg.Controls.Add(row);
        if (dlg.ShowDialog(this) != DialogResult.OK || (uint)box.SelectedIndex >= (uint)list.Count) return;

        var store = new InstallSnapshotStore();
        var trackingId = list[box.SelectedIndex].TrackingId;
        var (session, computed, reason) = await Task.Run(() =>
        {
            var ok = store.TryLoad(trackingId, out var loaded, out var error);
            return (loaded, ok ? loaded?.ComputeDiff() : null, error);
        });
        if (IsDisposed || Disposing) return;
        if (session is null || computed is null)
        {
            MessageBox.Show(this, Loc.Tr("Не удалось прочитать снимок: ") + reason, Loc.Tr("Снимок установки"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        using var diffDlg = new InstallDiffDialog(session, computed);
        diffDlg.ShowDialog(this);
        await HandleInstallDiffActionsAsync(diffDlg, session);
    }

    private async Task HandleInstallDiffActionsAsync(InstallDiffDialog dlg, InstallTrackingSession session)
    {
        if (dlg.DisableServicesTasksRequested)
            await DisableInstallServicesAndTasksAsync(dlg.SelectedServicesToDisable, dlg.SelectedTasksToDisable);
        if (dlg.CleanRequested)
            await CleanInstallLeftoversInteractiveAsync(session, dlg.Diff, dlg.SelectedFoldersForClean);
    }

    private async Task DisableInstallServicesAndTasksAsync(IReadOnlyList<string> services, IReadOnlyList<string> tasks)
    {
        var jobs = new List<BrokerJobRunner.JobRequest>();
        foreach (var s in services.Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= 256).Take(50))
            jobs.Add(new BrokerJobRunner.JobRequest(WcCapability.SetServiceStartup,
                JsonSerializer.Serialize(new BrokerJobs.SetServiceStartupPayload(s, "Manual"), BrokerJson.Options)));
        foreach (var t in tasks.Where(x => !string.IsNullOrWhiteSpace(x) && x.StartsWith('\\')).Take(50))
            jobs.Add(new BrokerJobRunner.JobRequest(WcCapability.SetStartupTask,
                JsonSerializer.Serialize(new BrokerJobs.SetStartupTaskPayload(t, false), BrokerJson.Options)));
        if (jobs.Count == 0) return;

        if (!OnUi(() => ConfirmHomeAction(Loc.Tr($"Отключить выбранные новые службы ({services.Count}) до типа Manual и задачи ({tasks.Count}) через журнальный брокер? Записи служб и задач не удаляются, изменение откатывается через Журнал."))))
            return;

        var batch = await Task.Run(() => RunBroker(jobs.ToArray()));
        var okCount = jobs.Select((_, i) => MainForm.BrokerJobSucceeded(batch, i, jobs.Count)).Count(v => v);
        var msg = Loc.Tr($"Отключение новых служб/задач через брокер: успешно {okCount} из {jobs.Count}. Записи в журнале отката созданы агентом.") + (batch.Ok ? "" : " " + batch.Error);
        SysLog(msg);
        MessageBox.Show(this, msg, Loc.Tr("Снимок установки"), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task CleanInstallLeftoversInteractiveAsync(InstallTrackingSession session, InstallDiffResult diff, IReadOnlyList<SnapshotFolderCandidate> selected)
    {
        if (selected.Count == 0) return;
        var allowedBySnapshot = new HashSet<string>(diff.AddedRootFolders.Select(f => f.FullPath), StringComparer.OrdinalIgnoreCase);
        var afterFileKeys = new HashSet<string>(session.After.Files.Select(f => f.RootId + "\n" + f.RelativePath), StringComparer.OrdinalIgnoreCase);

        var verified = new List<string>();
        var notes = new List<string>();
        var userDataWarnings = new List<string>();

        foreach (var cand in selected)
        {
            // Must be one of this snapshot's AddedRootFolders AND pass live policy/reparse checks.
            if (!allowedBySnapshot.Contains(cand.FullPath)) { notes.Add(Loc.Tr("Путь не из списка новых папок снимка — отклонён: ") + cand.FullPath); continue; }
            var full = cand.FullPath;
            if (!Directory.Exists(full)) { notes.Add(Loc.Tr("Папка уже не существует: ") + full); continue; }
            if (HasReparsePointAnywhere(full)) { notes.Add(Loc.Tr("Папка или её предок является ссылкой (reparse) — отказано: ") + full); continue; }
            if (!DeletionPathPolicy.IsAllowed(full, out var policyReason)) { notes.Add(Loc.Tr("Папка отклонена политикой безопасности: ") + full + " (" + policyReason + ")"); continue; }

            verified.Add(full);
            // Check whether the user worked inside the folder after installation finished.
            var rootPath = session.After.Roots.FirstOrDefault(r => r.RootId == cand.RootId)?.Path ?? "";
            var scanInfo = await Task.Run(() => InspectFolderLatest(full, rootPath, cand.RootId, afterFileKeys));
            if (LeftoverChangeGuard.HasUserDataChanges(session.FinishedUtc, scanInfo.LatestUtc, scanInfo.HasNewPaths, out var why))
                userDataWarnings.Add(full + " — " + why);
        }

        foreach (var n in notes) SysLog(n);
        if (verified.Count == 0)
        {
            MessageBox.Show(this, Loc.Tr("Ни одна выбранная папка не прошла текущие проверки безопасности (подробности в журнале Центра Windows)."), Loc.Tr("Снимок установки"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (userDataWarnings.Count > 0)
        {
            var warn = MessageBox.Show(this,
                Loc.Tr("Предупреждение: в выбранных папках обнаружены более новые данные или пользовательские файлы:") + "\n\n"
                    + string.Join("\n", userDataWarnings.Take(10)) + "\n\n"
                    + Loc.Tr("При продолжении они ТОЖЕ будут перемещены в Корзину (восстановление через Корзину). Очистить их вместе с папками?"),
                Loc.Tr("Снимок установки — в папках есть новые данные"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (warn != DialogResult.Yes)
            {
                SysLog(Loc.Tr("Очистка отменена: пользователь отказался удалять папки с новыми пользовательскими данными."));
                return;
            }
        }

        if (diff.IsIncompleteSnapshot)
        {
            var trunc = MessageBox.Show(this, Loc.Tr("Снимок «до» или «после» был неполным (лимит перечисления). Вы уверены, что хотите продолжить очистку выбранных проверенных папок в Корзину?"),
                Loc.Tr("Снимок установки — неполный снимок"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (trunc != DialogResult.Yes) return;
        }

        var customRules = LeftoverChangeGuard.BuildLeftoverRules(verified);
        var sanitized = UserCleanerImportService.SanitizeRules(customRules, out var rejected);
        if (rejected.Length > 0 || sanitized.Count != customRules.Count)
        {
            var err = Loc.Tr("Правила остатков не прошли локальную проверку SanitizeRules — очистка не запускается: ") + string.Join("; ", rejected.Take(5));
            SysLog(err);
            MessageBox.Show(this, err, Loc.Tr("Снимок установки"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var ruleIds = sanitized.Select(r => r.Id).ToArray();
        var exclusions = OnUi(() => _settings.Exclusions.ToArray()) ?? [];

        _installSnapStatus.Text = Loc.Tr("Агент сканирует выбранные новые папки (CleanAnalyze)…");
        var analyze = await Task.Run(() => RunBroker(new BrokerJobRunner.JobRequest(WcCapability.CleanAnalyze,
            JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds, exclusions, sanitized.ToArray()), BrokerJson.Options))));

        BrokerJobs.CleanAnalyzeResultDto? plan = null;
        try { if (analyze.ResultJson is { Length: > 0 } j) plan = BrokerResponse.Parse<BrokerJobs.CleanAnalyzeResultDto>(j); } catch { }
        if (!analyze.Ok || plan is null || plan.Cancelled || plan.SessionId == Guid.Empty)
        {
            var msg = Loc.Tr("Агент не смог подготовить план очистки остатков: ") + (analyze.Error ?? Loc.Tr("план пуст или отменён"));
            _installSnapStatus.Text = msg;
            SysLog(msg);
            return;
        }

        using (var preview = new CleanPreviewDialog(plan, allowConfirm: false)) preview.ShowDialog(this);
        if (!OnUi(() => ConfirmHomeAction(Loc.Tr($"Переместить в Корзину {plan.ItemCount:N0} файлов ({ByteSize.Format(plan.TotalBytes)}) из {verified.Count} выбранных новых папок через elevated-агента? Режим строго Recycle; ScanSessionId {plan.SessionId:N}."))))
        {
            SysLog(Loc.Tr("Очистка остатков отменена пользователем после предпросмотра."));
            return;
        }

        _installSnapStatus.Text = Loc.Tr("Перемещаем выбранные файлы в Корзину через агента (CleanExecute, Recycle)…");
        var exec = await Task.Run(() => RunBroker(new BrokerJobRunner.JobRequest(WcCapability.CleanExecute,
            JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(RuleIds: ruleIds, Mode: "Recycle",
                ScanSessionId: plan.SessionId, Exclusions: exclusions, ExpectedItemCount: plan.ItemCount,
                CustomRules: sanitized.ToArray()), BrokerJson.Options))));

        BrokerJobs.CleanExecuteResultDto? receipt = null;
        try { if (exec.ResultJson is { Length: > 0 } j2) receipt = BrokerResponse.Parse<BrokerJobs.CleanExecuteResultDto>(j2); } catch { }

        if (!exec.Ok || receipt is null)
        {
            var msg = Loc.Tr("CleanExecute не вернул подтверждённый результат: ") + (exec.Error ?? "");
            _installSnapStatus.Text = msg;
            SysLog(msg);
            return;
        }

        var cleanOk = receipt.Failed == 0 && !receipt.TimedOut && receipt.AuditWriteFailures == 0
            && receipt.AuditSkipped == 0 && receipt.Cancelled == 0;
        var summary = cleanOk
            ? Loc.Tr($"Остатки установки: перемещено в Корзину {receipt.Deleted} файлов ({ByteSize.Format(receipt.RecycledBytes)}); ошибок 0, аудит чистый.")
            : Loc.Tr($"Частичный результат очистки остатков: перемещено {receipt.Deleted}, пропущено {receipt.Skipped}, ошибок {receipt.Failed}, отменено {receipt.Cancelled}, таймаут: {receipt.TimedOut}, сбоев аудита: {receipt.AuditWriteFailures}, пропущено аудитом: {receipt.AuditSkipped}.");
        _installSnapStatus.Text = summary;
        SysLog(summary);
        MessageBox.Show(this, summary + "\n\n" + Loc.Tr("Пустые каталоги папок могут остаться; повторно открыть этот снимок можно кнопкой «Открыть сохранённую сессию снимка»."), Loc.Tr("Снимок установки"), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static (DateTime? LatestUtc, bool HasNewPaths) InspectFolderLatest(string fullFolder,
        string rootPath, string rootId, HashSet<string> afterKeys)
    {
        DateTime? latest = null;
        var hasNew = false;
        var count = 0;
        var pending = new Stack<string>();
        pending.Push(fullFolder);
        var opt = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            while (pending.Count > 0 && count < 20_000)
            {
                var dir = pending.Pop();
                foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opt))
                {
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (info is DirectoryInfo d) { pending.Push(d.FullName); continue; }
                    if (info is FileInfo f)
                    {
                        count++;
                        if (latest is null || f.LastWriteTimeUtc > latest.Value) latest = f.LastWriteTimeUtc;
                        var rel = Path.GetRelativePath(rootPath, f.FullName);
                        if (!afterKeys.Contains(rootId + "\n" + rel)) hasNew = true;
                    }
                }
            }
        }
        catch { }
        return (latest, hasNew);
    }

    private static bool HasReparsePointAnywhere(string path)
    {
        var cur = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        while (!string.IsNullOrWhiteSpace(cur))
        {
            try { if (Directory.Exists(cur) && SafeFileOps.IsReparsePoint(cur)) return true; } catch { return true; }
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
            cur = parent;
        }
        return false;
    }
}
