namespace Wc.Core.Changes;

/// <summary>A session of changes. Rule without exceptions: an applied Change without a
/// revert step is a provider defect and is rejected here (UncompensatedChanges guard).</summary>
public sealed class ChangeSet
{
    public Guid SessionId { get; } = Guid.NewGuid();

    private readonly List<Change> _changes = [];
    public IReadOnlyList<Change> Changes => _changes;

    public IEnumerable<Change> UncompensatedChanges =>
        _changes.Where(c => c.IsApplied && c.Revert is null);

    public void Add(Change change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.IsApplied && change.Revert is null)
            throw new InvalidOperationException(
                $"Uncompensated change (applied without revert step): {change.Target}");
        _changes.Add(change);
    }

    public sealed record RevertItem(string Target, RevertOutcome Outcome, string Detail);

    /// <summary>Reverts applied changes in reverse order. One failing step never stops the rest.</summary>
    public List<RevertItem> RevertAll()
    {
        var results = new List<RevertItem>();
        for (var i = _changes.Count - 1; i >= 0; i--)
        {
            var c = _changes[i];
            if (!c.IsApplied || c.Revert is null) continue;
            try
            {
                var outcome = c.Revert.Revert();
                results.Add(new RevertItem(c.Target, outcome, c.Revert.Description));
            }
            catch (Exception ex)
            {
                results.Add(new RevertItem(c.Target, RevertOutcome.Failed, ex.Message));
            }
        }
        return results;
    }
}
