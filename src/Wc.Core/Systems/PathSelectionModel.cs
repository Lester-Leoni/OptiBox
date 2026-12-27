using Wc.Core.Clean;

namespace Wc.Core.Systems;

public sealed record PathChecklistItem(string Path, string Title, long Bytes, int Files, string Reason);

/// <summary>Plan v3 S3 (reused by S7): pure selection model for PathChecklistDialog.
/// Nothing is selected initially. Selection is index-guarded, deduplicated and restricted
/// to paths that pass the caller's policy (DeletionPathPolicy by default).</summary>
public sealed class PathSelectionModel
{
    private readonly List<PathChecklistItem> _items;
    private readonly List<bool> _eligible;
    private readonly bool[] _selected;
    private readonly Func<string, bool> _policy;

    public PathSelectionModel(IEnumerable<PathChecklistItem>? items, Func<string, bool>? isPathAllowed = null)
    {
        _policy = isPathAllowed ?? (p => DeletionPathPolicy.IsAllowed(p, out _));
        _items = [];
        _eligible = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Path)) continue;
            string full;
            try { full = Path.GetFullPath(item.Path); } catch { continue; }
            if (!seen.Add(full)) continue;
            var canonical = item with { Path = full };
            _items.Add(canonical);
            _eligible.Add(SafePolicyCheck(full));
            if (_items.Count >= 2000) break;
        }
        _selected = new bool[_items.Count];
    }

    private bool SafePolicyCheck(string path)
    {
        try { return _policy(path); } catch { return false; }
    }

    public IReadOnlyList<PathChecklistItem> Items => _items;
    public int Count => _items.Count;
    public int SelectedCount => _selected.Count(v => v);
    public long SelectedBytes => _selected.Select((sel, i) => sel ? _items[i].Bytes : 0L).Sum();
    public long TotalBytes => _items.Sum(i => i.Bytes);

    public bool IsEligible(int index) => (uint)index < (uint)_items.Count && _eligible[index];
    public bool IsSelected(int index) => (uint)index < (uint)_items.Count && _selected[index];

    public bool Toggle(int index)
    {
        if (!IsEligible(index)) return false;
        _selected[index] = !_selected[index];
        return _selected[index];
    }

    public void SetSelected(int index, bool selected)
    {
        if ((uint)index >= (uint)_items.Count) return;
        if (!_eligible[index] && selected) return;
        _selected[index] = selected;
    }

    /// <summary>Selects every eligible (policy-approved) row; caller asks for confirmation first.</summary>
    public int SelectAll()
    {
        for (var i = 0; i < _items.Count; i++)
            if (_eligible[i]) _selected[i] = true;
        return SelectedCount;
    }

    public void ClearAll() => Array.Clear(_selected, 0, _selected.Length);

    public IReadOnlyList<PathChecklistItem> SelectedItems =>
        _selected.Select((sel, i) => sel ? _items[i] : null)
            .Where(x => x is not null)
            .Select(x => x!)
            .ToArray();

    public IReadOnlyList<string> SelectedPaths =>
        SelectedItems.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
