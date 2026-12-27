using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Text.Json;
using Wc.Core.Changes;

namespace Wc.Core.Journal;

/// <summary>Journal-first contract for primitives: the "before" state is persisted
/// BEFORE the mutation happens; the entry is completed with the after-state afterwards.
/// A crash between mutation and Complete still leaves the before-state in the journal
/// as a Pending entry (Kudu pending→ready pattern).</summary>
public interface IJournalSink
{
    /// <summary>Persists a Pending entry and returns its id. <paramref name="intendedAfterJson"/>
    /// is the target state; it lets a crashed (still Pending) entry be reverted later.</summary>
    string RecordPending(string opType, string target, string beforeJson, string intent, string? intendedAfterJson = null);

    /// <summary>Completes a Pending entry with the after-state and final status
    /// (Applied / Refused / Failed).</summary>
    void Complete(string entryId, string? afterJson, string status);
}

/// <summary>One journalled operation. BeforeJson/AfterJson are primitive-specific
/// state descriptors (RegistryOpData / ServiceOpData / TaskOpData serialized).</summary>
public sealed class JournalEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string OpType { get; set; } = "";
    public string Target { get; set; } = "";
    public string Intent { get; set; } = "";
    public string BeforeJson { get; set; } = "";
    public string? AfterJson { get; set; }
    public string Status { get; set; } = "Pending"; // Pending | Applied | Refused | Failed | Reverted | Conflict | RevertFailed
    public string CatalogEntryId { get; set; } = "";
}

/// <summary>DPAPI-encrypted, per-session revert journal (CurrentUser scope binds it to
/// this user on this machine, like Kudu's safeStorage journal). Since the H-4 audit fix
/// every session file is additionally signed with HMAC-SHA256 under a machine key only
/// SYSTEM/Administrators can read (see <see cref="JournalMac"/>): a same-user process can
/// no longer rewrite the recorded "before" state, which the ELEVATED agent would otherwise
/// replay with admin rights. Legacy unsigned files are for display only; an
/// elevated execution path never re-signs them.</summary>
public sealed class RevertJournal : IJournalSink
{
    private static readonly byte[] Entropy = "OptiBox-RevertJournal-v1"u8.ToArray();
    private const int MaxSessions = 30;
    internal const int MaxSessionBytes = 64 * 1024 * 1024;

    private readonly string _dir;
    private readonly JournalMac _mac;
    private readonly string _indexPath;
    private readonly bool _allowUnsignedFixture;
    private SessionFile? _current;
    internal string ActiveCatalogEntry { get; set; } = "";

    /// <param name="mac">Integrity provider. Default = the machine key provider: the
    /// elevated agent signs and verifies strictly; a non-elevated process (UI journal
    /// page, dev run) falls back to DPAPI-only display without signing.</param>
    /// <param name="indexPath">Session index (audit Н-3): a ProgramData record of every
    /// started session, admin-only like the key. Default = the production path; tests
    /// inject a temp path.</param>
    public RevertJournal(string? dir = null, JournalMac? mac = null, string? indexPath = null)
        : this(dir, mac, indexPath, createDirectory: true) { }

    internal RevertJournal(string? dir, JournalMac? mac, string? indexPath, bool createDirectory)
    {
        _dir = dir ?? WcPaths.JournalDir();
        _mac = mac ?? JournalMac.Machine();
        _indexPath = indexPath ?? JournalMac.SessionIndexPath;
        // Isolated display-mode fixtures can write legacy bytes for compatibility tests.
        // A real profile, a Keyless/Tampered provider or a read-only inspector cannot.
        _allowUnsignedFixture = createDirectory && dir != null && !_mac.Strict
            && !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(WcPaths.JournalDir())), StringComparison.OrdinalIgnoreCase);
        if (createDirectory) Platform.SafeFileOps.EnsureSafeDirectory(_dir);
        // Hardening: unsigned legacy sessions are never silently signed on key creation;
        // an unprivileged process could otherwise pre-plant a forged DPAPI session before
        // the first elevated run. Unverified unsigned files are quarantined by JournalRepair.
    }

    private sealed class SessionFile
    {
        public Guid SessionId { get; init; } = Guid.NewGuid();
        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
        public List<JournalEntry> Entries { get; set; } = [];
    }

    /// <summary>The integrity provider in use (Н-2б: callers surface degradation).</summary>
    public JournalMac Mac => _mac;

    /// <summary>Starts a new session file for the upcoming apply run. The session is
    /// recorded in the admin-only index (Н-3): a later revert can detect that a session
    /// FILE was deleted - the index lives next to the machine key where a same-user
    /// process cannot rewrite or rewind it.</summary>
    public Guid StartSession()
    {
        var next = new SessionFile();
        Persist(next); // keyless writers fail before creating even an empty session
        AppendIndex(next.SessionId, next.StartedUtc);
        _current = next;
        return next.SessionId;
    }

    private sealed record IndexEntry(string Id, string Utc, string Dir);

    private void AppendIndex(Guid sessionId, DateTime startedUtc)
    {
        // item 3 guard: the PRODUCTION index path is written only by a production
        // (elevated Machine-derived) provider - a test provider with a CanSign stub can
        // never reach the real ProgramData even if its temp isolation was forgotten
        if (!_mac.CanSign) return; // display/legacy contexts keep no index
        if (_indexPath == JournalMac.SessionIndexPath && !_mac.IsProduction) return;
        try
        {
            var indexDir = Path.GetDirectoryName(_indexPath)!;
            Platform.SafeFileOps.EnsureSafeDirectory(indexDir);
            var line = JsonSerializer.Serialize(new IndexEntry(sessionId.ToString("N"),
                startedUtc.ToString("O"), _dir));
            Platform.SafeFileOps.AppendLineNoFollow(_indexPath, line, flushToDisk: true);
            // item 3: in production the index carries the same admin-only DACL as the key,
            // on creation AND on every write (an earlier unhardened file is re-asserted in
            // place). Test providers skip the DACL so the logic stays verifiable on plain files.
            if (_mac.IsProduction) JournalMac.HardenAcl(_indexPath);
        }
        catch (Exception ex)
        {
            // Н-3: in production the index is the trusted order/gap record. If it cannot be
            // appended, fail closed BEFORE the caller starts mutating - a silent failure would
            // make "revert last" refuse later with no warning at apply time.
            if (_mac.IsProduction)
                throw new InvalidOperationException(Loc.Tr("индекс журнала не записан — изменения не начаты"), ex);
            // display/legacy contexts keep no trusted index: best effort only
        }
    }

    /// <summary>Н-3: started sessions (per journal dir) whose FILE is now missing -
    /// i.e. the journal was partially deleted. Utc comes from the admin-only index, so
    /// rewinding file mtimes does not hide the deletion.</summary>
    public List<(Guid SessionId, DateTime StartedUtc)> MissingSessionFiles()
    {
        var result = new List<(Guid SessionId, DateTime StartedUtc)>();
        if (!_mac.CanSign || !File.Exists(_indexPath)) return result;
        string[] lines;
        try
        {
            // item 3: in production a foreign/unreadable index DACL makes the index
            // untrusted - gap detection silently disabled (fail-safe: never a false
            // block); the session files' own integrity is unaffected
            if (Platform.SafeFileOps.IsReparsePoint(_indexPath)) return result;
            if (_mac.IsProduction &&
                !JournalMac.DaclAcceptable(new FileInfo(_indexPath).GetAccessControl())) return result;
            lines = File.ReadAllLines(_indexPath);
        }
        catch
        {
            return result; // unreadable index: no gaps claimed, never a false block
        }
        var normDir = NormalizeDir(_dir);
        foreach (var line in lines)
        {
            IndexEntry? entry;
            try { entry = JsonSerializer.Deserialize<IndexEntry>(line); }
            catch (JsonException) { continue; }
            if (entry is null || !string.Equals(NormalizeDir(entry.Dir), normDir, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Guid.TryParseExact(entry.Id, "N", out var id)) continue;
            if (!File.Exists(Path.Combine(_dir, $"session-{entry.Id}.wcj")))
                result.Add((id, DateTime.Parse(entry.Utc, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind)));
        }
        return result.OrderBy(x => x.StartedUtc).ToList();
    }

    /// <summary>True when a session file NEWER than the newest readable session is
    /// missing - exactly the M-10/Н-3 scenario: "revert last" would silently target an
    /// older session. Blocks the revert; older gaps only indicate tampering history.</summary>
    public bool HasNewestGap(out DateTime gapUtc)
    {
        gapUtc = default;
        var gaps = MissingSessionFiles();
        if (gaps.Count == 0) return false;
        var candidate = ListSessions().FirstOrDefault(s => s.EntryCount > 0);
        if (gaps[^1].StartedUtc >= candidate.StartedUtc)
        {
            gapUtc = gaps[^1].StartedUtc;
            return true;
        }
        return false;
    }

    public string RecordPending(string opType, string target, string beforeJson, string intent, string? intendedAfterJson = null)
    {
        var session = RequireCurrent();
        var entry = new JournalEntry
        {
            SessionId = session.SessionId,
            OpType = opType,
            Target = target,
            Intent = intent,
            BeforeJson = beforeJson,
            AfterJson = intendedAfterJson,
            Status = "Pending",
            CatalogEntryId = ActiveCatalogEntry,
        };
        session.Entries.Add(entry);
        try { Persist(session); }
        catch { session.Entries.Remove(entry); throw; }
        return entry.Id.ToString();
    }

    public void Complete(string entryId, string? afterJson, string status)
    {
        var session = RequireCurrent();
        var entry = session.Entries.FirstOrDefault(e => e.Id.ToString() == entryId)
                    ?? throw new InvalidOperationException($"Journal entry not found: {entryId}");
        entry.AfterJson = afterJson;
        entry.Status = status;
        Persist(session);
    }

    /// <summary>Attaches a catalog entry id to all entries recorded since <paramref name="sinceEntryId"/>.</summary>
    public void TagCatalogEntry(string catalogEntryId)
    {
        var session = RequireCurrent();
        if (!session.Entries.Any(e => e.CatalogEntryId.Length == 0)) return;
        foreach (var e in session.Entries.Where(e => e.CatalogEntryId.Length == 0))
            e.CatalogEntryId = catalogEntryId;
        Persist(session);
    }

    private SessionFile RequireCurrent() =>
        _current ?? throw new InvalidOperationException("No active journal session - call StartSession first.");

    // ---------------- persistence ----------------

    private void Persist(SessionFile session)
    {
        if (!_mac.CanSign && !_allowUnsignedFixture)
            throw new InvalidOperationException(Loc.Tr("подписанный журнал недоступен: сессия не записана"));
        var json = JsonSerializer.SerializeToUtf8Bytes(session);
        if (json.Length > MaxSessionBytes) throw new IOException(Loc.Tr("Превышен лимит размера журнала."));
        var protectedBytes = ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser);
        // H-4: encrypt-then-MAC under the machine key; without a key (UI/dev) the
        // legacy DPAPI-only format is kept so display and tests keep working.
        var payload = _mac.Sign(protectedBytes) is { } mac
            ? JournalMac.BuildEnvelope(mac, protectedBytes)
            : protectedBytes;
        if (payload.Length > MaxSessionBytes) throw new IOException(Loc.Tr("Превышен лимит размера журнала."));
        var path = Path.Combine(_dir, $"session-{session.SessionId:N}.wcj");
        Platform.SafeFileOps.WriteAllBytesNoFollow(path, payload);
    }

    /// <summary>Strict load for the EXECUTION paths (revert, status updates): a signature
    /// that is wrong, stripped or unverifiable fails closed instead of replaying
    /// attacker-chosen before-states with admin rights.</summary>
    public bool TryLoadSession(Guid sessionId, out List<JournalEntry> entries) =>
        TryLoadSession(sessionId, out entries, out _);

    public bool TryLoadSession(Guid sessionId, out List<JournalEntry> entries, out string? failureReason)
    {
        entries = [];
        failureReason = null;
        var path = Path.Combine(_dir, $"session-{sessionId:N}.wcj");
        if (!TryReadFile(path, sessionId, strict: true, out var session, out failureReason))
            return false;
        entries = session.Entries;
        return true;
    }

    /// <summary>Display-only load for the non-elevated UI (journal page, diagnostics):
    /// strict verification needs the machine key, which a standard user cannot read, so
    /// the shallow load shows the entries but can never authorise anything - the ELEVATED
    /// revert path still uses <see cref="TryLoadSession(Guid, out List{JournalEntry}, out string?)"/>.
    /// A forged signature is refused even here; only "cannot verify" is tolerated.</summary>
    public bool TryLoadSessionForDisplay(Guid sessionId, out List<JournalEntry> entries, out string? failureReason)
    {
        entries = [];
        failureReason = null;
        var path = Path.Combine(_dir, $"session-{sessionId:N}.wcj");
        if (!TryReadFile(path, sessionId, strict: false, out var session, out failureReason))
            return false;
        entries = session.Entries;
        return true;
    }

    private bool TryReadFile(string path, Guid expectedId, bool strict, out SessionFile session, out string? reason)
    {
        session = new SessionFile();
        reason = null;
        try
        {
            if (Platform.SafeFileOps.IsReparsePoint(path))
            {
                reason = "redirected session file";
                return false;
            }
            if (!TryLoadCore(Platform.SafeFileOps.ReadAllBytesNoFollowLimited(path, MaxSessionBytes), strict, out session, out reason)) return false;
            if (session.SessionId != expectedId)
            {
                reason = "session id mismatch (blob replay)";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            reason = "unreadable session file: " + ex.GetType().Name;
            return false;
        }
    }

    /// <summary>Updates one entry's status in a stored (possibly closed) session.</summary>
    public void SetStatus(Guid sessionId, Guid entryId, string status) =>
        SetStatuses(sessionId, [(entryId, status)]);

    /// <summary>Applies many status updates in ONE strict read + ONE durable write of the
    /// session (avoids O(N²) full-session rewrites and fsyncs after a long revert).</summary>
    public void SetStatuses(Guid sessionId, IEnumerable<(Guid EntryId, string Status)> updates)
    {
        var list = updates.ToList();
        if (list.Count == 0) return;
        var path = Path.Combine(_dir, $"session-{sessionId:N}.wcj");
        if (!File.Exists(path)) throw new InvalidOperationException($"Journal session file not found: {sessionId}");
        if (Platform.SafeFileOps.IsReparsePoint(path))
            throw new InvalidOperationException($"Journal session is a reparse point: {sessionId}");
        var bytes = Platform.SafeFileOps.ReadAllBytesNoFollowLimited(path, MaxSessionBytes);
        if (!TryLoadCore(bytes, strict: true, out var session, out var reason) || session.SessionId != sessionId)
            throw new InvalidOperationException($"Journal session is not trusted ({reason ?? "session id mismatch"}): {sessionId}");
        foreach (var (entryId, status) in list)
        {
            var entry = session.Entries.FirstOrDefault(e => e.Id == entryId)
                        ?? throw new InvalidOperationException($"Journal entry not found: {entryId}");
            entry.Status = status;
        }
        Persist(session);
    }

    public List<(Guid SessionId, DateTime StartedUtc, int EntryCount)> ListSessions() =>
        ListSessionsDetailed().Sessions;

    /// <summary>M-10: listing must not silently hide unreadable files - a corrupted or
    /// forged file newer than the newest readable session might BE the session the user
    /// just applied, and "revert last" must refuse instead of quietly reverting an older
    /// one. NewestUnreadableUtc is the write time of the newest file that failed to load.</summary>
    public sealed record SessionListing(
        List<(Guid SessionId, DateTime StartedUtc, int EntryCount)> Sessions,
        int UnreadableFiles,
        DateTime? NewestUnreadableUtc);

    public SessionListing ListSessionsDetailed() => ReadListing(strict: false, out _);

    internal SessionListing ListSessionsForVerification() => ReadListing(strict: true, out _);

    private SessionListing ReadListing(bool strict, out List<Guid?> brokenFiles)
    {
        var sessions = new List<(Guid SessionId, DateTime StartedUtc, int EntryCount)>();
        brokenFiles = [];
        DateTime? newestUnreadable = null;
        foreach (var f in EnumerateSessionFiles(_dir))
        {
            var stem = Path.GetFileNameWithoutExtension(f);
            var hasId = stem.StartsWith("session-", StringComparison.OrdinalIgnoreCase)
                && stem.Length == "session-".Length + 32;
            Guid id = default;
            if (!hasId || !Guid.TryParseExact(stem["session-".Length..], "N", out id)
                || !TryReadFile(f, id, strict, out var session, out _))
            {
                brokenFiles.Add(id == Guid.Empty ? null : id);
                DateTime written;
                try { written = File.GetLastWriteTimeUtc(f); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { written = DateTime.MaxValue; }
                if (newestUnreadable is null || written > newestUnreadable) newestUnreadable = written;
                continue;
            }
            sessions.Add((session.SessionId, session.StartedUtc, session.Entries.Count));
        }
        return new SessionListing(sessions.OrderByDescending(x => x.StartedUtc).ToList(), brokenFiles.Count, newestUnreadable);
    }

    // A genuinely absent directory is a clean first launch; access denied / I/O errors
    // must not be flattened into "empty" by Directory.Exists or by best-effort listing.
    internal static string[] EnumerateSessionFiles(string dir)
    {
        try { return Directory.GetFiles(dir, "session-*.wcj"); }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>Resolve automatic rollback against the chosen non-empty session, not a
    /// newer empty placeholder. Use authenticated contents + the protected index for
    /// order, not attacker-rewindable file modification times. Explicit older-session
    /// rollback remains a separate strict operation.</summary>
    public Guid SelectLatestForRevert()
    {
        if (!_mac.CanVerify)
            throw new InvalidOperationException(Loc.Tr("откат запрещён: подпись журнала проверить невозможно"));
        var listing = ReadListing(strict: true, out var broken);
        var target = listing.Sessions.FirstOrDefault(s => s.EntryCount > 0);
        if (target.SessionId == Guid.Empty)
            throw new InvalidOperationException(listing.UnreadableFiles > 0
                ? Loc.Tr("в журнале нет читаемых сессий (файлы повреждены или не расшифровываются) — откат невозможен")
                : Loc.Tr("в журнале нет сессий с изменениями — откатывать нечего (последние сессии не содержат записей)"));

        // Scope to this profile. Without an intact trusted index we cannot know which
        // sessions have been removed; an explicit verified selection is still possible.
        if (!TryReadIndexForSelection(out var index) ||
            !index.TryGetValue(target.SessionId, out var stamp) || stamp != target.StartedUtc)
            throw new InvalidOperationException(Loc.Tr("порядок сессий не подтверждён индексом — автоматический откат не выполнен"));
        var readable = listing.Sessions.Select(s => s.SessionId).ToHashSet();
        if (broken.Any(id => id is null || !index.ContainsKey(id.Value))
            || index.Any(e => !readable.Contains(e.Key) && e.Value >= target.StartedUtc)
            || listing.Sessions.Any(s => s.SessionId != target.SessionId && s.EntryCount > 0 && s.StartedUtc == target.StartedUtc))
            throw new InvalidOperationException(Loc.Tr("неизвестна последняя сессия с изменениями: есть пропуск, нечитаемый файл или совпадение времени — автоматический откат не выполнен"));
        return target.SessionId;
    }

    private bool TryReadIndexForSelection(out Dictionary<Guid, DateTime> index)
    {
        index = [];
        try
        {
            if (Platform.SafeFileOps.IsReparsePoint(_indexPath)) return false;
            if (_mac.IsProduction)
            {
                var security = new FileInfo(_indexPath).GetAccessControl();
                if (!security.AreAccessRulesProtected || !JournalMac.DaclAcceptable(security)) return false;
            }
            foreach (var line in File.ReadLines(_indexPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var entry = JsonSerializer.Deserialize<IndexEntry>(line);
                if (entry is null || string.IsNullOrEmpty(entry.Dir)) return false;
                if (!string.Equals(Path.GetFullPath(entry.Dir), Path.GetFullPath(_dir), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!Guid.TryParseExact(entry.Id, "N", out var id) ||
                    !DateTime.TryParseExact(entry.Utc, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var utc)
                    || utc.Kind != DateTimeKind.Utc || !index.TryAdd(id, utc)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
                                   or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Keeps only the newest <paramref name="keep"/> session files (Kudu pruning rule).
    /// In production only STRICT-verified sessions participate: an unsigned or unreadable file
    /// planted in the user-writable journal folder must never evict trusted sessions or cause
    /// their trusted-index entries to be dropped (Н-3/H-4).</summary>
    public void Prune(int keep = MaxSessions)
    {
        // Order by the session's own start time: a revert rewrites an old session file
        // (status update), so the file write time says nothing about its age.
        var pruned = ReadListing(strict: true, out _).Sessions.Skip(keep).ToList();
        foreach (var s in pruned)
        {
            var path = Path.Combine(_dir, $"session-{s.SessionId:N}.wcj");
            if (!Platform.SafeFileOps.IsReparsePoint(path)) File.Delete(path);
        }
        if (pruned.Count > 0 && _mac.CanSign && File.Exists(_indexPath))
            DropIndexEntries(pruned.Select(p => p.SessionId));
    }

    private static string NormalizeDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { return path; }
    }

    /// <summary>Removes exactly the pruned ids from the index - external deletions stay
    /// in the index as gaps and keep blocking the revert (Н-3).</summary>
    private void DropIndexEntries(IEnumerable<Guid> prunedIds)
    {
        try
        {
            if (Platform.SafeFileOps.IsReparsePoint(_indexPath)) return;
            if (_mac.IsProduction &&
                !JournalMac.DaclAcceptable(new FileInfo(_indexPath).GetAccessControl())) return;
            var gone = prunedIds.Select(id => id.ToString("N")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var normDir = NormalizeDir(_dir);
            var kept = new List<string>();
            foreach (var line in File.ReadAllLines(_indexPath))
            {
                IndexEntry? entry;
                try { entry = JsonSerializer.Deserialize<IndexEntry>(line); }
                catch (JsonException) { continue; }
                if (entry is null) continue;
                if (string.Equals(NormalizeDir(entry.Dir), normDir, StringComparison.OrdinalIgnoreCase) && gone.Contains(entry.Id)) continue;
                kept.Add(line);
            }
            var content = kept.Count == 0 ? "" : string.Join(Environment.NewLine, kept) + Environment.NewLine;
            Platform.SafeFileOps.WriteAllTextNoFollow(_indexPath, content);
            if (_mac.IsProduction) JournalMac.HardenAcl(_indexPath);
        }
        catch
        {
            // best effort: leftover entries can only produce an honest refusal, not data harm
        }
    }

    // ---------------- integrity-aware loading ----------------

    private bool TryLoadCore(byte[] bytes, bool strict, out SessionFile session, out string? failureReason)
    {
        session = new SessionFile();
        failureReason = null;

        string json;
        if (JournalMac.IsSignedFile(bytes))
        {
            var (mac, ciphertext) = JournalMac.SplitEnvelope(bytes);
            if (!_mac.CanVerify)
            {
                if (strict)
                {
                    failureReason = "integrity key unavailable";
                    return false;
                }
                // display-only without a key: show the content, it cannot be acted upon
            }
            else if (!_mac.Verify(ciphertext, mac))
            {
                failureReason = "signature mismatch (file tampered)";
                return false;
            }
            json = DecryptToString(ciphertext, out var decrypted);
            if (!decrypted)
            {
                failureReason = "unreadable (foreign user/machine or corrupted)";
                return false;
            }
        }
        else
        {
            if (strict && _mac.Strict)
            {
                // after migration every session is signed; an unsigned file now means
                // somebody stripped the MAC - never accept it for execution
                failureReason = "unsigned session file (MAC stripped or pre-migration leftover)";
                return false;
            }
            json = DecryptToString(bytes, out var decrypted);
            if (!decrypted)
            {
                failureReason = "unreadable (foreign user/machine or corrupted)";
                return false;
            }
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<SessionFile>(json);
            if (parsed?.Entries is null || parsed.Entries.Any(e => e is null))
            {
                failureReason = "malformed session file";
                return false;
            }
            session = parsed;
            return true;
        }
        catch (JsonException)
        {
            failureReason = "malformed session file";
            return false;
        }
    }

    private static string DecryptToString(byte[] protectedBytes, out bool ok)
    {
        try
        {
            ok = true;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            ok = false;
            return "";
        }
    }

}
