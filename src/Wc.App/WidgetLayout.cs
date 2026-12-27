using System.Drawing;

namespace Wc.App;

/// <summary>Logical (96-DPI) metrics for the OptiBox Pulse layouts. All coordinates are built
/// top-down with explicit gaps so labels never overlap chart plots and every requested process row
/// fits inside the preferred window height.</summary>
internal static class WidgetLayoutMetrics
{
    public const int Pad = 10;
    public const int TitleBarH = 26;
    public const int HeaderH = 20;
    public const int GapAfterHeader = 4;
    public const int RamGaugeH = 14;
    public const int RamDonutCompactSize = 108;
    public const int RamDonutMiniSize = 60;
    public const int CommitLineH = 16;
    public const int GapTextToBar = 2;
    public const int CommitGaugeH = 8;
    public const int SectionGap = 6;
    public const int CpuLineH = 18;
    public const int CpuGaugeH = 8;
    public const int DiskLineH = 18;
    public const int DiskGaugeH = 8;
    public const int HistoryLabelH = 16;
    public const int HistoryLabelToPlot = 2;
    public const int HistoryPlotH = 34;
    public const int HistorySectionGap = 8;
    public const int TopHeaderH = 18;
    public const int TopRowH = 18;
    public const int TopRowPitch = 20;
    public const int TopRowCount = 5;
    public const int BottomMargin = 10;
}

/// <summary>Computed physical-pixel rectangles for every drawn widget element. Empty rects
/// (<see cref="Rectangle.Empty"/>) are omitted from <see cref="NonEmptyRects"/>.</summary>
public sealed record WidgetLayoutPlan(
    Rectangle HeaderLeftRect,
    Rectangle FreeRamTextRect,
    Rectangle RamGaugeRect,
    Rectangle CommitLineRect,
    Rectangle CommitGaugeRect,
    Rectangle CpuLineRect,
    Rectangle CpuGaugeRect,
    Rectangle DiskLineRect,
    Rectangle DiskGaugeRect,
    Rectangle History1LabelRect,
    Rectangle History1PlotRect,
    Rectangle History2LabelRect,
    Rectangle History2PlotRect,
    Rectangle TopHeaderRect,
    IReadOnlyList<Rectangle> TopRowRects,
    int ContentBottom,
    Rectangle RamDonutRect = default,
    Rectangle RamSummaryRect = default,
    Rectangle TitleBarRect = default,
    Rectangle CloseButtonRect = default)
{
    /// <summary>All non-empty rectangles that must stay inside the client area and never overlap.</summary>
    public IEnumerable<Rectangle> NonEmptyRects()
    {
        var all = new[]
        {
            TitleBarRect, CloseButtonRect,
            HeaderLeftRect, FreeRamTextRect, RamGaugeRect, RamDonutRect, RamSummaryRect,
            CommitLineRect, CommitGaugeRect,
            CpuLineRect, CpuGaugeRect, DiskLineRect, DiskGaugeRect,
            History1LabelRect, History1PlotRect, History2LabelRect, History2PlotRect, TopHeaderRect,
        };
        foreach (var r in all)
            if (r.Width > 0 && r.Height > 0) yield return r;
        foreach (var r in TopRowRects)
            if (r.Width > 0 && r.Height > 0) yield return r;
    }
}

/// <summary>Pure, DPI-aware layout calculator for OptiBox Pulse. No Win32 or GDI+ calls — safe to
/// unit-test for bounds, pairwise non-overlap and exact Top-5 row count at any DPI scale.</summary>
internal static class WidgetLayout
{
    public static Size PreferredSize(string mode, bool showCommitBar, float dpiScale, string ramStyle = "bar")
    {
        var normalized = NormalizeMode(mode);
        var style = NormalizeRamStyle(ramStyle);
        var logicalWidth = normalized switch { "mini" => 316, "expanded" => 388, _ => 360 };
        var scale = NormalizeScale(dpiScale);
        var widthPx = ScalePx(logicalWidth, scale);
        var generousProbe = ComputeCore(normalized, widthPx, ScalePx(4000, scale), scale,
            normalized != "mini" && showCommitBar, style);
        var logicalContentBottom = (int)Math.Ceiling(generousProbe.ContentBottom / scale);
        var logicalHeight = logicalContentBottom + WidgetLayoutMetrics.BottomMargin;
        return new Size(widthPx, Math.Max(ScalePx(24, scale), ScalePx(logicalHeight, scale)));
    }

    public static WidgetLayoutPlan Compute(string mode, int clientWidth, int clientHeight, float dpiScale,
        bool showCommitBar = true, string ramStyle = "bar")
    {
        var scale = NormalizeScale(dpiScale);
        var w = Math.Max(0, clientWidth);
        var h = Math.Max(0, clientHeight);
        var modeNorm = NormalizeMode(mode);
        return ComputeCore(modeNorm, w, h, scale, showCommitBar && modeNorm != "mini", NormalizeRamStyle(ramStyle));
    }

    internal static string NormalizeMode(string? mode) =>
        mode is "mini" or "expanded" ? mode : "compact";

    internal static string NormalizeRamStyle(string? ramStyle) =>
        ramStyle == "donut" ? "donut" : "bar";

    private static float NormalizeScale(float dpiScale) =>
        float.IsNaN(dpiScale) || float.IsInfinity(dpiScale) ? 1f : Math.Clamp(dpiScale, 0.5f, 4f);

    private static int ScalePx(int logical, float scale) => (int)Math.Round(logical * scale);

    private static WidgetLayoutPlan ComputeCore(string mode, int clientWidth, int clientHeight,
        float scale, bool showCommitBar, string ramStyle)
    {
        const int padLogical = WidgetLayoutMetrics.Pad;
        var pad = ScalePx(padLogical, scale);
        var innerW = Math.Max(0, clientWidth - 2 * pad);
        var half = innerW / 2;
        var bottomLimit = Math.Max(0, clientHeight);

        Rectangle Fit(int y, int logicalH, int width)
        {
            var rectH = ScalePx(logicalH, scale);
            var clampedY = Math.Clamp(y, 0, Math.Max(0, bottomLimit - rectH));
            return new Rectangle(pad, clampedY, Math.Clamp(width, 0, innerW), rectH);
        }

        var closeSide = ScalePx(22, scale);
        var titleH = ScalePx(WidgetLayoutMetrics.TitleBarH, scale);
        var titleY = ScalePx(4, scale);
        var closeRect = new Rectangle(Math.Max(pad, clientWidth - ScalePx(6, scale) - closeSide), titleY + Math.Max(0, (titleH - closeSide) / 2), closeSide, closeSide);
        var titleRect = new Rectangle(pad, titleY, Math.Max(0, closeRect.Left - pad - ScalePx(4, scale)), titleH);

        var headerWidth = Math.Max(0, innerW * 3 / 5);
        var headerLeft = Fit(titleRect.Bottom + ScalePx(4, scale), WidgetLayoutMetrics.HeaderH, headerWidth);
        var freeRect = new Rectangle(headerLeft.Right, headerLeft.Y, Math.Max(0, innerW - headerWidth), headerLeft.Height);
        var y = headerLeft.Bottom + ScalePx(WidgetLayoutMetrics.GapAfterHeader, scale);

        var ramGauge = Rectangle.Empty;
        var ramDonut = Rectangle.Empty;
        var ramSummary = Rectangle.Empty;
        if (ramStyle == "donut")
        {
            if (mode == "mini")
            {
                var side = ScalePx(WidgetLayoutMetrics.RamDonutMiniSize, scale);
                ramDonut = Fit(y, WidgetLayoutMetrics.RamDonutMiniSize, side);
                var textX = ramDonut.Right + ScalePx(6, scale);
                var textW = Math.Max(0, clientWidth - pad - textX);
                ramSummary = new Rectangle(textX, ramDonut.Y, textW, ramDonut.Height);
            }
            else
            {
                var side = ScalePx(WidgetLayoutMetrics.RamDonutCompactSize, scale);
                var ringX = Math.Max(pad, (clientWidth - side) / 2);
                ringX = Math.Min(ringX, Math.Max(pad, clientWidth - pad - side));
                ramDonut = Fit(y, WidgetLayoutMetrics.RamDonutCompactSize, side) with { X = ringX };
                ramSummary = Fit(ramDonut.Bottom + ScalePx(3, scale), WidgetLayoutMetrics.CpuLineH, innerW);
            }
            y = Math.Max(ramDonut.Bottom, ramSummary.Bottom) +
                ScalePx(showCommitBar ? 4 : WidgetLayoutMetrics.SectionGap, scale);
        }
        else
        {
            ramGauge = Fit(y, WidgetLayoutMetrics.RamGaugeH, innerW);
            y = ramGauge.Bottom + ScalePx(showCommitBar ? 4 : WidgetLayoutMetrics.SectionGap, scale);
        }

        var commitLine = Rectangle.Empty;
        var commitGauge = Rectangle.Empty;
        if (showCommitBar)
        {
            commitLine = Fit(y, WidgetLayoutMetrics.CommitLineH, innerW);
            commitGauge = Fit(commitLine.Bottom + ScalePx(WidgetLayoutMetrics.GapTextToBar, scale),
                WidgetLayoutMetrics.CommitGaugeH, innerW);
            y = commitGauge.Bottom + ScalePx(WidgetLayoutMetrics.SectionGap, scale);
        }

        var cpuLine = Rectangle.Empty;
        var cpuGauge = Rectangle.Empty;
        var diskLine = Rectangle.Empty;
        var diskGauge = Rectangle.Empty;
        var h1Label = Rectangle.Empty;
        var h1Plot = Rectangle.Empty;
        var h2Label = Rectangle.Empty;
        var h2Plot = Rectangle.Empty;
        var topHeader = Rectangle.Empty;
        var topRows = new List<Rectangle>();

        if (mode == "mini")
        {
            cpuLine = Fit(y, WidgetLayoutMetrics.CpuLineH, innerW);
            y = cpuLine.Bottom;
        }
        else
        {
            cpuLine = Fit(y, WidgetLayoutMetrics.CpuLineH, innerW);
            cpuGauge = Fit(cpuLine.Bottom + ScalePx(WidgetLayoutMetrics.GapTextToBar, scale),
                WidgetLayoutMetrics.CpuGaugeH, innerW);
            y = cpuGauge.Bottom + ScalePx(5, scale);

            diskLine = Fit(y, WidgetLayoutMetrics.DiskLineH, innerW);
            diskGauge = Fit(diskLine.Bottom + ScalePx(WidgetLayoutMetrics.GapTextToBar, scale),
                WidgetLayoutMetrics.DiskGaugeH, innerW);
            y = diskGauge.Bottom;
        }

        if (mode == "expanded")
        {
            y += ScalePx(WidgetLayoutMetrics.HistorySectionGap, scale);
            h1Label = Fit(y, WidgetLayoutMetrics.HistoryLabelH, innerW);
            h1Plot = Fit(h1Label.Bottom + ScalePx(WidgetLayoutMetrics.HistoryLabelToPlot, scale),
                WidgetLayoutMetrics.HistoryPlotH, innerW);

            y = h1Plot.Bottom + ScalePx(WidgetLayoutMetrics.HistorySectionGap, scale);
            h2Label = Fit(y, WidgetLayoutMetrics.HistoryLabelH, innerW);
            h2Plot = Fit(h2Label.Bottom + ScalePx(WidgetLayoutMetrics.HistoryLabelToPlot, scale),
                WidgetLayoutMetrics.HistoryPlotH, innerW);

            y = h2Plot.Bottom + ScalePx(WidgetLayoutMetrics.HistorySectionGap, scale);
            topHeader = Fit(y, WidgetLayoutMetrics.TopHeaderH, innerW);
            y = topHeader.Bottom + ScalePx(WidgetLayoutMetrics.GapTextToBar, scale);

            for (var i = 0; i < WidgetLayoutMetrics.TopRowCount; i++)
            {
                var row = Fit(y, WidgetLayoutMetrics.TopRowH, innerW);
                topRows.Add(row);
                y += ScalePx(WidgetLayoutMetrics.TopRowPitch, scale);
            }
        }

        var contentBottom = 0;
        var plan = new WidgetLayoutPlan(headerLeft, freeRect, ramGauge, commitLine, commitGauge,
            cpuLine, cpuGauge, diskLine, diskGauge, h1Label, h1Plot, h2Label, h2Plot, topHeader, topRows, 0,
            ramDonut, ramSummary, titleRect, closeRect);
        foreach (var r in plan.NonEmptyRects())
            if (r.Bottom > contentBottom) contentBottom = r.Bottom;

        return plan with { ContentBottom = contentBottom };
    }
}
