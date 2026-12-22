using Wc.Core.Safety;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit §8 (29.11): the helper output parser of RestorePointService.ListPoints.
/// The bug this locks in: a WMI failure used to surface as a clean "0 points" - the page
/// showed "нет точек" while points existed, because every row died on the WMI DATETIME
/// string before reaching the parser.</summary>
public sealed class RestorePointParseTests
{
    private const string Line = "P|58|2026-11-29T02:13:16.2822950Z|{7930E9F2-5531-4E9D-87C4-CC2BF2DDC0B9}|OptiBox: section 8 probe";

    [Fact]
    public void PointLine_ParsesAllFields()
    {
        var (points, error) = RestorePointService.ParseHelperOutput(Line + "\n");
        Assert.Null(error);
        var p = Assert.Single(points);
        Assert.Equal(58, p.SequenceNumber);
        Assert.Equal(new DateTime(2026, 11, 29, 2, 13, 16, DateTimeKind.Utc).AddTicks(2822950), p.CreatedUtc);
        Assert.Equal("{7930E9F2-5531-4E9D-87C4-CC2BF2DDC0B9}", p.ShadowId);
        Assert.Equal("OptiBox: section 8 probe", p.Description);
    }

    [Fact]
    public void NoShadowId_AndEmptyDescription_AreNull()
    {
        var (points, error) = RestorePointService.ParseHelperOutput("P|7|2026-11-29T02:13:16.0000000Z||\n");
        Assert.Null(error);
        var p = Assert.Single(points);
        Assert.Equal(7, p.SequenceNumber);
        Assert.Null(p.ShadowId);
        Assert.Null(p.Description);
    }

    [Fact]
    public void ErrorLine_IsReported_AndNeverMasksAsZeroPoints()
    {
        var (points, error) = RestorePointService.ParseHelperOutput("ERR|General failure\r\n");
        Assert.Empty(points);
        Assert.Equal("General failure", error);
    }

    [Fact]
    public void PointsAndErrorTogether_PointsWin_ErrorStillVisible()
    {
        var (points, error) = RestorePointService.ParseHelperOutput(Line + "\nERR|partial\r\n");
        Assert.Single(points);
        Assert.Equal("partial", error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\r\n")]
    public void EmptyOutput_IsHonestEmpty_NotAnError(string? content)
    {
        // System Restore off entirely is a legitimate "0 points", not a failure
        var (points, error) = RestorePointService.ParseHelperOutput(content);
        Assert.Empty(points);
        Assert.Null(error);
    }
}
