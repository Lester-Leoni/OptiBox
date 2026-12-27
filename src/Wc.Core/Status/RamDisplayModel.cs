using Wc.Core.Settings;

namespace Wc.Core.Status;

public enum MetricSeverity
{
    Normal,
    Warning,
    Danger,
}

public readonly record struct RamComposition(double UsedPct, double FreePct, bool HasData);

public sealed record LoadHistoryPoint(double RamPct, double? CommitPct, double CpuPct, DateTime TimestampUtc);

/// <summary>Plan v3 S2: pure display math for Pulse RAM and Commit Charge gauges.
/// RAM is always split into exactly two segments (Used + Available == 100%): Windows cache and
/// standby pages are part of available memory and are only explained in the tooltip text.</summary>
public static class RamDisplayModel
{
    public const double RamWarningPercent = 85;
    public const double RamDangerPercent = 90;
    public const double CommitWarningPercent = 80;
    public const double CommitDangerPercent = 90;

    public static double ClampPercent(double value) =>
        double.IsNaN(value) || value <= 0 ? 0 : value >= 100 ? 100 : value;

    public static RamComposition RamComposition(ulong used, ulong available, ulong total)
    {
        if (total == 0) return new RamComposition(0, 0, false);
        var effectiveUsed = Math.Min(used, total);
        var usedPct = ClampPercent((double)effectiveUsed / total * 100.0);
        var freePct = 100.0 - usedPct;
        return new RamComposition(usedPct, freePct, true);
    }

    public static double? CommitPercent(ulong commitTotal, ulong commitLimit) =>
        commitLimit == 0 ? null : ClampPercent((double)commitTotal / commitLimit * 100.0);

    public static double? CommitPercent(SystemLoadSnapshot s) =>
        CommitPercent(s.CommitTotalBytes, s.CommitLimitBytes);

    /// <summary>RAM: &lt;85 normal, 85–90 warning, &gt;90 danger.</summary>
    public static MetricSeverity RamSeverity(double ramPct)
    {
        var v = ClampPercent(ramPct);
        if (v > RamDangerPercent) return MetricSeverity.Danger;
        if (v >= RamWarningPercent) return MetricSeverity.Warning;
        return MetricSeverity.Normal;
    }

    /// <summary>Commit: &lt;80 normal, 80–90 warning, &gt;90 danger; null = unknown.</summary>
    public static MetricSeverity CommitSeverity(double? commitPct)
    {
        if (commitPct is not { } raw || double.IsNaN(raw)) return MetricSeverity.Normal;
        var v = ClampPercent(raw);
        if (v > CommitDangerPercent) return MetricSeverity.Danger;
        if (v >= CommitWarningPercent) return MetricSeverity.Warning;
        return MetricSeverity.Normal;
    }

    /// <summary>Checks whether a process image name is exempt from fullscreen auto-hide.</summary>
    public static bool IsWhitelistedFullscreenProcess(string? processNameWithOrWithoutExe, IEnumerable<string>? whitelist)
    {
        if (string.IsNullOrWhiteSpace(processNameWithOrWithoutExe) || whitelist is null) return false;
        var name = processNameWithOrWithoutExe.Trim();
        var stem = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        foreach (var item in whitelist)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var entry = item.Trim();
            if (entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) entry = entry[..^4];
            if (string.Equals(entry, stem, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

/// <summary>Plan v3 S2.7: display presets over WidgetSettings (not a 4th layout mode).</summary>
public static class WidgetDisplayPresets
{
    public const string Balance = "balance";
    public const string Memory = "memory";
    public const string Full = "full";

    public static string NormalizePreset(string? preset) => preset switch
    {
        Memory => Memory,
        Full => Full,
        _ => Balance,
    };

    public static WidgetSettings Apply(string? preset, WidgetSettings current)
    {
        var s = (current ?? new WidgetSettings()).Normalized();
        var next = new WidgetSettings
        {
            Enabled = s.Enabled,
            Mode = s.Mode,
            Opacity = s.Opacity,
            TopMost = s.TopMost,
            X = s.X,
            Y = s.Y,
            Hotkey = s.Hotkey,
            HideFullscreen = s.HideFullscreen,
            RamStyle = s.RamStyle,
            ShowCommitBar = s.ShowCommitBar,
            HistoryWindowSeconds = s.HistoryWindowSeconds,
            NotifyHighMemory = s.NotifyHighMemory,
            HighRamNotifyPercent = s.HighRamNotifyPercent,
            HighCommitNotifyPercent = s.HighCommitNotifyPercent,
            HideFullscreenWhitelist = (string[])s.HideFullscreenWhitelist.Clone(),
        };
        switch (preset)
        {
            case Memory:
                next.Mode = "compact";
                next.RamStyle = "donut";
                next.ShowCommitBar = true;
                next.HistoryWindowSeconds = 60;
                break;
            case Full:
                next.Mode = "expanded";
                next.RamStyle = "bar";
                next.ShowCommitBar = true;
                next.HistoryWindowSeconds = 600;
                break;
            default:
                return next.Normalized();
        }
        return next.Normalized();
    }
}
