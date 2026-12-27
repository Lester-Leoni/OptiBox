namespace Wc.Core.Status;

/// <summary>Plan v3 S2.6: hysteresis state machine for high-memory notifications.
/// Pure logic (no WinForms, no tray calls): requires a continuous exceedance of 10 s,
/// re-arms only after both metrics drop below min(ramThreshold, commitThreshold) - 10,
/// enforces a 10-minute cooldown between alerts and resets fully when disabled.</summary>
public sealed class ThresholdAlertTracker
{
    public static readonly TimeSpan SustainTime = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
    public const double RearmMarginPercent = 10;

    private DateTime? _aboveSinceUtc;
    private DateTime? _lastAlertUtc;
    private bool _armed = true;

    public bool Armed => _armed;
    public DateTime? LastAlertUtc => _lastAlertUtc;

    public void Reset()
    {
        _aboveSinceUtc = null;
        _lastAlertUtc = null;
        _armed = true;
    }

    public bool Update(DateTime utcNow, double ramPct, double? commitPct,
        double ramThreshold, double commitThreshold, bool enabled)
    {
        if (!enabled)
        {
            Reset();
            return false;
        }

        ramPct = RamDisplayModel.ClampPercent(ramPct);
        var commit = commitPct.HasValue ? RamDisplayModel.ClampPercent(commitPct.Value) : (double?)null;
        var rearmBelow = Math.Min(ramThreshold, commitThreshold) - RearmMarginPercent;

        var above = ramPct >= ramThreshold || (commit.HasValue && commit.Value >= commitThreshold);
        var belowRearm = ramPct < rearmBelow && (!commit.HasValue || commit.Value < rearmBelow);

        if (belowRearm)
        {
            _aboveSinceUtc = null;
            _armed = true;
            return false;
        }

        if (!above)
        {
            // In the hysteresis band: continuous exceedance is broken, re-arm state is kept.
            _aboveSinceUtc = null;
            return false;
        }

        if (_aboveSinceUtc is not { } since)
        {
            _aboveSinceUtc = utcNow;
            return false;
        }

        var sustained = utcNow - since;
        if (sustained < TimeSpan.Zero)
        {
            // Clock moved backwards: restart the sustain window instead of firing instantly.
            _aboveSinceUtc = utcNow;
            return false;
        }

        if (!_armed || sustained < SustainTime) return false;
        if (_lastAlertUtc is { } last && utcNow - last < Cooldown) return false;

        _lastAlertUtc = utcNow;
        _armed = false;
        _aboveSinceUtc = utcNow;
        return true;
    }
}
