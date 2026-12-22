using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Journal;

namespace Wc.Core.Apply;

public sealed record PrivacyDriftReport(
    int TrackedCount,
    int IntactCount,
    int UnavailableCount,
    IReadOnlyList<CatalogEntry> DriftedEntries,
    int UnreadableSessions);

public static class PrivacyDriftService
{
    /// <summary>
    /// Compares privacy/repair rules previously applied via <paramref name="journal"/>
    /// against current live OS state to detect settings altered or reverted after Windows Updates.
    /// </summary>
    public static PrivacyDriftReport Check(
        RevertJournal journal,
        IReadOnlyList<CatalogEntry> applicableEntries,
        Func<CatalogEntry, IReadOnlyList<ApplyEngine.PlannedStep>> plan)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(applicableEntries);
        ArgumentNullException.ThrowIfNull(plan);

        var listing = journal.ListSessionsDetailed();
        var trackedIds = CollectCurrentlyAppliedIds(journal, listing.Sessions);

        var drifted = new List<CatalogEntry>();
        var trackedCount = 0;
        var intactCount = 0;
        var unavailableCount = 0;

        foreach (var entry in applicableEntries)
        {
            if (!trackedIds.Contains(entry.Id))
                continue;

            trackedCount++;
            IReadOnlyList<ApplyEngine.PlannedStep> steps;
            try
            {
                steps = plan(entry);
            }
            catch
            {
                unavailableCount++;
                continue;
            }

            if (steps.Any(s => s.Kind == ChangeKind.Change))
                drifted.Add(entry);
            else if (steps.Any(s => s.Kind == ChangeKind.Refused))
                unavailableCount++;
            else if (steps.Any(s => s.Kind == ChangeKind.Skip))
                intactCount++;
            else
                unavailableCount++;
        }

        return new PrivacyDriftReport(
            trackedCount,
            intactCount,
            unavailableCount,
            drifted,
            listing.UnreadableFiles);
    }

    internal static HashSet<string> CollectCurrentlyAppliedIds(
        RevertJournal journal,
        IReadOnlyList<(Guid SessionId, DateTime StartedUtc, int EntryCount)> sessions)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions.OrderBy(s => s.StartedUtc))
        {
            if (!journal.TryLoadSessionForDisplay(session.SessionId, out var entries, out _))
                continue;

            foreach (var group in entries
                .Where(e => !string.IsNullOrWhiteSpace(e.CatalogEntryId))
                .GroupBy(e => e.CatalogEntryId, StringComparer.Ordinal))
            {
                if (group.Any(e => e.Status.Equals("Applied", StringComparison.OrdinalIgnoreCase)))
                    active.Add(group.Key);
                else if (group.Any(e => e.Status.Equals("Reverted", StringComparison.OrdinalIgnoreCase)))
                    active.Remove(group.Key);
            }
        }
        return active;
    }
}
