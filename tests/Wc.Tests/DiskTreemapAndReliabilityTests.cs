using System.Drawing;
using System.Text;
using Wc.App;
using Wc.Core.Localization;
using Wc.Core.Status;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

public sealed class DiskTreemapAndReliabilityTests
{
    public static IEnumerable<object[]> BoundsCases()
    {
        foreach (var n in new[] { 1, 5, 30 })
        foreach (var (w, h) in new[] { (400f, 300f), (900f, 120f), (120f, 600f) })
            yield return [n, w, h];
    }

    private static float IntersectArea(RectangleF a, RectangleF b)
    {
        var w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        var h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        return w > 0 && h > 0 ? w * h : 0f;
    }

    [Theory]
    [MemberData(nameof(BoundsCases))]
    public void TreemapLayout_AreaEqualsBoundsAndNoPairwiseOverlap(int count, float w, float h)
    {
        var bounds = new RectangleF(10, 20, w, h);
        var items = Enumerable.Range(0, count).Select(i => ($"item-{i}", (i + 1) * 137L)).ToArray();
        var rects = TreemapLayout.Compute(items, bounds);
        Assert.Equal(Math.Min(count, 30), rects.Count);

        foreach (var r in rects)
        {
            Assert.True(r.Bounds.X >= bounds.X - 0.001f && r.Bounds.Y >= bounds.Y - 0.001f);
            Assert.True(r.Bounds.Right <= bounds.Right + 0.01f && r.Bounds.Bottom <= bounds.Bottom + 0.01f);
            Assert.True(r.Bounds.Width >= 0 && r.Bounds.Height >= 0);
        }
        for (var i = 0; i < rects.Count; i++)
            for (var j = i + 1; j < rects.Count; j++)
                Assert.True(IntersectArea(rects[i].Bounds, rects[j].Bounds) < 0.001f, $"overlap {i} vs {j}");

        var sumArea = rects.Sum(r => r.Bounds.Width * r.Bounds.Height);
        Assert.True(Math.Abs(sumArea - w * h) <= 0.05f, $"area sum {sumArea} vs {w * h}");
    }

    [Fact]
    public void TreemapLayout_ProportionalityTwoItems300And100_IsThreeToOne()
    {
        var rects = TreemapLayout.Compute([("A", 300), ("B", 100)], new RectangleF(0, 0, 400, 100));
        Assert.Equal(2, rects.Count);
        var aArea = rects[0].Bounds.Width * rects[0].Bounds.Height;
        var bArea = rects[1].Bounds.Width * rects[1].Bounds.Height;
        Assert.True(Math.Abs(aArea / bArea - 3.0) < 0.01, $"ratio {aArea / bArea}");
    }

    [Fact]
    public void TreemapLayout_IgnoresNonPositiveAndEmptyBounds_AggregatesOverflow()
    {
        Assert.Empty(TreemapLayout.Compute([("a", 0), ("b", -5), ("", 10)], new RectangleF(0, 0, 100, 100)));
        Assert.Empty(TreemapLayout.Compute([("a", 10)], new RectangleF(0, 0, 0, 100)));
        Assert.Empty(TreemapLayout.Compute([("a", 10)], new RectangleF(0, 0, 100, 0)));
        Assert.Empty(TreemapLayout.Compute([], new RectangleF(0, 0, 100, 100)));

        var items = Enumerable.Range(1, 50).Select(i => ("k" + i, i * 10L)).ToArray();
        var capped = TreemapLayout.Compute(items, new RectangleF(0, 0, 500, 200), maxDepthItems: 30);
        Assert.True(capped.Count <= 30);
        Assert.True(Math.Abs(capped.Sum(r => r.Bounds.Width * r.Bounds.Height) - 100_000f) < 0.1f);
    }

    [Fact]
    public void ReadTree_BuildsTopKAndSyntheticRemainder_WithExactSumsAndCancellation()
    {
        var root = Path.Combine(Path.GetTempPath(), "wc-s9-tree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            void WriteBytes(string rel, int bytes)
            {
                var p = Path.Combine(root, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, new byte[bytes]);
            }
            WriteBytes(@"A\A1\f1.bin", 100);
            WriteBytes(@"A\A2\f2.bin", 200);
            WriteBytes(@"B\f3.bin", 500);
            WriteBytes(@"C\f4.bin", 100);

            var nodes = DiskUsageService.ReadTree(root, topLevel1: 2, topChildrenPerFolder: 1);
            Assert.Equal(3, nodes.Count); // B, A, plus synthetic Other(C)
            var b = nodes.Single(n => n.Name == "B");
            Assert.Equal(500, b.Bytes);
            Assert.False(b.IsSyntheticAggregate);

            var a = nodes.Single(n => n.Name == "A");
            Assert.Equal(300, a.Bytes);
            Assert.Equal(2, a.Children.Count); // A2 (200) + synthetic remainder (100)
            Assert.True(a.Children.Last().IsSyntheticAggregate);
            Assert.Equal(100, a.Children.Last().Bytes);
            Assert.Equal(a.Bytes, a.Children.Sum(c => c.Bytes));

            var other = nodes.Single(n => n.IsSyntheticAggregate && n.Path.Length == 0);
            Assert.Equal(100, other.Bytes); // C folder omitted beyond topLevel1=2

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => DiskUsageService.ReadTree(root, 20, 12, cancelled.Token));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public void ParseReliabilityJson_SupportsArraySingleObjectAndEmptyInputs()
    {
        var arr = ReliabilitySummaryService.ParseReliabilityJson("""{"Events":[{"TimeCreated":"2026-12-26T10:00:00Z","Id":41,"ProviderName":"Kernel-Power","Level":1,"Message":"Power loss"}],"DumpFolderAccessible":false,"DumpCount":null}""");
        Assert.Equal(1, arr.EventCount);
        Assert.Equal(1, arr.CriticalCount);
        Assert.Null(arr.RecentMinidumpCount);

        var single = ReliabilitySummaryService.ParseReliabilityJson("""{"Events":{"TimeCreated":"2026-12-26T10:00:00Z","Id":7,"ProviderName":"disk","Level":2,"Message":"io"}}""");
        Assert.Equal(1, single.EventCount);

        Assert.Equal(0, ReliabilitySummaryService.ParseReliabilityJson("""{"Events":[]}""").EventCount);
        Assert.Equal(0, ReliabilitySummaryService.ParseReliabilityJson("null").EventCount);
        Assert.NotNull(ReliabilitySummaryService.ParseReliabilityJson("bad-json{").QueryError);
    }

    [Fact]
    public void ParseReliabilityJson_DistinguishesZeroDumpsFromNoAccess()
    {
        var noAccess = ReliabilitySummaryService.ParseReliabilityJson("""{"Events":[],"DumpFolderAccessible":false,"DumpCount":0,"DumpBytes":0}""");
        Assert.False(noAccess.MinidumpFolderAccessible);
        Assert.Null(noAccess.RecentMinidumpCount); // NOT 0 when inaccessible!
        Assert.Null(noAccess.RecentMinidumpBytes);

        var zeroDumps = ReliabilitySummaryService.ParseReliabilityJson("""{"Events":[],"DumpFolderAccessible":true,"DumpCount":0,"DumpBytes":null}""");
        Assert.True(zeroDumps.MinidumpFolderAccessible);
        Assert.Equal(0, zeroDumps.RecentMinidumpCount);

        var twoDumps = ReliabilitySummaryService.ParseReliabilityJson("""{"Events":[],"DumpFolderAccessible":true,"DumpCount":"2","DumpBytes":"4096"}""");
        Assert.Equal(2, twoDumps.RecentMinidumpCount);
        Assert.Equal(4096L, twoDumps.RecentMinidumpBytes);
    }

    [Fact]
    public void ParseReliabilityJson_CapsOver200Events_AndSurvivesBadTypes()
    {
        var sb = new StringBuilder("{\"Events\":[");
        for (var i = 0; i < 205; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"TimeCreated\":\"2026-12-26T10:00:00Z\",\"Id\":\"" + (i % 3 == 0 ? "abc" : i.ToString()) + "\",\"ProviderName\":\"disk\",\"Level\":2,\"Message\":\"m" + i + "\"}");
        }
        sb.Append("],\"DumpFolderAccessible\":false}");
        var s = ReliabilitySummaryService.ParseReliabilityJson(sb.ToString());
        Assert.True(s.Truncated);
        Assert.Equal(200, s.EventCount);
        Assert.Equal(200, s.TopEvents.Count);
    }

    [Theory]
    [InlineData("BugCheck", 1001, "Сбой: 0x124 (0x0000000000000000)", ReliabilityCategory.BugCheck)]
    [InlineData("EventLog BugCheck", 1001, "STOP 0x0000000A", ReliabilityCategory.BugCheck)]
    [InlineData("WHEA-Logger", 19, "Hardware error", ReliabilityCategory.HardwareSuspect)]
    [InlineData("Microsoft-Windows-Kernel-Power", 41, "The system has rebooted without cleanly shutting down", ReliabilityCategory.UnexpectedShutdown)]
    [InlineData("disk", 7, "The device has a bad block", ReliabilityCategory.StorageSuspect)]
    [InlineData("Ntfs", 55, "corruption", ReliabilityCategory.StorageSuspect)]
    [InlineData("stornvme", 129, "reset to device", ReliabilityCategory.StorageSuspect)]
    public void ReliabilityClassifier_RecognizesCategories(string provider, int id, string msg, ReliabilityCategory expected) =>
        Assert.Equal(expected, ReliabilityClassifier.Classify(provider, id, msg));

    [Fact]
    public void ReliabilityClassifier_ExtractsHexCodesFromLocalisedMessages_AndGroups25IntoOne()
    {
        Assert.Equal(["0x124"], ReliabilityClassifier.ExtractBugCheckCodes("Код 0x124 ошибка машины").ToArray());
        Assert.Equal(["0x0000000A"], ReliabilityClassifier.ExtractBugCheckCodes("STOP 0x0000000a (0x0, 0x2) second").Take(1).ToArray());
        Assert.Equal(2, ReliabilityClassifier.ExtractBugCheckCodes("0x124 then 0x0000000A and 0x9F third").Length); // max 2 distinct

        var baseTime = DateTime.UtcNow.AddDays(-1);
        var events = Enumerable.Range(0, 25)
            .Select(i => new ReliabilityEventRow(baseTime.AddMinutes(i), 7, "disk", 2, $"разный текст ошибки {i} 0x{1000 + i:X}"))
            .Concat(Enumerable.Range(0, 3).Select(i => new ReliabilityEventRow(baseTime, 55, "Ntfs", 2, "ntfs msg " + i)))
            .ToArray();
        var groups = ReliabilityClassifier.GroupTopEvents(events).ToArray();
        Assert.Equal(2, groups.Length);
        Assert.Equal(25, groups[0].Count); // ordered by Count desc -> 25-group first
        Assert.Equal("disk", groups[0].ProviderName);
        Assert.Equal(3, groups[1].Count);
    }

    [Fact]
    public void UiDialogs_ConstructAndApplySeamInSta_WithoutLiveScansOrJumps()
    {
        Exception? captured = null;
        var t = new Thread(() =>
        {
            try
            {
                using var map = new DiskMapDialog([]);
                Assert.NotNull(map);

                var summary = new ReliabilitySummary(25, 2, 1,
                    Enumerable.Range(1, 25).Select(i => new ReliabilityEventRow(DateTime.UtcNow, 41, "Kernel-Power", 1, "m" + i)).ToArray(),
                    ["0x124"], null, null, false, false, null);
                using var rel = new ReliabilitySummaryDialog(() => summary);
                rel.ApplySummaryForTest(summary);
                Assert.Equal(1, rel.RowCount); // 25 Kernel-Power events grouped into 1 row
            }
            catch (Exception ex) { captured = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)));
        if (captured is not null) throw new Xunit.Sdk.XunitException("STA failed: " + captured);
    }

    [Fact]
    public void S9Strings_HaveEnglishTranslations()
    {
        Assert.Equal("Other folders ({0})", Loc.TranslateFor(UiLanguage.English, "Остальные папки ({0})"));
        Assert.Empty(EnStrings.Duplicates);
    }
}
