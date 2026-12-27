using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Primitives;
using Wc.Core.Safety;

namespace Wc.Core.Apply;

/// <summary>
/// Plan → Execute → Report. Plan is read-only dry-run; Execute journals every mutation
/// first (pending→complete), then applies catalog ops through the single write points.
/// The .reg backup and the restore point are GATES, not best-effort (audit H-3): a batch
/// with keys to back up does not start until the export exists, and a batch does not run
/// unless Windows created a point (or a fresh one already exists). The old
/// createRestorePoint/backupRegistry flags are gone - protection is not negotiable.
/// </summary>
public sealed class ApplyEngine
{
    private readonly RevertJournal _journal;
    private readonly RegistryService _registry;
    private readonly ServiceManager _services;
    private readonly TaskManager _tasks;
    private readonly AppxService _appx = new();
    private readonly bool _journalEnabled;
    private readonly IRegistryBackupProvider _backups;
    private readonly Func<IRestorePointProvider> _restorePoint;

    public ApplyEngine(string? dataRoot = null, bool journalEnabled = true,
        IRestorePointProvider? restorePoint = null, IRegistryBackupProvider? backups = null,
        Wc.Core.Journal.JournalMac? journalMac = null,
        Func<IRestorePointProvider>? restorePointFactory = null)
    {
        // item 4: a non-default data root (tests) keeps the session index OUT of the
        // production ProgramData; production (dataRoot = null) uses the machine index.
        var index = dataRoot is null ? null : Path.Combine(dataRoot, "journal.index");
        _journal = new RevertJournal(dataRoot is null ? null : WcPaths.JournalDir(dataRoot),
            mac: journalMac, indexPath: index);
        _journalEnabled = journalEnabled;
        IJournalSink? sink = journalEnabled ? _journal : null;
        _registry = new RegistryService(sink);
        _services = new ServiceManager(sink);
        _tasks = new TaskManager(sink);
        _backups = backups ?? new RegistryBackupService(dataRoot is null ? null : WcPaths.BackupsDir(dataRoot));
        _restorePoint = restorePointFactory ?? (restorePoint is not null
            ? () => restorePoint
            : static () => new RestorePointService());
    }

    public RevertJournal Journal => _journal;

    public sealed record PlannedStep(string OpType, string Target, ChangeKind Kind, string Reason, bool IsError = false);

    public sealed class EntryReport
    {
        public Guid SessionId { get; init; }
        public string EntryId { get; init; } = "";
        public string Title { get; init; } = "";
        public required ChangeSet ChangeSet { get; init; }
        public List<PlannedStep> Executed { get; init; } = [];
        public string? BackupFolder { get; init; }
        public string RestorePointNote { get; init; } = "";
        public int Applied => Executed.Count(s => s.Kind == ChangeKind.Change);
        public int Skipped => Executed.Count(s => s.Kind == ChangeKind.Skip);
        public int NotApplicable => Executed.Count(s => s.Kind == ChangeKind.NotApplicable);
        public int Refused => Executed.Count(s => s.Kind == ChangeKind.Refused);
        public int Irreversible => Executed.Count(s => s.Kind == ChangeKind.Irreversible && !s.IsError);
        public int Failed => Executed.Count(s => s.IsError);
    }

    // ---------------- PLAN (read-only dry run) ----------------

    public List<PlannedStep> Plan(CatalogEntry entry)
    {
        var steps = new List<PlannedStep>();
        foreach (var op in entry.Payload)
        {
            try { steps.Add(PlanOp(op)); }
            catch (Exception ex)
            {
                steps.Add(new PlannedStep(op.Op, Describe(op), ChangeKind.Refused, Loc.Tr($"сбой пробы плана: {ex.Message}")));
            }
        }
        return steps;
    }

    private PlannedStep PlanOp(CatalogOp op) => op.Op switch
    {
        "registry" => PlanRegistry(op),
        "service" => PlanService(op),
        "task" => PlanTask(op),
        "appx" => PlanAppx(op),
        _ => throw new InvalidOperationException($"Unknown op type: {op.Op}"),
    };

    private PlannedStep PlanRegistry(CatalogOp op)
    {
        var target = $"{op.Path}\\{op.Name}";
        var live = RegistryService.ReadValue(op.Path!, op.Name!);
        if (live is null)
            return new PlannedStep("registry", target, op.Remove ? ChangeKind.NotApplicable : ChangeKind.Change,
                op.Remove ? Loc.Tr("ключа реестра нет") : Loc.Tr("значение будет создано"));
        if (op.Remove)
            return new PlannedStep("registry", target, live.Existed ? ChangeKind.Change : ChangeKind.Skip,
                live.Existed ? Loc.Tr("значение будет удалено") : Loc.Tr("значение уже отсутствует"));

        var raw = RegistryService.ToRawValue(ParseRegType(op.Type!), op.Value!);
        var equal = live.Existed && RegistryService.SameValue(live.Kind, live.Raw, raw);
        return new PlannedStep("registry", target, equal ? ChangeKind.Skip : ChangeKind.Change,
            equal ? Loc.Tr("уже в целевом состоянии") : Loc.Tr($"живое {RegistryService.FormatValue(live.Raw)} -> цель {RegistryService.FormatValue(raw)}"));
    }

    private PlannedStep PlanService(CatalogOp op)
    {
        if (op.StartNow == true)
        {
            var t = $"service {op.Name} -> started now";
            try
            {
                var snap = _services.Read(op.Name!);
                return new PlannedStep("service", t, snap.WasRunning ? ChangeKind.Skip : ChangeKind.Change,
                    Loc.Tr($"сейчас: запущена={snap.WasRunning}"));
            }
            catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorServiceDoesNotExist)
            {
                return new PlannedStep("service", t, ChangeKind.NotApplicable, Loc.Tr("службы нет на этой машине"));
            }
            catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorAccessDenied)
            {
                return new PlannedStep("service", t, ChangeKind.Refused, Loc.Tr("служба не читается (нет доступа)"));
            }
        }

        var target = $"service {op.Name} -> {op.Startup}";
        var targetStart = ParseStartType(op.Startup!);
        if (targetStart == ServiceStartType.Disabled && ServiceManager.IsProtected(op.Name!))
            return new PlannedStep("service", target, ChangeKind.Refused,
                Loc.Tr("защищённая служба: отключение запрещено"));
        try
        {
            var snap = _services.Read(op.Name!);
            var equal = snap.Start == targetStart && !(snap.WasRunning && targetStart == ServiceStartType.Disabled);
            return new PlannedStep("service", target, equal ? ChangeKind.Skip : ChangeKind.Change,
                Loc.Tr($"сейчас: {snap.Start}, отложенный автозапуск={snap.DelayedAutoStart}, запущена={snap.WasRunning}"));
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorServiceDoesNotExist)
        {
            return new PlannedStep("service", target, ChangeKind.NotApplicable, Loc.Tr("службы нет на этой машине"));
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorAccessDenied)
        {
            return new PlannedStep("service", target, ChangeKind.Refused, Loc.Tr("служба не читается (нет доступа)"));
        }
    }

    /// <summary>Audit S10: apps entries are planned too - the pre-flight "nothing to change"
    /// check and the preview page no longer fail with "Unknown op type: appx". Removal is
    /// honest about being irreversible; a package not installed for this user is
    /// NotApplicable, and the same refusals as the apply path are reported up front.</summary>
    private PlannedStep PlanAppx(CatalogOp op)
    {
        var name = op.Package!;
        var target = $"appx {name}";
        if (AppxService.IsProtected(name))
            return new PlannedStep("appx", target, ChangeKind.Refused, Loc.Tr("ЗАЩИТА: пакет в белом списке системных пакетов"));
        if (Platform.UserContext.IsRedirected)
            return new PlannedStep("appx", target, ChangeKind.Refused,
                Loc.Tr("агент запущен под другой учётной записью администратора: приложение удаляется только для неё"));
        try
        {
            return _appx.FindInstalled([name]).Count == 0
                ? new PlannedStep("appx", target, ChangeKind.NotApplicable, Loc.Tr("пакет не установлен для текущего пользователя"))
                : new PlannedStep("appx", target, ChangeKind.Irreversible,
                    op.Deprovision ? Loc.Tr("будет удалено и депровижинено (отката нет)") : Loc.Tr("будет удалено (отката нет)"));
        }
        catch (Exception ex)
        {
            return new PlannedStep("appx", target, ChangeKind.Refused, Loc.Tr($"не удалось прочитать пакеты: {ex.Message}"));
        }
    }

    private PlannedStep PlanTask(CatalogOp op)
    {
        var target = $"task {op.Path} -> {op.State}";
        try
        {
            var states = _tasks.ReadStates(op.Path!);
            var enable = op.State == "Enabled";
            var mismatches = states.Count(t => t.Enabled != enable);
            return new PlannedStep("task", target, mismatches == 0 ? ChangeKind.Skip : ChangeKind.Change,
                Loc.Tr($"найдено задач: {states.Count}, к изменению: {mismatches}"));
        }
        catch (Exception ex) when (ex.HResult is unchecked((int)0x80070002) or unchecked((int)0x8007007B))
        {
            return new PlannedStep("task", target, ChangeKind.NotApplicable, Loc.Tr("задачи или папки нет на этой машине"));
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070005))
        {
            return new PlannedStep("task", target, ChangeKind.Refused, Loc.Tr("задача не читается (нет доступа)"));
        }
    }

    // ---------------- EXECUTE ----------------

    public sealed class BatchReport
    {
        public Guid SessionId { get; init; }
        public string RestorePointNote { get; init; } = "";
        public string? BackupFolder { get; init; }
        public List<EntryReport> Entries { get; init; } = [];
        /// <summary>Н-2б: journal integrity degradation, null when healthy - shown in the UI.</summary>
        public string? JournalNote { get; init; }
    }

    public EntryReport Execute(CatalogEntry entry) =>
        ExecuteBatch([entry]).Entries[0];

    /// <summary>
    /// Applies several catalog entries as ONE operation: one .reg backup of every
    /// touched key, one restore point and ONE journal session, so "revert last session"
    /// undoes the whole click.
    /// Gates (audit H-3), checked BEFORE the journal session starts - a stopped batch
    /// leaves neither mutations nor empty session files:
    ///   1. if any affected key exists, its .reg export must succeed;
    ///   2. the restore point must be created and verified - except when Windows refuses
    ///      (24 h limit / policy) while a fresh point already exists, in which case the
    ///      protection goal is already met and the run proceeds with an honest note.
    /// </summary>
    /// <param name="progress">Entries done and entries total, called after every entry.</param>
    /// <param name="cancelled">P1-5: checked before every entry. A batch is a sequence of
    /// independent entries, so stopping between them is safe - the entries already applied
    /// stay in the journal session and are reverted normally by "откат".</param>
    public BatchReport ExecuteBatch(IReadOnlyList<CatalogEntry> entries,
        Action<int, int>? progress = null, Func<bool>? cancelled = null) =>
        ExecuteBatchCore(entries, Plan, progress, cancelled);

    // Test boundary: a supplied read-only plan allows safety gates to be exercised
    // without touching the registry, SCM or Task Scheduler at all.
    internal BatchReport ExecuteBatchCore(IReadOnlyList<CatalogEntry> entries,
        Func<CatalogEntry, List<PlannedStep>> plan, Action<int, int>? progress = null, Func<bool>? cancelled = null)
    {
        if (entries.Count == 0) throw new ArgumentException("no catalog entries to apply", nameof(entries));
        var label = entries.Count == 1 ? entries[0].Id : $"batch-{entries.Count}";

        // round-3 item 2: a TAMPERED journal key means every recorded before-state is
        // unverifiable - even an apparently empty request must not hide tampering.
        if (_journal.Mac.State == Wc.Core.Journal.JournalMac.MacState.Tampered)
            throw new SafetyGateException(
                Loc.Tr("пакет остановлен: журнал отката скомпрометирован (") + _journal.Mac.DegradationNote +
                Loc.Tr("). Применение невозможно до разбора - изменения НЕ применены"));

        // Audit S4: when every operation is already in the target state, do not create a
        // restore point (rotation would delete the user's history), a .reg backup or an
        // empty journal session - "revert last" must never land on a session with nothing
        // in it. The plan is the same read-only probe the UI shows. Audit 29.11 §6: a
        // REFUSED step can never mutate either (protection refused it at plan time), so a
        // batch whose every step is Skip/NotApplicable/Refused takes the same early exit.
        var planned = entries.Select(e => (Entry: e, Steps: plan(e))).ToList();
        if (planned.All(p => p.Steps.All(s => s.Kind is ChangeKind.Skip
            or ChangeKind.NotApplicable or ChangeKind.Refused)))
        {
            var noopNote = Loc.Tr("не требуется: настройки уже в целевом состоянии");
            return new BatchReport
            {
                SessionId = Guid.Empty,
                RestorePointNote = noopNote,
                BackupFolder = null,
                Entries = planned.Select(p => new EntryReport
                {
                    SessionId = Guid.Empty,
                    EntryId = p.Entry.Id,
                    Title = CatalogText.Title(p.Entry),
                    ChangeSet = new ChangeSet(),
                    Executed = p.Steps,
                    BackupFolder = null,
                    RestorePointNote = noopNote,
                }).ToList(),
                JournalNote = NullIfEmpty(_journal.Mac.DegradationNote),
            };
        }

        // A read-only no-op can be reported without a key. Anything else needs a
        // verifiable journal BEFORE even requesting a backup or a restore point.
        RequireJournalForMutation();

        // gate 1: targeted .reg backup of every key that exists about to change
        var keys = entries.SelectMany(e => e.Payload)
            .Where(p => p.Op == "registry" && !string.IsNullOrEmpty(p.Path))
            .Select(p => p.Path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var backupFolder = (string?)null;
        if (keys.Count > 0)
        {
            var backup = _backups.Export(keys, label);
            RequireCompleteBackup(backup);
            backupFolder = backup.Folder;
        }

        // gate 2: restore point must exist before mutations (shared with the
        // maintenance/debloat jobs - A2)
        var rpNote = RestorePointGate.Check(_restorePoint(), label, Loc.Tr("Изменения НЕ применены")).Note;

        var sessionId = _journal.StartSession();

        var reports = new List<EntryReport>();
        for (var entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            if (cancelled?.Invoke() == true) break; // the rest of the batch never runs
            var entry = entries[entryIndex];
            var cs = new ChangeSet();
            var executed = new List<PlannedStep>();
            foreach (var op in entry.Payload)
            {
                try
                {
                    _journal.ActiveCatalogEntry = entry.Id;
                    var change = ApplyOp(cs, op);
                    executed.Add(new PlannedStep(op.Op, change.Target, change.Kind, change.Detail, change.IsError));
                }
                catch (InvalidOperationException ex)
                {
                    // verify-after-apply failures: the change happened but could not be confirmed.
                    executed.Add(new PlannedStep(op.Op, Describe(op), ChangeKind.Irreversible,
                        $"post-apply verification failed: {ex.Message}", IsError: true));
                }
                catch (Exception ex)
                {
                    // Any other failure must not abort the rest of the entry or the batch:
                    // the step is reported; a half-done mutation stays Pending in the
                    // journal with its intended state and is covered by the revert.
                    executed.Add(new PlannedStep(op.Op, Describe(op), ChangeKind.Refused,
                        $"error: {ex.GetType().Name}: {ex.Message}", IsError: true));
                }
                finally { _journal.ActiveCatalogEntry = ""; }
            }

            // M-11: for Defender policy entries the outcome must reflect the EFFECT,
            // not the registry write: Tamper Protection makes Windows ignore these
            // policies while the protection stays on.
            var expectOff = IsDefenderRealtimeEntry(entry, out var isMatch);
            if (isMatch)
                ReflectDefenderEffect(executed, expectOff, Wc.Core.Status.SystemStatusService.DefenderRealtimeBit());

            reports.Add(new EntryReport
            {
                SessionId = sessionId,
                EntryId = entry.Id,
                Title = CatalogText.Title(entry),
                ChangeSet = cs,
                Executed = executed,
                BackupFolder = backupFolder,
                RestorePointNote = rpNote,
            });
            progress?.Invoke(entryIndex + 1, entries.Count);
        }

        _journal.Prune();
        return new BatchReport
        {
            SessionId = sessionId,
            RestorePointNote = rpNote,
            BackupFolder = backupFolder,
            Entries = reports,
            JournalNote = NullIfEmpty(_journal.Mac.DegradationNote),
        };
    }

    internal void RequireJournalForMutation()
    {
        if (!_journalEnabled || !_journal.Mac.CanSign || !_journal.Mac.CanVerify)
            throw new SafetyGateException(Loc.Tr("пакет остановлен: проверяемый журнал отката недоступен, изменения НЕ применены"));
    }

    internal static void RequireCompleteBackup(RegistryBackupService.BackupOutcome backup)
    {
        if (backup.ExistingKeys > 0 && backup.Exported == 0)
            throw new SafetyGateException(
                Loc.Tr($"пакет остановлен: .reg-бэкап не создан ({backup.ExistingKeys} затронутых ключей), изменения НЕ применены"));
        if (!backup.Complete)
            throw new SafetyGateException(
                Loc.Tr($"пакет остановлен: .reg-бэкап неполный (экспортировано {backup.Exported} из {backup.ExistingKeys}; неизвестно: {backup.UnknownKeys}), изменения НЕ применены"));
    }

    private Change ApplyOp(ChangeSet cs, CatalogOp op) => op.Op switch
    {
        "registry" => _registry.Write(cs, op.Path!, op.Name!, ParseRegType(op.Type!), op.Value ?? "", op.Remove),
        "service" when op.StartNow == true => _services.StartNow(cs, op.Name!),
        // Disabling a telemetry service must also stop it now - otherwise it keeps
        // running (and collecting) until the next reboot.
        "service" => _services.SetStartup(cs, op.Name!, ParseStartType(op.Startup!),
            stopIfRunning: ParseStartType(op.Startup!) == ServiceStartType.Disabled),
        "task" => _tasks.SetState(cs, op.Path!, op.State == "Enabled"),
        "appx" => _appx.Remove(cs, op.Package!, op.Deprovision),
        _ => throw new InvalidOperationException($"Unknown op type: {op.Op}"),
    };

    // ---------------- REVERT (journal-based, works across sessions) ----------------

    public List<ChangeSet.RevertItem> RevertSession(Guid sessionId) =>
        RevertSessionCore(sessionId, CreateRevertStep);

    internal List<ChangeSet.RevertItem> RevertSessionCore(Guid sessionId, Func<JournalEntry, IRevertStep> createStep)
    {
        if (!_journal.Mac.CanVerify)
            throw new InvalidOperationException(Loc.Tr("откат запрещён: подпись журнала проверить невозможно"));
        if (!_journal.TryLoadSession(sessionId, out var entries, out var reason))
            throw new InvalidOperationException(
                Loc.Tr($"Journal session не загружена и откат запрещён ({reason ?? "not found"}): {sessionId}"));

        var items = new List<ChangeSet.RevertItem>();
        var statusUpdates = new List<(Guid EntryId, string Status)>();
        // Conflicts and failed recovery attempts are NOT terminal. The same safe step
        // checks live before/after again on retry; no forced restoration is inferred.
        foreach (var e in Enumerable.Reverse(entries))
        {
            if (e.Status == "Refused" || (e.Status == "Reverted" && e.OpType != "appx"))
                continue;

            ChangeSet.RevertItem item;
            if (e.OpType == "appx")
                item = new(e.Target, RevertOutcome.IrreversibleByDesign,
                    "AppX removal is irreversible by design - no revert step");
            else if (e.Status is not ("Applied" or "Pending" or "Failed" or "Conflict" or "RevertFailed")
                     || e.AfterJson is null)
                item = new(e.Target, RevertOutcome.Failed,
                    Loc.Tr("запись отката неполна или имеет неизвестный статус; изменение не выполнялось"));
            else
            {
                try
                {
                    var step = createStep(e);
                    item = new(e.Target, step.Revert(), step.Description);
                }
                catch (Exception ex)
                {
                    item = new(e.Target, RevertOutcome.Failed, ex.Message);
                }
            }

            var status = item.Outcome switch
            {
                RevertOutcome.Restored or RevertOutcome.AlreadyRestored => "Reverted",
                RevertOutcome.Conflict => "Conflict",
                RevertOutcome.IrreversibleByDesign => "Irreversible",
                _ => "RevertFailed",
            };
            if (status != e.Status) statusUpdates.Add((e.Id, status));
            items.Add(item);
        }
        if (statusUpdates.Count > 0)
        {
            try { _journal.SetStatuses(sessionId, statusUpdates); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            {
                // Never discard the outcomes of OS steps that already ran just because the
                // status note could not be persisted afterwards. Surface the degraded journal
                // state explicitly as a non-success receipt item.
                items.Add(new ChangeSet.RevertItem($"journal {sessionId}", RevertOutcome.Failed,
                    Loc.Tr("откат выполнен по указанным элементам, но статусы журнала не сохранены на диск — проверьте журнал перед повторным откатом: ") + ex.Message));
            }
        }
        return items;
    }

    internal static IRevertStep CreateRevertStep(JournalEntry e) => e.OpType switch
    {
        "registry" => RegistryService.DeserializeStep(e.BeforeJson, e.AfterJson!),
        "service" when e.Intent == ServiceManager.StartNowIntent => new ServiceStartRevertStep(
            JsonSerializer.Deserialize<ServiceOpData>(e.BeforeJson)!,
            JsonSerializer.Deserialize<ServiceOpData>(e.AfterJson!)!),
        "service" => new ServiceRevertStep(
            JsonSerializer.Deserialize<ServiceOpData>(e.BeforeJson)!,
            JsonSerializer.Deserialize<ServiceOpData>(e.AfterJson!)!),
        "task" => new TaskRevertStep(
            JsonSerializer.Deserialize<TaskOpData>(e.BeforeJson)!,
            JsonSerializer.Deserialize<TaskOpData>(e.AfterJson!)!),
        "dns" => CreateDnsRevertStep(e),
        "hosts" => CreateHostsRevertStep(e),
        // Plan v2: reversible operations that record their own before/after JSON
        "knownfolder" => new Systems.KnownFolderRevertStep(
            JsonSerializer.Deserialize<Systems.KnownFolderData>(e.BeforeJson)!,
            ReadFolderPlan(e)),
        "doh" => new Network.DohRevertStep(
            JsonSerializer.Deserialize<Network.DohEntry[]>(e.BeforeJson) ?? [],
            JsonSerializer.Deserialize<Network.DohEntry[]>(e.AfterJson!) ?? []),
        "wallpaper" => new Systems.WallpaperRevertStep(
            JsonSerializer.Deserialize<Systems.WallpaperData>(e.BeforeJson)!,
            JsonSerializer.Deserialize<Systems.WallpaperData>(e.AfterJson!)!),
        "powerplan" => new Systems.PowerPlanRevertStep(
            JsonSerializer.Deserialize<Systems.PowerPlanOpData>(e.BeforeJson)!,
            JsonSerializer.Deserialize<Systems.PowerPlanOpData>(e.AfterJson!)!),
        _ => throw new InvalidOperationException($"Unknown journalled op type: {e.OpType}"),
    };

    private static Systems.KnownFolderData ReadFolderPlan(JournalEntry entry)
    {
        var after = JsonSerializer.Deserialize<Systems.KnownFolderData>(entry.AfterJson!)!;
        // Before the move-plan marker, only a completed operation could prove that
        // no files were moved. A pending or failed legacy move needs manual review.
        return entry.Status == "Applied" && after.MoveRequested is null && after.Moved is null
            ? after with { MoveRequested = false } : after;
    }

    private static IRevertStep CreateDnsRevertStep(JournalEntry e)
    {
        var before = JsonSerializer.Deserialize<Network.DnsOpData>(e.BeforeJson)!;
        var after = JsonSerializer.Deserialize<Network.DnsOpData>(e.AfterJson!)!;
        return new Network.DnsRevertStep(before, after);
    }

    private static IRevertStep CreateHostsRevertStep(JournalEntry e)
    {
        var before = JsonSerializer.Deserialize<Network.HostsOpData>(e.BeforeJson)!;
        var after = JsonSerializer.Deserialize<Network.HostsOpData>(e.AfterJson!)!;
        return new Network.HostsRevertStep(before, after);
    }

    // ---------------- Defender effect honesty (M-11) ----------------

    /// <summary>True when the entry touches the Defender realtime kill-switches.
    /// <paramref name="isMatch"/> also tells whether the entry turns protection OFF
    /// (writes 1) or restores it (removes / writes 0).</summary>
    private static bool IsDefenderRealtimeEntry(CatalogEntry entry, out bool isMatch)
    {
        isMatch = false;
        var expectOff = false;
        foreach (var p in entry.Payload)
        {
            if (p.Op != "registry" || p.Name is not ("DisableAntiSpyware" or "DisableRealtimeMonitoring")
                || p.Path?.Contains("Windows Defender", StringComparison.OrdinalIgnoreCase) != true)
                continue;
            isMatch = true;
            expectOff |= p.Remove != true && p.Value == "1";
        }
        return expectOff;
    }

    /// <summary>Pure decision (unit-testable): when the actual protection state does not
    /// match the goal, the defender steps are reported as "applied but not effective"
    /// instead of a green Applied. Unknown probe (-1) leaves the report untouched.</summary>
    internal static void ReflectDefenderEffect(List<PlannedStep> executed, bool expectOff, int actualRealtimeBit)
    {
        if (actualRealtimeBit < 0) return;
        var goalMet = expectOff ? actualRealtimeBit == 0 : actualRealtimeBit == 1;
        if (goalMet) return;
        for (var i = 0; i < executed.Count; i++)
        {
            if (executed[i].Kind != ChangeKind.Change
                || !executed[i].Target.Contains("Windows Defender", StringComparison.OrdinalIgnoreCase))
                continue;
            executed[i] = executed[i] with
            {
                Kind = ChangeKind.Irreversible,
                IsError = true,
                Reason = expectOff
                    ? Loc.Tr("политика записана, но RealTimeProtection всё ещё ВКЛЮЧЁН — Windows игнорирует её, пока включена Tamper Protection; защита НЕ выключена")
                    : Loc.Tr("политика записана, но RealTimeProtection всё ещё ВЫКЛЮЧЕН — защита не вернулась (перезагрузите ПК или запустите WinDefend)"),
            };
        }
    }

    // ---------------- parsing helpers ----------------

    internal static RegistryValueKind ParseRegType(string type) => type switch
    {
        "dword" => RegistryValueKind.DWord,
        "qword" => RegistryValueKind.QWord,
        "string" => RegistryValueKind.String,
        "expandstring" => RegistryValueKind.ExpandString,
        "multistring" => RegistryValueKind.MultiString,
        "binary" => RegistryValueKind.Binary,
        _ => throw new InvalidOperationException($"Unknown registry value type: {type}"),
    };

    internal static ServiceStartType ParseStartType(string startup) => startup switch
    {
        "Automatic" => ServiceStartType.Automatic,
        "Manual" => ServiceStartType.Manual,
        "Disabled" => ServiceStartType.Disabled,
        _ => throw new InvalidOperationException($"Unknown service startup: {startup}"),
    };

    private static string Describe(CatalogOp op) => op.Op switch
    {
        "registry" => $"{op.Path}\\{op.Name}",
        "service" => $"service {op.Name}",
        "task" => $"task {op.Path}",
        _ => op.Op,
    };

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
