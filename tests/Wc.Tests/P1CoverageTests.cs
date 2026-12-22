using Wc.Core.Clean;
using Wc.Core.Platform;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

/// <summary>P1 batch: pending-restart detection, the per-file plan view used by the
/// preview dialog, and one honest size format for lists/logs.</summary>
public sealed class P1CoverageTests
{
    [Fact]
    public void PendingReboot_NoMarkers_IsNotPending()
    {
        var status = PendingReboot.Decide(new[]
        {
            (false, PendingReboot.FileRename),
            (false, PendingReboot.Servicing),
            (false, PendingReboot.WindowsUpdate),
        });

        Assert.False(status.Pending);
        Assert.Empty(status.Reasons);
        Assert.Equal("НЕТ", status.ShortText);
        Assert.Equal("не требуется", status.Explanation);
    }

    [Fact]
    public void PendingReboot_AnyMarker_IsPending_WithEveryReasonNamed()
    {
        var status = PendingReboot.Decide(new[]
        {
            (false, PendingReboot.FileRename),
            (true, PendingReboot.Servicing),
            (true, PendingReboot.WindowsUpdate),
        });

        Assert.True(status.Pending);
        Assert.Equal(2, status.Reasons.Count);
        Assert.Equal("ДА", status.ShortText);
        Assert.Contains("обслуживание компонентов", status.Explanation, StringComparison.Ordinal);
        Assert.Contains("обновления Windows", status.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public void PendingReboot_Read_NeverThrows()
    {
        // Real registry on the test machine: either answer is fine, a crash is not.
        var status = PendingReboot.Read();

        Assert.NotNull(status.Reasons);
        Assert.Equal(status.Reasons.Count > 0, status.Pending);
    }

    [Fact]
    public void CleanPlanView_GroupsAndFilters_AreDeterministic()
    {
        var items = new[]
        {
            new CleanItem("a", "r1", "Chrome", "C:" + (char)92 + "Chrome" + (char)92 + "Cache" + (char)92 + "a.bin", 300, DateTime.UtcNow),
            new CleanItem("b", "r1", "Chrome", "C:" + (char)92 + "Chrome" + (char)92 + "Cache" + (char)92 + "b.bin", 100, DateTime.UtcNow),
            new CleanItem("c", "r2", "Edge", "C:" + (char)92 + "Edge" + (char)92 + "c.bin", 200, DateTime.UtcNow),
        };

        var groups = CleanPlanView.Groups(items);
        Assert.Equal(2, groups.Count);
        Assert.Equal("r1", groups[0].RuleId);
        Assert.Equal(2, groups[0].Files);
        Assert.Equal(400, groups[0].Bytes);

        // biggest first inside the filter, case-insensitive path match
        var chrome = CleanPlanView.Filter(items, "r1", null);
        Assert.Equal(["a", "b"], chrome.Select(i => i.Id).ToArray());
        Assert.Equal(["c"], CleanPlanView.Filter(items, null, "EDGE").Select(i => i.Id).ToArray());
        Assert.Equal(2, CleanPlanView.Filter(items, null, null, limit: 2).Count);
        Assert.Empty(CleanPlanView.Filter(items, null, "nothing-matches"));
    }

    [Fact]
    public void CleanPlanView_Counter_IsHonestAboutTheCap()
    {
        Assert.Equal("файлов: 10", CleanPlanView.Counter(10, 10));
        var capped = CleanPlanView.Counter(3, 10);
        Assert.Contains("3", capped, StringComparison.Ordinal);
        Assert.Contains("10", capped, StringComparison.Ordinal);
        Assert.Contains("лимит", capped, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanPreview_StratifiedSliceAndWholePlanTotals_WorkAbovePreviewLimit()
    {
        // Build a synthetic plan with 3,200 files across 3 rules:
        // - r1 has 3,190 small/medium files at the start, plus 1 huge 999,999,999-byte file at the end
        // - r2 has 5 tiny files at the end (would be completely missed by .Take(3000))
        // - r3 has 4 files at the end
        var items = new List<CleanItem>(3200);
        var now = DateTime.UtcNow;
        for (int i = 0; i < 3190; i++)
            items.Add(new CleanItem($"r1-{i}", "r1", "Rule One", $"C:\\Temp\\r1\\f{i}.tmp", 100 + i, now));
        items.Add(new CleanItem("r1-huge", "r1", "Rule One", "C:\\Temp\\r1\\huge.bin", 999_999_999, now));
        for (int i = 0; i < 5; i++)
            items.Add(new CleanItem($"r2-{i}", "r2", "Rule Two", $"C:\\Temp\\r2\\g{i}.tmp", 50 + i, now));
        for (int i = 0; i < 4; i++)
            items.Add(new CleanItem($"r3-{i}", "r3", "Rule Three", $"C:\\Temp\\r3\\h{i}.tmp", 75 + i, now));

        var slice = CleanPlanView.BuildPreviewSlice(items);
        Assert.Equal(CleanPlanView.PreviewLimit, slice.Count);
        Assert.Equal("r1-huge", slice[0].Id); // largest file of the entire plan is first
        Assert.Contains(slice, i => i.RuleId == "r1");
        Assert.Contains(slice, i => i.RuleId == "r2"); // every rule is represented
        Assert.Contains(slice, i => i.RuleId == "r3");

        var wholeGroups = CleanPlanView.Groups(items);
        var dto = new Wc.Core.Elevation.BrokerJobs.CleanAnalyzeResultDto(
            items.Sum(i => i.Bytes),
            items.Count,
            Truncated: false,
            MissingPaths: [],
            ItemsPreview: slice.Select(i => new Wc.Core.Elevation.BrokerJobs.CleanItemDto(
                i.Id, i.RuleId, i.RuleTitle, i.Path, i.Bytes, i.LastWriteUtc)).ToArray(),
            RuleTotals: wholeGroups.Select(g => new Wc.Core.Elevation.BrokerJobs.RuleTotalDto(
                g.RuleId, g.Title, g.Files, g.Bytes)).ToArray(),
            SkippedRules: [],
            SessionId: Guid.NewGuid());

        Exception? staError = null;
        var t = new System.Threading.Thread(() =>
        {
            try
            {
                using var dlg = new Wc.App.CleanPreviewDialog(dto, allowConfirm: true);
                Assert.Equal(wholeGroups.Count, dlg.DisplayedGroups.Count);
                Assert.Equal(3191, Assert.Single(dlg.DisplayedGroups, g => g.RuleId == "r1").Files);
                Assert.Equal(5, Assert.Single(dlg.DisplayedGroups, g => g.RuleId == "r2").Files);
                Assert.Equal(4, Assert.Single(dlg.DisplayedGroups, g => g.RuleId == "r3").Files);
                Assert.Contains("3\u00A0000", dlg.CounterText.Replace(' ', '\u00A0')); // 3 000
                Assert.Contains("3\u00A0200", dlg.CounterText.Replace(' ', '\u00A0')); // 3 200
                Assert.Contains("итоги по правилам — по всему плану", dlg.CounterText);
                Assert.Contains("фильтр ищет только среди показанных", dlg.CounterText);
                Assert.NotNull(dlg.ConfirmButtonText);
                Assert.Contains("200", dlg.ConfirmButtonText); // 3200 - 3000 = 200 not shown
                Assert.True(dlg.ConfirmEnabled);
            }
            catch (Exception ex) { staError = ex; }
        });
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.Start();
        t.Join();
        if (staError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(staError).Throw();
    }

    [Fact]
    public void ByteSize_FormatsEveryMagnitude()
    {
        Assert.Equal("0 Б", ByteSize.Format(0));
        Assert.Equal("512 Б", ByteSize.Format(512));
        Assert.Equal("2 КБ", ByteSize.Format(2048));
        Assert.EndsWith("МБ", ByteSize.Format(5 * 1024 * 1024), StringComparison.Ordinal);
        Assert.EndsWith("ГБ", ByteSize.Format(3L * 1024 * 1024 * 1024), StringComparison.Ordinal);
        Assert.Equal("н/д", ByteSize.Format(-1));
    }

    [Fact]
    public void RestorePointOwnership_OnlyOurPointsAreDeletable()
    {
        Assert.True(Wc.Core.Safety.RestorePointOwnership.IsOwn("OptiBox: before privacy"));
        Assert.True(Wc.Core.Safety.RestorePointOwnership.IsOwn("  OptiBox: manual restore point"));
        Assert.False(Wc.Core.Safety.RestorePointOwnership.IsOwn("Windows Update: automatic"));
        Assert.False(Wc.Core.Safety.RestorePointOwnership.IsOwn("Перед установкой драйвера"));
        Assert.False(Wc.Core.Safety.RestorePointOwnership.IsOwn(null));
        Assert.False(Wc.Core.Safety.RestorePointOwnership.IsOwn("   "));
    }

    [Fact]
    public void SelfCheck_ReportsThePendingRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "wc-p1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var report = SelfCheck.Collect(root, includeRestorePoints: false, logLines: 0);
            var text = report.ToPlainText();

            Assert.Contains("перезагрузка Windows:", text, StringComparison.Ordinal);
            Assert.Contains(report.Reboot, text, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(report.Reboot));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* cleanup */ }
        }
    }
}
