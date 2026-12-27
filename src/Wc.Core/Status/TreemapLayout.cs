using System.Drawing;

namespace Wc.Core.Status;

public sealed record TreemapRect(string Key, long Bytes, RectangleF Bounds);

/// <summary>Plan v3 S9: deterministic slice-and-dice treemap geometry (no WinForms dependency).
/// Partitioning is done in exact integer pixel coordinates on alternating X/Y axes by byte weight,
/// and each sibling pair shares the same integer split boundary — overlap area is exactly zero and
/// the sum of child areas equals the parent area.</summary>
public static class TreemapLayout
{
    public static IReadOnlyList<TreemapRect> Compute(IReadOnlyList<(string Key, long Bytes)> items,
        RectangleF bounds, int maxDepthItems = 30)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || float.IsNaN(bounds.Width) || float.IsNaN(bounds.Height))
            return [];
        var clean = (items ?? [])
            .Where(x => x.Bytes > 0 && !string.IsNullOrWhiteSpace(x.Key))
            .Select((x, idx) => (x.Key, x.Bytes, Idx: idx))
            .OrderByDescending(x => x.Bytes).ThenBy(x => x.Idx)
            .ToArray();
        if (clean.Length == 0) return [];

        var cap = Math.Max(1, maxDepthItems);
        List<(string Key, long Bytes)> work;
        if (clean.Length <= cap)
        {
            work = clean.Select(c => (c.Key, c.Bytes)).ToList();
        }
        else
        {
            var keep = cap == 1 ? 0 : cap - 1;
            work = clean.Take(keep).Select(c => (c.Key, c.Bytes)).ToList();
            var restBytes = clean.Skip(keep).Sum(c => c.Bytes);
            var otherKey = "__other_aggregate__";
            while (work.Any(w => string.Equals(w.Key, otherKey, StringComparison.Ordinal))) otherKey += "_";
            work.Add((otherKey, restBytes));
        }

        // Integer pixel grid: integer X/Width sums are exact (no float X+Width rounding drift).
        var ix = (int)Math.Round(bounds.X, MidpointRounding.AwayFromZero);
        var iy = (int)Math.Round(bounds.Y, MidpointRounding.AwayFromZero);
        var ir = (int)Math.Round(bounds.Right, MidpointRounding.AwayFromZero);
        var ib = (int)Math.Round(bounds.Bottom, MidpointRounding.AwayFromZero);
        var iw = Math.Max(0, ir - ix);
        var ih = Math.Max(0, ib - iy);
        if (iw <= 0 || ih <= 0) return [];

        var result = new List<TreemapRect>(work.Count);
        LayoutSlice(work, new Rectangle(ix, iy, iw, ih), depth: 0, result);
        return result;
    }

    private static void LayoutSlice(List<(string Key, long Bytes)> items, Rectangle bounds, int depth, List<TreemapRect> output)
    {
        if (items.Count == 0 || bounds.Width <= 0 || bounds.Height <= 0) return;
        if (items.Count == 1)
        {
            var r = bounds;
            output.Add(new TreemapRect(items[0].Key, items[0].Bytes, new RectangleF(r.X, r.Y, r.Width, r.Height)));
            return;
        }

        long total = 0;
        foreach (var i in items) total += i.Bytes;

        long acc = 0;
        var bestSplit = 1;
        long bestDiff = long.MaxValue;
        for (var i = 1; i < items.Count; i++)
        {
            acc += items[i - 1].Bytes;
            var diff = Math.Abs(total - 2 * acc);
            if (diff < bestDiff) { bestDiff = diff; bestSplit = i; }
        }

        long leftWeight = items.Take(bestSplit).Sum(i => i.Bytes);
        long rightWeight = total - leftWeight;
        var leftItems = items.Take(bestSplit).ToList();
        var rightItems = items.Skip(bestSplit).ToList();

        if (depth % 2 == 0 && bounds.Width >= 2)
        {
            var splitW = (int)Math.Clamp((long)Math.Round((double)bounds.Width * leftWeight / (leftWeight + rightWeight)), 0L, (long)bounds.Width);
            LayoutSlice(leftItems, new Rectangle(bounds.X, bounds.Y, splitW, bounds.Height), depth + 1, output);
            // Right takes exact remainder from integer edge: zero gaps and zero overlaps.
            LayoutSlice(rightItems, new Rectangle(bounds.X + splitW, bounds.Y, bounds.Width - splitW, bounds.Height), depth + 1, output);
        }
        else if (depth % 2 == 1 && bounds.Height >= 2)
        {
            var splitH = (int)Math.Clamp((long)Math.Round((double)bounds.Height * leftWeight / (leftWeight + rightWeight)), 0L, (long)bounds.Height);
            LayoutSlice(leftItems, new Rectangle(bounds.X, bounds.Y, bounds.Width, splitH), depth + 1, output);
            LayoutSlice(rightItems, new Rectangle(bounds.X, bounds.Y + splitH, bounds.Width, bounds.Height - splitH), depth + 1, output);
        }
        else
        {
            // Degenerate 1-pixel container along current axis: flip orientation once so siblings stay disjoint.
            if (bounds.Width >= 2)
            {
                var half = bounds.Width / 2;
                LayoutSlice(leftItems, new Rectangle(bounds.X, bounds.Y, half, bounds.Height), depth + 1, output);
                LayoutSlice(rightItems, new Rectangle(bounds.X + half, bounds.Y, bounds.Width - half, bounds.Height), depth + 1, output);
            }
            else if (bounds.Height >= 2)
            {
                var half = bounds.Height / 2;
                LayoutSlice(leftItems, new Rectangle(bounds.X, bounds.Y, bounds.Width, half), depth + 1, output);
                LayoutSlice(rightItems, new Rectangle(bounds.X, bounds.Y + half, bounds.Width, bounds.Height - half), depth + 1, output);
            }
            else
            {
                // 1x1 container cannot hold two non-overlapping positive-area rectangles: combine labels.
                var combined = string.Join(", ", items.Select(x => x.Key));
                output.Add(new TreemapRect(combined, total, new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height)));
            }
        }
    }
}
