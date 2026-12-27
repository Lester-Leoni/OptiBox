using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Wc.Core.Clean;

public sealed record SkippedRule(string RuleId, string Title, string Reason);

public sealed record CleanItem(string Id, string RuleId, string RuleTitle, string Path, long Bytes, DateTime LastWriteUtc)
{
    public CleanFileIdentity? Identity { get; init; }
}

/// <summary>Read-only result of Analyze. Clean() accepts ONLY item ids from a live
/// scan (session gating: unknown ids fail closed, Kudu pattern).</summary>
public sealed class CleanScan
{
    public string? TargetUserSid { get; init; }
    public Guid SessionId { get; init; } = Guid.NewGuid();
    public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
    public required IReadOnlyList<CleanItem> Items { get; init; }
    public required IReadOnlyList<string> MissingPaths { get; init; }
    public required IReadOnlyList<string> RejectedPaths { get; init; }
    /// <summary>Rules not scanned at all (e.g. their browser is running), with the reason.</summary>
    public IReadOnlyList<SkippedRule> SkippedRules { get; init; } = [];
    public bool Truncated { get; init; }
    /// <summary>P1-5: the scan was stopped by the user before it finished.</summary>
    public bool Cancelled { get; init; }
    public long TotalBytes => Items.Sum(i => i.Bytes);
}

public enum CleanOutcome
{
    DeletedRecycled, DeletedPermanent,
    SkippedChanged,   // file changed after the scan (re-measure mismatch) - never touched
    SkippedLocked, SkippedDenied,
    SkippedRunning,   // M-7: the rule's browser was started after the scan - whole rule skipped
    SkippedExcluded,  // user keep-list
    SkippedUnsafe,    // path resolves elsewhere now (junction/symlink swap) or became a reparse point
    SkippedCancelled, // P1-5: the user pressed ОТМЕНА - this file was never touched
    SkippedAuditUnavailable, // P2-2: permanent deletion refused because write-ahead audit could not be written
    NotInSession,     // id not from this scan - fail closed
    Missing,
    Failed,
}

public sealed record CleanReceiptItem(CleanOutcome Outcome, string Path, long Bytes, string Detail);

public sealed class CleanReceipt
{
    public required IReadOnlyList<CleanReceiptItem> Items { get; init; }
    /// <summary>Bytes permanently deleted from disk (never includes Recycle Bin moves).</summary>
    public long FreedBytes => Items.Where(i => i.Outcome == CleanOutcome.DeletedPermanent).Sum(i => i.Bytes);
    /// <summary>Bytes confirmed moved to the Windows Recycle Bin (space remains used until emptied).</summary>
    public long RecycledBytes => Items.Where(i => i.Outcome == CleanOutcome.DeletedRecycled).Sum(i => i.Bytes);
    /// <summary>Observed free-space delta on touched volumes across the clean pass (bytes), if measurable.</summary>
    public long? ObservedFreeSpaceDeltaBytes { get; init; }
    /// <summary>P2-2: permanent files skipped because write-ahead audit could not be recorded.</summary>
    public int AuditSkippedCount => Items.Count(i => i.Outcome == CleanOutcome.SkippedAuditUnavailable);
    /// <summary>P2-2: best-effort audit write failures (e.g. Recycle or post-delete record).</summary>
    public int AuditWriteFailures { get; init; }
}

/// <summary>
/// Analyze → Clean, the only way files get deleted (FluentCleaner pattern):
/// Analyze is read-only with sizes; Clean accepts opaque item ids from a live scan,
/// re-measures every file immediately before deletion, probes DELETE access, and
/// recycles by default. Honest gigabytes: locked or changed files are reported, not promised.
/// </summary>
public sealed class CleanEngine
{
    private readonly SafeDeleter _deleter;

    /// <summary>P2-4: short cache window for process checks within a single Clean pass.</summary>
    internal static readonly TimeSpan ProcessCheckWindow = TimeSpan.FromMilliseconds(500);
    internal Func<DateTime> UtcNow { get; set; } = static () => DateTime.UtcNow;

    internal SafeDeleter Deleter => _deleter;
    internal Func<bool> IsPendingReboot { get; set; } = static () => Status.PendingReboot.Read().Pending;
    public CleanEngine(SafeDeleter? deleter = null) => _deleter = deleter ?? new SafeDeleter();

    private const string CleanMutexName = @"Local\OptiBox.Clean";

    /// <param name="progress">Rules done and rules total, called after every rule.</param>
    /// <param name="cancelled">P1-5: checked before every rule; true ends the scan early and
    /// marks the result <see cref="CleanScan.Cancelled"/>.</param>
    public CleanScan Analyze(IEnumerable<CleanRule> rules, IReadOnlyCollection<string>? exclusions = null,
        Action<int, int>? progress = null, Func<bool>? cancelled = null, Action<int, long>? itemProgress = null)
    {
        var ruleList = rules.ToList();
        var cancelledEarly = false;
        var items = new List<CleanItem>();
        long scannedBytes = 0;
        var missing = new List<string>();
        var rejected = new List<string>();
        var truncatedAny = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // overlapping rules: one item per file

        var skippedRules = new List<SkippedRule>();

        var pendingReboot = IsPendingReboot();
        for (var ruleIndex = 0; ruleIndex < ruleList.Count; ruleIndex++)
        {
            if (cancelled?.Invoke() == true) { cancelledEarly = true; break; }
            var rule = ruleList[ruleIndex];
            if (rule.SkipIfPendingReboot && pendingReboot)
            {
                skippedRules.Add(new SkippedRule(rule.Id, CatalogText.Title(rule),
                    Loc.Tr("требуется перезагрузка Windows — правило пропущено до перезагрузки")));
                continue;
            }
            var running = RunningBlockers(rule.SkipIfRunning);
            if (running.Count > 0)
            {
                skippedRules.Add(new SkippedRule(rule.Id, CatalogText.Title(rule), Loc.Tr($"запущено: {string.Join(", ", running)}")));
                continue;
            }

            foreach (var tp in rule.Paths)
            {
                IReadOnlyList<string> expanded;
                try { expanded = PathResolver.Expand(tp.Path); }
                catch (ArgumentException ex)
                {
                    rejected.Add($"{tp.Path} ({ex.Message})");
                    continue;
                }
                var isWildcard = tp.Path.Contains('*');
                if (isWildcard && expanded.All(p => !Directory.Exists(p)))
                {
                    missing.Add(PathResolver.Resolve(tp.Path));
                    continue;
                }

                foreach (var resolved in expanded)
                {
                    if (!DeletionPathPolicy.IsAllowed(resolved, out var reason))
                    {
                        rejected.Add($"{resolved} ({reason})");
                        continue;
                    }
                    if (!Directory.Exists(resolved))
                    {
                        if (!isWildcard) missing.Add(resolved); // profiles without this cache folder are normal
                        continue;
                    }
                    // One cap for the WHOLE scan (not per root), shared across all rules.
                    var (files, truncated) = FileScanner.Scan(resolved, tp.MinAgeDays, exclusions,
                        FileScanner.MaxFiles - items.Count, cancelled);
                    foreach (var f in files)
                    {
                        if (cancelled?.Invoke() == true) { cancelledEarly = true; break; }
                        if (!seen.Add(f.Path)) continue;
                        var identity = SafeDeleter.CaptureIdentity(f.Path, f.Length, f.LastWriteUtc);
                        if (identity is null)
                        {
                            // Never put an unidentifiable object on an executable plan.
                            if (rejected.Count < 100) rejected.Add($"{f.Path} (file identity unavailable)");
                            continue;
                        }
                        items.Add(new CleanItem(ItemId(f.Path), rule.Id, CatalogText.Title(rule), f.Path, f.Length, f.LastWriteUtc)
                            { Identity = identity });
                        scannedBytes += f.Length;
                        if (items.Count % 64 == 0) itemProgress?.Invoke(items.Count, scannedBytes);
                    }
                    truncatedAny |= truncated;
                    itemProgress?.Invoke(items.Count, scannedBytes);
                    if (cancelled?.Invoke() == true) { cancelledEarly = true; break; }
                }
                if (cancelledEarly) break;
            }
            progress?.Invoke(ruleIndex + 1, ruleList.Count);
        }
        return new CleanScan
        {
            TargetUserSid = Platform.UserContext.TargetSid ?? Platform.UserContext.CurrentProcessSid(),
            Items = items,
            MissingPaths = missing,
            RejectedPaths = rejected,
            SkippedRules = skippedRules,
            Truncated = truncatedAny,
            Cancelled = cancelledEarly,
        };
    }

    /// <summary>Overridable for tests; default = live process list.</summary>
    public Func<string, bool> IsProcessRunning { get; init; } = DefaultIsRunning;

    private static bool DefaultIsRunning(string imageName)
    {
        var name = imageName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? imageName[..^4] : imageName;
        var procs = System.Diagnostics.Process.GetProcessesByName(name);
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    private List<string> RunningBlockers(IReadOnlyCollection<string>? images)
    {
        var running = new List<string>();
        if (images is null) return running;
        foreach (var img in images)
            if (!string.IsNullOrWhiteSpace(img) && IsProcessRunning(img)) running.Add(img);
        return running;
    }

    /// <param name="progress">Files done and files total of the deletion pass.</param>
    /// <param name="cancelled">P1-5: checked before every file and every recycle chunk; true
    /// stops the deletion and the remaining files get <see cref="CleanOutcome.SkippedCancelled"/>.</param>
    public CleanReceipt Clean(CleanScan scan, IReadOnlyList<CleanRule> rules, IEnumerable<string> itemIds,
        DeleteMode mode = DeleteMode.Recycle, IReadOnlyCollection<string>? exclusions = null,
        Action<int, int>? progress = null, Func<bool>? cancelled = null, nint recycleWarningOwner = default)
    {
        // One deletion pass per Windows session: concurrent GUI, CLI and elevated agents must
        // not delete the same scan items or race on audit-log rotation.
        using var mutex = new Mutex(initiallyOwned: false, CleanMutexName);
        var ownsMutex = false;
        try
        {
            try { ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(20)); }
            catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex)
                throw new InvalidOperationException(Loc.Tr("Очистка уже выполняется другим процессом OptiBox — повторите после её завершения."));
            return CleanCore(scan, rules, itemIds, mode, exclusions, progress, cancelled, recycleWarningOwner);
        }
        finally
        {
            if (ownsMutex) mutex.ReleaseMutex();
        }
    }

    private CleanReceipt CleanCore(CleanScan scan, IReadOnlyList<CleanRule> rules, IEnumerable<string> itemIds,
        DeleteMode mode, IReadOnlyCollection<string>? exclusions,
        Action<int, int>? progress, Func<bool>? cancelled, nint recycleWarningOwner)
    {
        if (scan.Cancelled) throw new InvalidOperationException(Loc.Tr("Проверка была остановлена. Повторите её."));
        if (mode is not (DeleteMode.Permanent or DeleteMode.Recycle))
            throw new ArgumentOutOfRangeException(nameof(mode));
        var map = scan.Items.ToDictionary(i => i.Id, i => i, StringComparer.Ordinal);

        // M-7: SkipIfRunning was only checked in Analyze. A browser started AFTER the scan
        // must not have its cache deleted underneath it (locked files at best, corrupted
        // cache index at worst) - the whole rule is skipped again, with a receipt reason.
        var rulesById = rules.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal);
        var blockedRules = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var processCache = new ConcurrentDictionary<string, (bool Running, long CheckedAtTicks)>(StringComparer.OrdinalIgnoreCase);

        bool IsProcessRunningCached(string image)
        {
            var nowTicks = UtcNow().Ticks;
            if (processCache.TryGetValue(image, out var cached) &&
                nowTicks - cached.CheckedAtTicks < ProcessCheckWindow.Ticks)
            {
                return cached.Running;
            }
            var running = IsProcessRunning(image);
            processCache[image] = (running, nowTicks);
            return running;
        }

        var pendingReboot = IsPendingReboot();
        foreach (var r in rules)
        {
            if ((r.SkipIfPendingReboot && pendingReboot) || r.SkipIfRunning.Any(IsProcessRunningCached))
                blockedRules.TryAdd(r.Id, 0);
        }

        bool IsRuleBlockedNow(string ruleId)
        {
            if (blockedRules.ContainsKey(ruleId)) return true;
            if (rulesById.TryGetValue(ruleId, out var r) &&
                ((r.SkipIfPendingReboot && IsPendingReboot()) || r.SkipIfRunning.Any(IsProcessRunningCached)))
            {
                blockedRules.TryAdd(ruleId, 0);
                return true;
            }
            return false;
        }

        _deleter.ResetAuditFailures();
        var receipts = new List<CleanReceiptItem>();
        var verified = new List<CleanItem>();

        // Audit S1: an item is deletable only inside a root that its OWN rule resolves to
        // right now. Ids are session-gated, but the persisted plan is a plain file in the
        // user's profile that a same-user process can rewrite; without this check a forged
        // item could point a rule at C:\Program Files and have the ELEVATED agent delete it.
        var ruleRoots = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            var roots = new List<string>();
            foreach (var tp in rule.Paths)
            {
                try { roots.AddRange(PathResolver.Expand(tp.Path)); }
                catch (ArgumentException) { /* same rejection as Analyze: no root, no deletion */ }
            }
            ruleRoots[rule.Id] = roots;
        }

        var idList = itemIds.ToList();
        var touchedPaths = idList
            .Select(id => map.TryGetValue(id, out var it) ? it.Path : null)
            .Where(p => p is not null)
            .Cast<string>()
            .ToArray();
        var freeBefore = MeasureTotalFreeBytes(touchedPaths);
        for (var index = 0; index < idList.Count; index++)
        {
            if (cancelled?.Invoke() == true)
            {
                // P1-5: everything still in the plan is reported as skipped, never dropped
                foreach (var remainingId in idList.Skip(index))
                    receipts.Add(map.TryGetValue(remainingId, out var remaining)
                        ? new CleanReceiptItem(CleanOutcome.SkippedCancelled, remaining.Path, 0,
                            Loc.Tr("остановлено кнопкой ОТМЕНА — файл не тронут"))
                        : new CleanReceiptItem(CleanOutcome.NotInSession, "", 0,
                            "id is not from this scan session - fail closed"));
                break;
            }
            var id = idList[index];
            if (!map.TryGetValue(id, out var item))
            {
                receipts.Add(new CleanReceiptItem(CleanOutcome.NotInSession, "", 0,
                    "id is not from this scan session - fail closed"));
                continue;
            }
            if (IsRuleBlockedNow(item.RuleId))
            {
                receipts.Add(new CleanReceiptItem(CleanOutcome.SkippedRunning, item.Path, item.Bytes,
                    Loc.Tr("приложение запущено после сканирования — правило пропущено целиком")));
                continue;
            }
            if (PathPrefix.IsUnderAny(item.Path, exclusions))
            {
                receipts.Add(new CleanReceiptItem(CleanOutcome.SkippedExcluded, item.Path, item.Bytes, "user keep-list"));
                continue;
            }

            // re-measure immediately before deletion (Kudu recency revalidation)
            var info = new FileInfo(item.Path);
            if (!info.Exists)
            {
                receipts.Add(new CleanReceiptItem(CleanOutcome.Missing, item.Path, 0, "already gone"));
                continue;
            }
            if (!ruleRoots.TryGetValue(item.RuleId, out var roots))
            {
                // the plan names a rule the caller did not pass (the selection changed after
                // the scan, or the plan was edited): nothing happens for that item
                receipts.Add(new CleanReceiptItem(CleanOutcome.SkippedUnsafe, item.Path, item.Bytes,
                    Loc.Tr("правило этого элемента не входит в запрос на очистку — элемент плана не исполняется, файл не тронут")));
                continue;
            }
            if (!PathPrefix.IsUnderAny(item.Path, roots))
            {
                receipts.Add(new CleanReceiptItem(CleanOutcome.SkippedUnsafe, item.Path, item.Bytes,
                    Loc.Tr("путь вне корней своего правила — план очистки не соответствует каталогу, файл не тронут")));
                continue;
            }
            if (info.Length != item.Bytes || info.LastWriteTimeUtc != item.LastWriteUtc)
            {
                receipts.Add(new CleanReceiptItem(CleanOutcome.SkippedChanged, item.Path, 0,
                    "file changed since the scan - not touched"));
                continue;
            }

            if (mode == DeleteMode.Permanent)
            {
                // permanent deletion keeps the per-handle path (safest, needs no batching)
                var (outcome, bytes) = _deleter.DeletePermanent(item, scan.SessionId);
                var detail = outcome == DeleteOutcome.AuditUnavailable
                    ? Loc.Tr("аудит недоступен")
                    : outcome.ToString();
                receipts.Add(new CleanReceiptItem(ToReceipt(outcome), item.Path, bytes, detail));
            }
            else
            {
                // round-3 item 9: recycle goes through the BATCHED path - verify now,
                // one shell operation per chunk later (thousands of files: minutes -> seconds)
                var outcome = SafeDeleter.VerifyForRecycle(item);
                if (outcome == DeleteOutcome.Verified)
                    verified.Add(item);
                else
                    receipts.Add(new CleanReceiptItem(ToReceipt(outcome), item.Path, 0, outcome.ToString()));
            }
            var loopProgress = mode == DeleteMode.Recycle
                ? (int)((long)(index + 1) * 15 / Math.Max(1, idList.Count))
                : index + 1;
            var loopTotal = mode == DeleteMode.Recycle ? 100 : idList.Count;
            progress?.Invoke(loopProgress, loopTotal);
        }

        if (verified.Count > 0)
        {
            // round-4 item 4: the receipt is built from the ACTUAL per-file outcomes of
            // the batch - files the shell did not move are reported as Failed and are
            // NOT counted into FreedBytes
            var batch = _deleter.DeleteBatchRecycled(
                verified,
                scan.SessionId,
                progress is null ? null : (done, total) => progress(15 + (int)((long)done * 85 / Math.Max(1, total)), 100),
                cancelled: cancelled, recycleWarningOwner: recycleWarningOwner, isRuleBlocked: IsRuleBlockedNow,
                onChunkBoundary: () => processCache.Clear());
            foreach (var (path, outcome, bytes) in batch)
            {
                var detail = outcome switch
                {
                    DeleteOutcome.Failed => "recycle not confirmed",
                    DeleteOutcome.Running => Loc.Tr("приложение запущено после сканирования — правило пропущено целиком"),
                    _ => outcome.ToString(),
                };
                receipts.Add(new CleanReceiptItem(ToReceipt(outcome), path, bytes, detail));
            }
            // P1-5: a chunk-level cancel leaves files the shell never saw - say it per file
            var batchPaths = batch.Select(b => b.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in verified.Where(v => !batchPaths.Contains(v.Path)))
                receipts.Add(new CleanReceiptItem(CleanOutcome.SkippedCancelled, item.Path, 0,
                    Loc.Tr("остановлено кнопкой ОТМЕНА — файл не тронут")));
        }
        var freeAfter = freeBefore.HasValue ? MeasureTotalFreeBytes(touchedPaths) : null;
        return new CleanReceipt
        {
            Items = receipts,
            ObservedFreeSpaceDeltaBytes = freeBefore.HasValue && freeAfter.HasValue ? freeAfter.Value - freeBefore.Value : null,
            AuditWriteFailures = _deleter.AuditWriteFailures,
        };
    }

    private static long? MeasureTotalFreeBytes(IEnumerable<string> paths)
    {
        try
        {
            var roots = paths
                .Select(Path.GetPathRoot)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (roots.Length == 0) return null;
            long total = 0;
            foreach (var root in roots)
            {
                var drive = new DriveInfo(root!);
                if (!drive.IsReady) return null;
                total += drive.AvailableFreeSpace;
            }
            return total;
        }
        catch
        {
            return null;
        }
    }

    private static CleanOutcome ToReceipt(DeleteOutcome outcome) => outcome switch
    {
        DeleteOutcome.DeletedRecycled => CleanOutcome.DeletedRecycled,
        DeleteOutcome.DeletedPermanent => CleanOutcome.DeletedPermanent,
        DeleteOutcome.Changed => CleanOutcome.SkippedChanged,
        DeleteOutcome.Cancelled => CleanOutcome.SkippedCancelled,
        DeleteOutcome.Locked => CleanOutcome.SkippedLocked,
        DeleteOutcome.Denied => CleanOutcome.SkippedDenied,
        DeleteOutcome.Unsafe => CleanOutcome.SkippedUnsafe,
        DeleteOutcome.NotFound => CleanOutcome.Missing,
        DeleteOutcome.Running => CleanOutcome.SkippedRunning,
        DeleteOutcome.AuditUnavailable => CleanOutcome.SkippedAuditUnavailable,
        _ => CleanOutcome.Failed,
    };

    /// <summary>Opaque id (the UI never passes raw paths back - session gating).</summary>
    public static string ItemId(string path)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        return Convert.ToHexString(hash)[..32];
    }
}
