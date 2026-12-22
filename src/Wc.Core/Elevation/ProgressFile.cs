using System.Text.Json;

namespace Wc.Core.Elevation;

/// <summary>P1-5: how far the elevated agent got. Written by the agent into the session
/// folder, read by the parent (the UI) while it waits - no pipes, no extra protocol.</summary>
/// <param name="Total">Jobs in the batch.</param>
/// <param name="Done">Jobs finished.</param>
/// <param name="Current">Capability of the job in flight (empty before the first one).</param>
/// <param name="Phase">Human-readable phase of that job ("удаление файлов", ...).</param>
/// <param name="StepDone">Units done inside the current job (files/rules), 0 when unknown.</param>
/// <param name="StepTotal">Units expected inside the current job, 0 when unknown.</param>
public sealed record ProgressState(int Total, int Done, string Current, string Phase,
    int StepDone, int StepTotal, bool Cancelled, DateTime UpdatedUtc)
{
    /// <summary>Whole batch percentage, with the current job counted fractionally. When the
    /// current job has no measurable units its share is counted as already done (the bar
    /// moves by steps - honest enough for "still working").</summary>
    public int Percent
    {
        get
        {
            if (Total <= 0) return 0;
            var inside = StepTotal > 0 ? Math.Clamp((double)StepDone / StepTotal, 0, 1) : 0;
            var value = (Done + inside) * 100.0 / Total;
            return (int)Math.Round(Math.Clamp(value, 0, 100));
        }
    }
}

/// <summary>P1-5: the progress/cancel files of one broker session. The agent writes
/// <c>progress.json</c> (atomically, so the UI never reads half a document); the UI drops
/// <c>cancel.flag</c> and the agent checks it between jobs, between files and between
/// recycle chunks. Both files live in the session folder, which the broker already
/// restricts to this user + administrators.</summary>
public static class ProgressFile
{
    public const string FileName = "progress.json";
    public const string CancelFileName = "cancel.flag";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static string PathOf(string sessionDir) => Path.Combine(sessionDir, FileName);

    public static bool IsPipeSession(string sessionOrDir) =>
        sessionOrDir.StartsWith(PipeProtocol.PipePrefix, StringComparison.Ordinal);

    public static bool SessionActive(string sessionOrDir) =>
        IsPipeSession(sessionOrDir)
            ? BrokerLiveSession.TryGet(sessionOrDir, out _)
            : Directory.Exists(sessionOrDir);

    public static bool CancelRequested(string sessionDir)
    {
        if (IsPipeSession(sessionDir))
            return BrokerLiveSession.TryGet(sessionDir, out var s) && s.CancelRequested;
        try { return File.Exists(Path.Combine(sessionDir, CancelFileName)); }
        catch { return false; }
    }

    /// <summary>Writes the flag; the agent reacts at its next check. Never throws - a
    /// cancel that cannot be written must not crash the UI.</summary>
    public static bool RequestCancel(string sessionDir)
    {
        if (IsPipeSession(sessionDir))
            return BrokerLiveSession.TryGet(sessionDir, out var s) && s.RequestCancel();
        try
        {
            Platform.SafeFileOps.WriteAllTextNoFollow(Path.Combine(sessionDir, CancelFileName), DateTime.UtcNow.ToString("o"));
            return true;
        }
        catch { return false; }
    }

    /// <summary>Atomic publish: a temp file next to the target, then a replace move. A
    /// reader therefore sees the previous document or the new one, never a partial one.</summary>
    public static void Write(string sessionDir, ProgressState state)
    {
        if (IsPipeSession(sessionDir))
        {
            if (BrokerLiveSession.TryGet(sessionDir, out var s)) s.UpdateProgress(state);
            return;
        }
        try
        {
            Platform.SafeFileOps.WriteAllTextNoFollow(PathOf(sessionDir), JsonSerializer.Serialize(state, Json));
        }
        catch { /* progress is best-effort: never fail a job because of it */ }
    }

    /// <summary>Null when the agent has not written anything yet (or the file is broken).</summary>
    public static ProgressState? Read(string sessionDir)
    {
        if (IsPipeSession(sessionDir))
            return BrokerLiveSession.TryGet(sessionDir, out var s) ? s.Progress : null;
        try
        {
            var path = PathOf(sessionDir);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<ProgressState>(File.ReadAllText(path), Json);
        }
        catch { return null; }
    }

    public static void ClearCancel(string sessionDir)
    {
        if (IsPipeSession(sessionDir))
        {
            if (BrokerLiveSession.TryGet(sessionDir, out var s)) s.ClearCancel();
            return;
        }
        try { File.Delete(Path.Combine(sessionDir, CancelFileName)); } catch { /* best-effort */ }
    }
}
