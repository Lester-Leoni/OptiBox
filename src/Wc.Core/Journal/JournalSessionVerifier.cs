using Wc.Core.Elevation;

namespace Wc.Core.Journal;

/// <summary>Plan v3 S5: per-session HMAC verification for Proof Reports. Pure validation of
/// requested GUID lists plus strict session load with a supplied JournalMac (never returns keys).</summary>
public static class JournalSessionVerifier
{
    public const int MaxSessionIdsPerRequest = 64;

    public static Guid[] ValidateSessionIds(IEnumerable<string?>? sessionIds)
    {
        if (sessionIds is null) return [];
        var raw = sessionIds.ToArray();
        if (raw.Length > MaxSessionIdsPerRequest)
            throw new ArgumentException($"SessionIds limit is {MaxSessionIdsPerRequest} (got {raw.Length}).", nameof(sessionIds));
        var result = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item) || !Guid.TryParse(item.Trim(), out var id))
                throw new ArgumentException("SessionIds contains a non-GUID string.", nameof(sessionIds));
            if (seen.Add(id)) result.Add(id);
        }
        return result.ToArray();
    }

    public static BrokerJobs.SessionMacResult[] VerifySessions(string journalDir, JournalMac? mac,
        IEnumerable<Guid>? sessionIds)
    {
        var results = new List<BrokerJobs.SessionMacResult>();
        foreach (var id in sessionIds ?? [])
        {
            if (results.Count >= MaxSessionIdsPerRequest) break;
            var path = Path.Combine(journalDir, $"session-{id:N}.wcj");
            bool exists;
            try { exists = File.Exists(path); } catch { exists = false; }

            if (mac is not { CanVerify: true })
            {
                var state = mac?.State.ToString() ?? "Missing";
                results.Add(new BrokerJobs.SessionMacResult(id, exists, false, "mac-not-verifiable:" + state));
                continue;
            }

            try
            {
                var journal = new RevertJournal(journalDir, mac, indexPath: null, createDirectory: false);
                if (journal.TryLoadSession(id, out _, out var failureReason))
                    results.Add(new BrokerJobs.SessionMacResult(id, true, true, "hmac-verified"));
                else
                    results.Add(new BrokerJobs.SessionMacResult(id, exists, false, Clip(failureReason ?? "strict-load-refused")));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                results.Add(new BrokerJobs.SessionMacResult(id, exists, false, "read-error:" + ex.GetType().Name));
            }
        }
        return results.ToArray();
    }

    private static string Clip(string s) => s.Length <= 240 ? s : s[..240] + "…";
}
