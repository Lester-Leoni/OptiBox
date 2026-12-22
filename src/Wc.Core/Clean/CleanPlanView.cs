namespace Wc.Core.Clean;

/// <summary>One rule's totals in the preview (whole scan, not just the shipped slice).</summary>
public sealed record CleanPlanGroup(string RuleId, string Title, int Files, long Bytes);

/// <summary>P1-2: read-only view logic for the per-file preview of a scan. Kept in Core
/// (no WinForms) so the filter the user sees is unit-tested, and the UI dialog stays a
/// thin shell. The scan itself is capped by the engine; the preview never promises more
/// files than were actually measured.</summary>
public static class CleanPlanView
{
    /// <summary>How many items the agent ships to the UI (the engine may find more).</summary>
    public const int PreviewLimit = 3000;

    /// <summary>Stratified preview slice: guarantees at least the largest file from each rule
    /// (up to <paramref name="limit"/>), then fills remaining capacity with the largest files
    /// across the whole plan.</summary>
    public static IReadOnlyList<CleanItem> BuildPreviewSlice(IEnumerable<CleanItem> items, int limit = PreviewLimit)
    {
        if (limit <= 0) return [];
        var ordered = items
            .OrderByDescending(i => i.Bytes)
            .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ordered.Count <= limit) return ordered;

        var picked = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CleanItem>(limit);

        // Pass 1: one largest file per rule so every rule with files is represented.
        var seenRules = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in ordered)
        {
            if (seenRules.Add(item.RuleId))
            {
                result.Add(item);
                picked.Add(item.Id);
                if (result.Count == limit) break;
            }
        }

        // Pass 2: fill remaining slots with the largest remaining files overall.
        if (result.Count < limit)
        {
            foreach (var item in ordered)
            {
                if (picked.Add(item.Id))
                {
                    result.Add(item);
                    if (result.Count == limit) break;
                }
            }
        }

        return result
            .OrderByDescending(i => i.Bytes)
            .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Per-rule totals over the items the UI actually has, biggest first.</summary>
    public static IReadOnlyList<CleanPlanGroup> Groups(IEnumerable<CleanItem> items) =>
        items.GroupBy(i => (i.RuleId, i.RuleTitle))
            .Select(g => new CleanPlanGroup(g.Key.RuleId, g.Key.RuleTitle, g.Count(), g.Sum(i => i.Bytes)))
            .OrderByDescending(g => g.Bytes)
            .ThenBy(g => CatalogText.Title(g.RuleId, g.Title), StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Filter for the preview list: optional rule id, optional path/title
    /// substring (case-insensitive), biggest files first, capped by <paramref name="limit"/>.
    /// A null/empty rule id means "all rules".</summary>
    public static IReadOnlyList<CleanItem> Filter(IEnumerable<CleanItem> items, string? ruleId,
        string? text, int limit = int.MaxValue)
    {
        var needle = (text ?? "").Trim();
        var query = items.AsEnumerable();
        if (!string.IsNullOrEmpty(ruleId))
            query = query.Where(i => string.Equals(i.RuleId, ruleId, StringComparison.Ordinal));
        if (needle.Length > 0)
            // The filter matches what the user sees: the stored title and its translation.
            query = query.Where(i => i.Path.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                                     i.RuleTitle.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                                     CatalogText.Title(i.RuleId, i.RuleTitle).Contains(needle, StringComparison.OrdinalIgnoreCase));
        return query.OrderByDescending(i => i.Bytes)
                    .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                    .Take(Math.Max(0, limit))
                    .ToList();
    }

    /// <summary>"показано X из Y файлов" - the honest counter for a capped scan.</summary>
    public static string Counter(int shown, int total) =>
        shown >= total ? Loc.Tr($"файлов: {total}") : Loc.Tr($"показано {shown} из {total} (скан упёрся в лимит)");
}