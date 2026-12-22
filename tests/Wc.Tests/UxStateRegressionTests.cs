using System.Runtime.InteropServices;
using Wc.App;
using Wc.Core.Clean;
using Wc.Core.Localization;
using Wc.Core.Primitives;
using Wc.Core.Status;
using Wc.Core.Updates;
using Xunit;

namespace Wc.Tests;

// No real scheduler, update provider, files, or app window.
public sealed class UxStateRegressionTests
{
    [Fact]
    public void InaccessibleTelemetryIsNotEvidenceOfMissingTasks()
    {
        var unavailable = SystemStatusService.ReadTelemetryTasks(_ => throw new UnauthorizedAccessException());
        Assert.Equal(0, unavailable.Total);
        Assert.True(unavailable.Unreadable > 0);
        var missing = SystemStatusService.ReadTelemetryTasks(_ => throw new COMException("missing", unchecked((int)0x80070002)));
        Assert.Equal((0, 0, 0), missing);
    }

    [Fact]
    public void IncompleteTelemetryPreservesKnownCounts()
    {
        var calls = 0;
        var result = SystemStatusService.ReadTelemetryTasks(path =>
        {
            calls++;
            if (calls == 1) throw new UnauthorizedAccessException();
            return [new TaskOpItem(path, calls == 2)];
        });
        Assert.Equal((1, calls - 1, 1), result);
    }

    private static List<ScannedFile> Group(int count, long size) => Enumerable.Range(0, count)
        .Select(index => new ScannedFile($"{size}-{index}", size, DateTime.UnixEpoch)).ToList();

    [Fact]
    public void PreviewNeverDisplaysJustOneMemberOfAPair()
    {
        var result = StorageSearch.BuildDuplicateResult([Group(2, 10), Group(999, 20)], 4, false);
        Assert.Equal(1001, result.TotalMatches);
        Assert.Equal(2, result.Groups);
        Assert.Equal(999, result.Matches.Count);
        Assert.Equal(0, result.PartialGroupSize);
        Assert.Equal(4, result.Skipped);
        Assert.False(result.Truncated);
        Assert.All(result.Matches, match => Assert.Equal(1, match.Group));
    }

    [Fact]
    public void AnOversizedFirstGroupIsLabelledAndBounded()
    {
        var result = StorageSearch.BuildDuplicateResult([Group(1001, 64), Group(3, 32)], 0, true);
        Assert.Equal(1004, result.TotalMatches);
        Assert.Equal(1000, result.Matches.Count);
        Assert.Equal(1001, result.PartialGroupSize);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void ADriverBatchThatNeedsManualSelectionCannotInstall()
    {
        var limit = DriverUpdates.MaxSelection;
        var over = new UpdateSelection(true, limit + 1);
        Assert.True(over.OverLimit);
        Assert.False(over.CanInstall);
        Assert.True(new UpdateSelection(true, limit).CanInstall);
        Assert.False(new UpdateSelection(true, 0).CanInstall);
        Assert.True(new UpdateSelection(false, limit + 1).CanInstall);
    }

    [Fact]
    public void NativeListItemTextDistinguishesCheckFromFocus()
    {
        var row = new WcCheckListItem("Example", RightHint: "Optional", Subtitle: "Vendor.App");
        var marked = row with { Checked = true };
        Assert.Contains(Loc.Tr("Флажок снят"), row.ToString());
        Assert.Contains(Loc.Tr("Флажок установлен"), marked.ToString());
        Assert.Contains("Vendor.App", marked.ToString());
        Assert.Contains("Optional", marked.ToString());
    }
}
