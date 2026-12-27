using System.Drawing;
using Wc.App;
using Xunit;
using Wc.Core.Localization;
using Wc.Core.Settings;
using Wc.Core.Status;

namespace Wc.Tests;

public sealed class PulseLayoutAndLifecycleTests
{
    public static IEnumerable<object[]> ModesAndScales()
    {
        foreach (var mode in new[] { "mini", "compact", "expanded" })
            foreach (var scale in new[] { 1.0f, 1.25f, 1.5f, 1.75f, 2.0f })
                yield return new object[] { mode, scale };
    }

    private static bool OverlapArea(Rectangle a, Rectangle b) =>
        a.Width > 0 && a.Height > 0 && b.Width > 0 && b.Height > 0
        && a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    private static void AssertNoOverlap(IReadOnlyCollection<Rectangle> rects)
    {
        var list = rects.ToArray();
        for (var i = 0; i < list.Length; i++)
            for (var j = i + 1; j < list.Length; j++)
                Assert.False(OverlapArea(list[i], list[j]),
                    $"Rect {i} {list[i]} overlaps rect {j} {list[j]}");
    }

    [Theory]
    [MemberData(nameof(ModesAndScales))]
    public void Layout_AllElementsStayInsidePreferredClientSize(string mode, float scale)
    {
        var size = WidgetLayout.PreferredSize(mode, showCommitBar: true, dpiScale: scale);
        var plan = WidgetLayout.Compute(mode, size.Width, size.Height, scale, showCommitBar: true);
        Assert.All(plan.NonEmptyRects(), r =>
        {
            Assert.True(r.X >= 0 && r.Y >= 0, $"negative origin {r}");
            Assert.True(r.Right <= size.Width, $"right overflow: {r} vs width {size.Width}");
            Assert.True(r.Bottom <= size.Height, $"bottom overflow: {r} vs height {size.Height}");
        });
        Assert.True(plan.ContentBottom <= size.Height);
    }

    [Theory]
    [MemberData(nameof(ModesAndScales))]
    public void Layout_ElementsNeverOverlap_EvenWhenCommitBarHidden(string mode, float scale)
    {
        foreach (var commit in new[] { true, false })
        {
            var size = WidgetLayout.PreferredSize(mode, commit, scale);
            var plan = WidgetLayout.Compute(mode, size.Width, size.Height, scale, commit);
            AssertNoOverlap(plan.NonEmptyRects().ToArray());
        }
    }

    [Theory]
    [InlineData(1.0f)]
    [InlineData(1.5f)]
    [InlineData(2.0f)]
    public void Expanded_AlwaysHasFiveNonOverlappingTopRows(float scale)
    {
        var size = WidgetLayout.PreferredSize("expanded", true, scale);
        var plan = WidgetLayout.Compute("expanded", size.Width, size.Height, scale, true);
        Assert.Equal(5, plan.TopRowRects.Count);
        Assert.All(plan.TopRowRects, r => Assert.True(r.Height >= 18 && r.Bottom <= size.Height));
        AssertNoOverlap(plan.TopRowRects);
    }

    [Fact]
    public void Mini_BottomCpuLine_IsNotClipped_AndHasNoCommitSlot()
    {
        foreach (var scale in new[] { 1.0f, 1.25f, 1.5f, 2.0f })
        {
            var size = WidgetLayout.PreferredSize("mini", true, scale);
            var plan = WidgetLayout.Compute("mini", size.Width, size.Height, scale, true);
            Assert.True(plan.CpuLineRect.Height >= 18);
            Assert.True(plan.CpuLineRect.Bottom <= size.Height - (int)scale);
            Assert.Equal(Rectangle.Empty, plan.CommitLineRect);
            Assert.Equal(Rectangle.Empty, plan.CommitGaugeRect);
        }
    }

    [Fact]
    public void WidgetLayout_InvalidInputs_AreNormalizedWithoutThrowing()
    {
        foreach (var scale in new[] { float.NaN, float.PositiveInfinity, 0f, -2f, 99f })
        {
            var plan = WidgetLayout.Compute("bogus-mode", -50, -10, scale, true);
            Assert.Empty(plan.TopRowRects);
            Assert.All(plan.NonEmptyRects(), r => Assert.True(r.Width >= 0 && r.Height >= 0));
        }
    }

    [Fact]
    public void WidgetLayout_UnknownModeFallsBackToCompact()
    {
        var size = WidgetLayout.PreferredSize("weird", true, 1f);
        var plan = WidgetLayout.Compute("weird", size.Width, size.Height, 1f, true);
        Assert.Empty(plan.TopRowRects);
        Assert.Equal(Rectangle.Empty, plan.History1PlotRect);
        Assert.True(plan.CpuGaugeRect.Width > 0);
        Assert.True(plan.DiskGaugeRect.Width > 0);
    }

    [Fact]
    public void Widget_ExposesNoActivateAndToolWindowStyles()
    {
        RunSta(() =>
        {
            using var widget = new SystemLoadWidget(new WidgetSettings { Mode = "compact" });
            Assert.True(widget.HasNoActivateStyle);
            Assert.True(widget.HasToolWindowStyle);
        });
    }

    [Fact]
    public void Widget_RenderToBitmap_AllModesAndSnapshots_DoesNotThrow()
    {
        RunSta(() =>
        {
            var snap = new SystemLoadSnapshot(32UL << 30, 18UL << 30, 14UL << 30, 20UL << 30, 48UL << 30,
                6UL << 30, 37.5, 120L << 30, 500L << 30, DateTime.UtcNow, 18.0, 4096);
            var top = Enumerable.Range(1, 7)
                .Select(i => new ProcessRow(1000 + i, "process-" + i, 500_000_000L * i, 300_000_000L * i,
                    DateTime.UtcNow, false))
                .ToArray();

            foreach (var mode in new[] { "mini", "compact", "expanded" })
            {
                using var widget = new SystemLoadWidget(new WidgetSettings { Mode = mode });
                Assert.Equal(mode, widget.Mode);
                widget.ShowSnapshot(snap, top);
                RenderToBitmap(widget);

                var zeroSnap = snap with { TotalRamBytes = 0, CommitLimitBytes = 0, CommitTotalBytes = 0 };
                widget.ShowSnapshot(zeroSnap, []);
                RenderToBitmap(widget);
            }
        });
    }

    [Fact]
    public void TopProcesses_AreNotSampled_WhenHiddenOrNotExpanded()
    {
        RunSta(() =>
        {
            using var widget = new SystemLoadWidget(new WidgetSettings { Mode = "expanded" });
            var calls = 0;
            widget.TopProcessesProvider = _ => { Interlocked.Increment(ref calls); return []; };

            widget.RequestTopIfNeeded(false);
            widget.ApplyMode("compact");
            widget.RequestTopIfNeeded(true);
            Thread.Sleep(150);
            Assert.Equal(0, Volatile.Read(ref calls));
        });
    }

    [Fact]
    public void TopProcesses_SingleFlight_DiscardsStaleResultAfterModeChange()
    {
        RunSta(() =>
        {
            using var widget = new SystemLoadWidget(new WidgetSettings { Mode = "expanded" });
            var calls = 0;
            using var release = new ManualResetEventSlim(false);
            widget.TopProcessesProvider = _ =>
            {
                Interlocked.Increment(ref calls);
                release.Wait(TimeSpan.FromSeconds(5));
                return new[] { new ProcessRow(1, "stale", 10, 5, null, false) };
            };

            widget.RequestTopIfNeeded(true);
            // Spin briefly until background worker enters provider.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref calls) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Assert.Equal(1, Volatile.Read(ref calls));

            widget.RequestTopIfNeeded(true); // single-flight rejects a second concurrent run
            Thread.Sleep(50);
            Assert.Equal(1, Volatile.Read(ref calls));

            widget.ApplyMode("mini"); // invalidates seq and clears _top
            release.Set();
            deadline = DateTime.UtcNow.AddSeconds(5);
            while (widget.ActiveTopSamplings != 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Assert.Equal(0, widget.ActiveTopSamplings);
            Assert.Empty(widget.TopProcessesSnapshot);
        });
    }

    [Fact]
    public void TopProcesses_AppliesFreshResult_WhenRequestStillCurrent()
    {
        RunSta(() =>
        {
            using var widget = new SystemLoadWidget(new WidgetSettings { Mode = "expanded" });
            widget.TopProcessesProvider = _ => Enumerable.Range(1, 5)
                .Select(i => new ProcessRow(i, "p" + i, 100 * i, 80 * i, null, false))
                .ToArray();

            widget.RequestTopIfNeeded(true);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (widget.ActiveTopSamplings != 0 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Assert.Equal(0, widget.ActiveTopSamplings);
            Assert.Equal(5, widget.TopProcessesSnapshot.Count);
        });
    }

    [Fact]
    public void NewMenuLabel_HasEnglishTranslation()
    {
        Assert.Equal("Move with keyboard (focus)",
            Loc.TranslateFor(UiLanguage.English, "Переместить с клавиатуры (фокус)"));
    }

    private static void RenderToBitmap(SystemLoadWidget widget)
    {
        using var bmp = new Bitmap(Math.Max(1, widget.Width), Math.Max(1, widget.Height));
        using var g = Graphics.FromImage(bmp);
        widget.Render(g);
        widget.ShowSnapshot(new SystemLoadSnapshot(0, 0, 0, 0, 0, 0, 0, 0, 0, DateTime.MinValue), null);
        widget.Render(g);
    }

    private static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA test thread timed out");
        if (captured is not null) throw new Xunit.Sdk.XunitException("STA test failed: " + captured);
    }
}
