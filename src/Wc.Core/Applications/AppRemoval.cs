using Wc.Core.Elevation;

namespace Wc.Core.Applications;

/// <summary>Policy for direct Store selections. Windows Settings is a hand-off, never a receipt.</summary>
public static class AppRemoval
{
    public const int MaxBatch = 5;

    internal static bool Bound(BrokerJobs.RemoveBloatwarePayload request, string currentSid, bool redirected)
    {
        if (redirected || string.IsNullOrWhiteSpace(currentSid) || currentSid != request.ExpectedSid || request.Deprovision ||
            request.EntryIds is not { Length: 0 } || request.Packages is not { Length: > 0 and <= MaxBatch } names ||
            request.ExpectedFullNames is not { } ids || names.Length != ids.Length) return false;
        HashSet<string> found = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(names[i]) || !found.Add(names[i]) || string.IsNullOrWhiteSpace(ids[i])
                || !ids[i].StartsWith(names[i] + "_", StringComparison.Ordinal) || ids[i].Length > 256) return false;
        }
        return true;
    }

    public static BrokerJobs.RemoveBloatwarePayload? Prepare(AppSnapshot snapshot, IReadOnlyList<AppRecord> selected)
    {
        if (selected.Count is < 1 or > MaxBatch || snapshot.Incomplete.Contains(AppOrigin.Package) ||
            selected.Any(item => item.Desktop || item.Route != AppRoute.StoreRemoval ||
                !snapshot.Items.Contains(item))) return null;
        var data = new BrokerJobs.RemoveBloatwarePayload([], selected.Select(a => a.Package).ToArray(),
            false, selected.Select(a => a.Id).ToArray(), snapshot.Sid);
        return Bound(data, snapshot.Sid, false) ? data : null;
    }

    public static bool Confirmed(BrokerJobs.RemoveBloatwareResultDto? result, int index, AppRecord app) =>
        !app.Desktop && result?.Steps != null && (uint)index < (uint)result.Steps.Length &&
        result.Steps[index] is { IsError: false, Kind: "Irreversible" } step &&
        string.Equals(step.Target, "appx " + app.Package, StringComparison.Ordinal);
}
