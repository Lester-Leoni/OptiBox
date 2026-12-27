using System.Drawing;
using System.Text.Json;
using Wc.App;
using Wc.Core.Localization;
using Wc.Core.Settings;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class PulseMemoryAndAlertTests
{
    private const ulong Gb = 1UL << 30;

    [Fact]
    public void ClampPercent_HandlesNaNInfinityAndOutOfRange()
    {
        Assert.Equal(0, RamDisplayModel.ClampPercent(double.NaN));
        Assert.Equal(0, RamDisplayModel.ClampPercent(-12.5));
        Assert.Equal(0, RamDisplayModel.ClampPercent(0));
        Assert.Equal(42.5, RamDisplayModel.ClampPercent(42.5));
        Assert.Equal(100, RamDisplayModel.ClampPercent(140));
        Assert.Equal(100, RamDisplayModel.ClampPercent(double.PositiveInfinity));
    }

    [Theory]
    [InlineData(14UL * 1073741824UL, 18UL * 1073741824UL, 32UL * 1073741824UL, true)]
    [InlineData(5UL, 10UL, 10UL, true)] // available > total
    [InlineData(20UL, 0UL, 10UL, true)] // used > total
    [InlineData(ulong.MaxValue, 1UL, ulong.MaxValue, true)]
    [InlineData(1UL, ulong.MaxValue, ulong.MaxValue - 1, true)]
    [InlineData(0UL, 0UL, 0UL, false)]
    public void RamComposition_AlwaysSumsTo100_AndNeverExceedsBounds(ulong used, ulong avail, ulong total, bool hasData)
    {
        var c = RamDisplayModel.RamComposition(used, avail, total);
        Assert.Equal(hasData, c.HasData);
        Assert.InRange(c.UsedPct, 0, 100);
        Assert.InRange(c.FreePct, 0, 100);
        if (hasData) Assert.Equal(100.0, c.UsedPct + c.FreePct, 10);
        else Assert.Equal(0, c.UsedPct + c.FreePct);
    }

    [Theory]
    [InlineData(84.9, MetricSeverity.Normal)]
    [InlineData(85.0, MetricSeverity.Warning)]
    [InlineData(90.0, MetricSeverity.Warning)]
    [InlineData(90.1, MetricSeverity.Danger)]
    public void RamSeverity_ThresholdBoundaries(double pct, MetricSeverity expected) =>
        Assert.Equal(expected, RamDisplayModel.RamSeverity(pct));

    [Theory]
    [InlineData(79.9, MetricSeverity.Normal)]
    [InlineData(80.0, MetricSeverity.Warning)]
    [InlineData(90.0, MetricSeverity.Warning)]
    [InlineData(90.1, MetricSeverity.Danger)]
    public void CommitSeverity_ThresholdBoundaries(double pct, MetricSeverity expected) =>
        Assert.Equal(expected, RamDisplayModel.CommitSeverity(pct));

    [Fact]
    public void CommitPercent_ZeroLimitReturnsNull_AndClampsAbove100()
    {
        Assert.Null(RamDisplayModel.CommitPercent(100, 0));
        Assert.Equal(MetricSeverity.Normal, RamDisplayModel.CommitSeverity(null));
        Assert.Equal(100, RamDisplayModel.CommitPercent(200, 100)!.Value);
        Assert.Equal(50, RamDisplayModel.CommitPercent(50, 100)!.Value);
    }

    [Fact]
    public void WidgetSettings_Normalized_ClampsRangesAndCleansWhitelist()
    {
        var items = new List<string>
        {
            @"C:\Games\game.exe", "bad name.exe", "  ", ".exe", ".hidden", "evil/*.exe",
            "Game.exe", "game.EXE", "гаме.exe", "browser-app_1.2",
        };
        items.AddRange(Enumerable.Range(0, 100).Select(i => $"app{i}.exe"));
        var s = new WidgetSettings
        {
            RamStyle = "pie3d",
            HistoryWindowSeconds = 120,
            HighRamNotifyPercent = 40,
            HighCommitNotifyPercent = 99,
            HideFullscreenWhitelist = items.ToArray(),
        }.Normalized();

        Assert.Equal("bar", s.RamStyle);
        Assert.Equal(60, s.HistoryWindowSeconds);
        Assert.Equal(80, s.HighRamNotifyPercent);
        Assert.Equal(98, s.HighCommitNotifyPercent);
        Assert.InRange(s.HideFullscreenWhitelist.Length, 1, 32);
        Assert.Equal("Game.exe", s.HideFullscreenWhitelist[0]);
        Assert.DoesNotContain(s.HideFullscreenWhitelist, x => x.Contains('\\') || x.Contains(' '));
        Assert.Equal(1, s.HideFullscreenWhitelist.Count(x => string.Equals(x, "game.exe", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain("гаме.exe", s.HideFullscreenWhitelist);

        var donut = new WidgetSettings { RamStyle = "donut", HistoryWindowSeconds = 600, HighRamNotifyPercent = 120 }.Normalized();
        Assert.Equal("donut", donut.RamStyle);
        Assert.Equal(600, donut.HistoryWindowSeconds);
        Assert.Equal(95, donut.HighRamNotifyPercent);
    }

    [Fact]
    public void WidgetSettings_JsonRoundTrip_PreservesNewSettings()
    {
        var s = new WidgetSettings
        {
            RamStyle = "donut", ShowCommitBar = false, HistoryWindowSeconds = 600,
            NotifyHighMemory = true, HighRamNotifyPercent = 88, HighCommitNotifyPercent = 91,
            HideFullscreenWhitelist = ["borderless.exe", "render_host"],
        }.Normalized();
        var json = JsonSerializer.Serialize(s);
        var back = JsonSerializer.Deserialize<WidgetSettings>(json)!.Normalized();
        Assert.Equal(s.RamStyle, back.RamStyle);
        Assert.Equal(s.ShowCommitBar, back.ShowCommitBar);
        Assert.Equal(s.HistoryWindowSeconds, back.HistoryWindowSeconds);
        Assert.Equal(s.NotifyHighMemory, back.NotifyHighMemory);
        Assert.Equal(s.HighRamNotifyPercent, back.HighRamNotifyPercent);
        Assert.Equal(s.HighCommitNotifyPercent, back.HighCommitNotifyPercent);
        Assert.Equal(s.HideFullscreenWhitelist, back.HideFullscreenWhitelist);
    }

    [Fact]
    public void ConfigProfile_WhitelistDiffAndWidgetNormalization_Work()
    {
        var before = new AppSettings { Widget = new WidgetSettings { HideFullscreenWhitelist = ["alpha.exe"] } };
        var doc = new ConfigProfileDocument
        {
            Settings = new ConfigProfileSettings
            {
                Widget = new WidgetSettings
                {
                    HideFullscreenWhitelist = ["beta.exe"], // same count, different name!
                    RamStyle = "broken",
                    HighRamNotifyPercent = 10,
                },
            },
        };
        var merged = ConfigProfileService.Merge(doc, before);
        Assert.Equal("bar", merged.Widget.RamStyle);
        Assert.Equal(80, merged.Widget.HighRamNotifyPercent);
        Assert.Equal(["beta.exe"], merged.Widget.HideFullscreenWhitelist);

        var diff = ConfigProfileService.Diff(before, merged);
        Assert.Contains(diff, d => d.Contains("белый список fullscreen") && d.Contains("alpha.exe") && d.Contains("beta.exe"));
    }

    [Fact]
    public void ThresholdAlertTracker_RequiresSustain_EnforcesCooldownAndRearm()
    {
        var t = new ThresholdAlertTracker();
        var t0 = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        const double ramTh = 90, commitTh = 92;

        Assert.False(t.Update(t0, 95, 50, ramTh, commitTh, true));
        Assert.False(t.Update(t0.AddSeconds(5), 95, 50, ramTh, commitTh, true)); // 5 s spike -> silent
        Assert.True(t.Update(t0.AddSeconds(10), 95, 50, ramTh, commitTh, true));  // 10 s sustained -> alert
        Assert.False(t.Update(t0.AddSeconds(20), 95, 50, ramTh, commitTh, true)); // armed=false
        Assert.False(t.Update(t0.AddMinutes(1), 96, 93, ramTh, commitTh, true));  // cooldown -> silent

        // Re-arm band: 82% is above 80% (min(90,92)-10), so it must NOT re-arm.
        Assert.False(t.Update(t0.AddMinutes(2), 82, 50, ramTh, commitTh, true));
        Assert.False(t.Update(t0.AddMinutes(2).AddSeconds(15), 95, 50, ramTh, commitTh, true));
        Assert.False(t.Armed);

        // Drop below 80% re-arms, but cooldown (10 min) still blocks a second alert before 12:10.
        Assert.False(t.Update(t0.AddMinutes(3), 75, 40, ramTh, commitTh, true));
        Assert.True(t.Armed);
        Assert.False(t.Update(t0.AddMinutes(3).AddSeconds(10), 95, 40, ramTh, commitTh, true));
        Assert.False(t.Update(t0.AddMinutes(4), 95, 40, ramTh, commitTh, true));

        // Stayed above threshold continuously: once cooldown elapses (12:00:10 + 10 min), alert fires at once.
        Assert.True(t.Update(t0.AddMinutes(11), 95, 40, ramTh, commitTh, true));

        // Disabled resets everything (including cooldown): re-enabling needs fresh 10 s sustain.
        Assert.False(t.Update(t0.AddMinutes(12), 99, 99, ramTh, commitTh, false));
        Assert.False(t.Update(t0.AddMinutes(12).AddSeconds(5), 99, 99, ramTh, commitTh, true));
        Assert.True(t.Update(t0.AddMinutes(12).AddSeconds(15), 99, 99, ramTh, commitTh, true));
    }

    [Fact]
    public void ThresholdAlertTracker_CommitAloneCanTrigger_AndClockSkewResetsTimer()
    {
        var t = new ThresholdAlertTracker();
        var t0 = DateTime.UtcNow;
        Assert.False(t.Update(t0, 30, 93, 90, 92, true));
        Assert.False(t.Update(t0.AddSeconds(-30), 30, 93, 90, 92, true)); // backwards clock -> reset baseline to t0-30s
        Assert.False(t.Update(t0.AddSeconds(-25), 30, 93, 90, 92, true)); // only 5 s since new baseline
        Assert.True(t.Update(t0.AddSeconds(-20), 30, 93, 90, 92, true));   // 10 s since new baseline
    }

    public static IEnumerable<object[]> ModesStylesAndScales()
    {
        foreach (var mode in new[] { "mini", "compact", "expanded" })
        foreach (var style in new[] { "bar", "donut" })
        foreach (var scale in new[] { 1.0f, 1.5f, 2.0f })
            yield return [mode, style, scale];
    }

    [Theory]
    [MemberData(nameof(ModesStylesAndScales))]
    public void Layout_DonutAndBar_NoOverlapInsideBounds_AcrossModesAndDpi(string mode, string style, float scale)
    {
        foreach (var commit in new[] { true, false })
        {
            var size = WidgetLayout.PreferredSize(mode, commit, scale, style);
            var plan = WidgetLayout.Compute(mode, size.Width, size.Height, scale, commit, style);
            Assert.All(plan.NonEmptyRects(), r =>
            {
                Assert.True(r.X >= 0 && r.Y >= 0 && r.Right <= size.Width && r.Bottom <= size.Height, $"{r} outside {size}");
            });
            var rects = plan.NonEmptyRects().ToArray();
            for (var i = 0; i < rects.Length; i++)
                for (var j = i + 1; j < rects.Length; j++)
                    Assert.False(rects[i].Width > 0 && rects[j].Width > 0 &&
                        rects[i].X < rects[j].Right && rects[j].X < rects[i].Right &&
                        rects[i].Y < rects[j].Bottom && rects[j].Y < rects[i].Bottom,
                        $"overlap {rects[i]} vs {rects[j]} ({mode}/{style}/commit={commit})");

            if (style == "donut")
            {
                Assert.True(plan.RamDonutRect.Width > 0);
                Assert.Equal(Rectangle.Empty, plan.RamGaugeRect);
            }
            else
            {
                Assert.Equal(Rectangle.Empty, plan.RamDonutRect);
                Assert.True(plan.RamGaugeRect.Height >= 14 * scale - 1);
            }
        }
    }

    [Fact]
    public void Widget_Render_BarDonutAndHistory_CoversNaNAndHistoryLimits()
    {
        RunSta(() =>
        {
            var history700 = Enumerable.Range(0, 700)
                .Select(i => new LoadHistoryPoint(i % 101, i % 97, (i * 3) % 101, DateTime.UtcNow.AddSeconds(-i)))
                .ToList();

            foreach (var mode in new[] { "mini", "compact", "expanded" })
            foreach (var style in new[] { "bar", "donut" })
            {
                using var w = new SystemLoadWidget(new WidgetSettings
                {
                    Mode = mode, RamStyle = style, HistoryWindowSeconds = 600, ShowCommitBar = true,
                });
                w.SeedHistoryForTest(history700);
                Assert.Equal(600, w.HistoryPointCount);

                var snap = new SystemLoadSnapshot(32 * Gb, 9 * Gb, 23 * Gb, 41 * Gb, 45 * Gb, 5 * Gb,
                    double.NaN, 50L << 30, 500L << 30, DateTime.UtcNow, double.NaN, 1000);
                w.ShowSnapshot(snap, [new ProcessRow(10, "mem-heavy", 100, 900, null, false)]);
                using var bmp = new Bitmap(w.Width, w.Height);
                using var g = Graphics.FromImage(bmp);
                w.Render(g); // with 600 points

                w.SeedHistoryForTest([history700[0]]); // 1 point
                w.Render(g);

                w.SeedHistoryForTest([]); // 0 points
                w.Render(g);

                var nullCommit = snap with { CommitLimitBytes = 0, CpuPercent = 22.2 };
                w.ShowSnapshot(nullCommit);
                w.Render(g);

                var zero = snap with { TotalRamBytes = 0 };
                w.ShowSnapshot(zero);
                w.Render(g);
                Assert.Equal(Loc.Tr("Нет данных о нагрузке."), w.DescribeForAccessibility());
            }
        });
    }

    [Fact]
    public void Widget_HistoryWindow60_SelectsLast60Of600Points()
    {
        RunSta(() =>
        {
            using var w = new SystemLoadWidget(new WidgetSettings { Mode = "expanded", HistoryWindowSeconds = 60 });
            w.SeedHistoryForTest(Enumerable.Range(0, 600).Select(i => new LoadHistoryPoint(i % 101, null, 0, DateTime.UtcNow)));
            var window = w.WindowHistory;
            Assert.Equal(60, window.Count);
            Assert.Equal(540 % 101, window[0].RamPct);
        });
    }

    [Fact]
    public void ProcessService_List_SupportsPrivateBytesSort_WithoutThrowing()
    {
        var byPrivate = ProcessService.List(25, ProcessSortOrder.PrivateBytes);
        Assert.NotEmpty(byPrivate);
        Assert.True(byPrivate.Count <= 25);
        Assert.True(byPrivate.Zip(byPrivate.Skip(1)).All(p => p.First.PrivateBytes >= p.Second.PrivateBytes));
        var legacy = ProcessService.List(10);
        Assert.True(legacy.Count <= 10);
        Assert.True(legacy.Zip(legacy.Skip(1)).All(p => p.First.WorkingSetBytes >= p.Second.WorkingSetBytes));
    }

    private sealed class FakeGracefulProcess : IGracefulProcess
    {
        public string Name { get; init; } = "editor.exe";
        public DateTime? StartTimeUtc { get; init; }
        public bool CloseReturns { get; init; } = true;
        public bool WaitReturns { get; init; } = true;
        public int CloseCalls { get; private set; }
        public int WaitCalls { get; private set; }
        public bool Disposed { get; private set; }
        public bool CloseMainWindow() { CloseCalls++; return CloseReturns; }
        public bool WaitForExit(int milliseconds) { WaitCalls++; return WaitReturns; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void CloseGracefully_ProtectedSelfAndMismatchedPid_NeverSendCloseOrKill()
    {
        var opened = 0;
        var protectedResult = ProcessService.CloseGracefullyCore(1234, "lsass.exe", null, 4000, _ =>
        {
            opened++;
            return new FakeGracefulProcess { Name = "lsass.exe" };
        });
        Assert.False(protectedResult.Ok);
        Assert.Equal(0, opened);

        var selfResult = ProcessService.CloseGracefullyCore(Environment.ProcessId, "anything", null, 4000, _ => null);
        Assert.False(selfResult.Ok);

        var wrongName = ProcessService.CloseGracefullyCore(1234, "expected.exe", null, 4000, _ => new FakeGracefulProcess { Name = "other.exe" });
        Assert.False(wrongName.Ok);

        var started = DateTime.UtcNow.AddMinutes(-5);
        var reused = new FakeGracefulProcess { Name = "expected.exe", StartTimeUtc = started.AddSeconds(30) };
        var startMismatch = ProcessService.CloseGracefullyCore(1234, "expected.exe", started, 4000, _ => reused);
        Assert.False(startMismatch.Ok);
        Assert.Equal(0, reused.CloseCalls);
        Assert.Equal(0, reused.WaitCalls);
        Assert.True(reused.Disposed);
    }

    [Fact]
    public void CloseGracefully_NoWindowOrTimeout_ReturnsFalseWithoutKill()
    {
        var noWindow = new FakeGracefulProcess { CloseReturns = false };
        var r1 = ProcessService.CloseGracefullyCore(4321, "editor.exe", null, 4000, _ => noWindow);
        Assert.False(r1.Ok);
        Assert.Equal(1, noWindow.CloseCalls);
        Assert.Equal(0, noWindow.WaitCalls);
        Assert.True(noWindow.Disposed);
        Assert.DoesNotContain("Kill", noWindow.GetType().GetMethods().Select(m => m.Name));

        var hung = new FakeGracefulProcess { CloseReturns = true, WaitReturns = false };
        var r2 = ProcessService.CloseGracefullyCore(4321, "editor.exe", null, 4000, _ => hung);
        Assert.False(r2.Ok);
        Assert.Contains("Принудительное завершение не выполнялось", r2.Detail);
        Assert.Equal(1, hung.CloseCalls);
        Assert.Equal(1, hung.WaitCalls);
        Assert.True(hung.Disposed);
    }

    [Fact]
    public void CloseGracefully_HappyPathAndAlreadyExited_ReturnOk()
    {
        var okProc = new FakeGracefulProcess { CloseReturns = true, WaitReturns = true };
        var ok = ProcessService.CloseGracefullyCore(4321, "editor.exe", null, 4000, _ => okProc);
        Assert.True(ok.Ok);
        Assert.Equal(1, okProc.CloseCalls);
        Assert.Equal(1, okProc.WaitCalls);
        Assert.True(okProc.Disposed);

        var gone = ProcessService.CloseGracefullyCore(4321, "editor.exe", null, 4000, _ => null);
        Assert.True(gone.Ok);
    }

    [Fact]
    public void WhitelistMatching_AndPresets_BehaveAsSpecified()
    {
        Assert.True(RamDisplayModel.IsWhitelistedFullscreenProcess("MyGame.exe", ["mygame"]));
        Assert.True(RamDisplayModel.IsWhitelistedFullscreenProcess("mygame", ["MYGAME.EXE"]));
        Assert.False(RamDisplayModel.IsWhitelistedFullscreenProcess("other.exe", ["mygame"]));
        Assert.False(RamDisplayModel.IsWhitelistedFullscreenProcess("mygame", ["dir\\mygame"]));

        var baseSettings = new WidgetSettings { Mode = "mini", RamStyle = "bar", NotifyHighMemory = true };
        var mem = WidgetDisplayPresets.Apply("memory", baseSettings);
        Assert.Equal("compact", mem.Mode);
        Assert.Equal("donut", mem.RamStyle);
        Assert.True(mem.ShowCommitBar);
        Assert.Equal(60, mem.HistoryWindowSeconds);
        Assert.True(mem.NotifyHighMemory); // unrelated setting preserved

        var full = WidgetDisplayPresets.Apply("full", baseSettings);
        Assert.Equal("expanded", full.Mode);
        Assert.Equal(600, full.HistoryWindowSeconds);

        var balance = WidgetDisplayPresets.Apply("balance", full);
        Assert.Equal("expanded", balance.Mode);
        Assert.Equal(600, balance.HistoryWindowSeconds);
    }

    [Fact]
    public void RamConsumersDialog_SortsTop50ByPrivateBytes_AndUsesSeamsWithoutRealProcesses()
    {
        RunSta(() =>
        {
            var rows = Enumerable.Range(1, 80)
                .Select(i => new ProcessRow(1000 + i, "p" + i, 10_000L * i, 50L * (80 - i), null, false))
                .ToArray();
            var snap = new SystemLoadSnapshot(32 * Gb, 18 * Gb, 14 * Gb, 20 * Gb, 48 * Gb, 6 * Gb,
                20, 100L << 30, 500L << 30, DateTime.UtcNow);
            var closeCalls = 0;
            using var dialog = new RamConsumersDialog(snap,
                processProvider: _ => rows,
                closeAction: (_, _, _) => { closeCalls++; return (true, "ok"); });
            Assert.Equal(0, closeCalls);
            dialog.ApplyRows(rows);
            Assert.Equal(50, dialog.ItemCount);
            Assert.False(string.IsNullOrWhiteSpace(dialog.SummaryText));
            Assert.Contains("commit", dialog.SummaryText, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void EnPlanV3_KeyStrings_AreTranslatedAndConsistent()
    {
        Assert.Equal("Who is using memory…", Loc.TranslateFor(UiLanguage.English, "Кто съедает память…"));
        Assert.Equal("Commit charge: {0} of {1}", Loc.TranslateFor(UiLanguage.English, "Память (commit): {0} из {1}"));
        Assert.Equal("Balance", Loc.TranslateFor(UiLanguage.English, "Баланс"));
        Assert.Empty(EnStrings.Duplicates);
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
