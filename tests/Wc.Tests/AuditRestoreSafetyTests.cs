using Wc.Core.Safety;
using Xunit;

namespace Wc.Tests;

public sealed class AuditRestoreSafetyTests
{
    [Fact]
    public void VerifiedPointLeavesEveryOlderPointAndWindowsPolicyUntouched()
    {
        var provider = FakeRestorePoint.Created();
        provider.Frequency = 1440;
        provider.SeedForeign((41, 1), (42, 2));
        provider.Seed((51, 3), (52, 4), (53, 5));

        Assert.Equal("created (verified)", RestorePointGate.Check(provider, "test", "not applied").Result);
        Assert.Equal(6, provider.Points.Count);
        Assert.Empty(provider.DeletedShadows);
        Assert.Equal(0, provider.FrequencyWrites);
    }

    [Fact]
    public void ManualRequestRespectsWindowsPolicyAndRetainsExistingPoints()
    {
        var provider = FakeRestorePoint.Refused();
        provider.Frequency = 1440;
        provider.Seed((51, 3));
        Assert.Equal(RestorePointService.PointResult.Refused, RestorePointGate.CreateManual(provider, "test").Result);
        Assert.Empty(provider.DeletedShadows);
        Assert.Equal(0, provider.FrequencyWrites);
    }

    [Fact]
    public void VerifiedFreshExistingPointCanAuthorizeAfterRefusal()
    {
        var provider = FakeRestorePoint.Refused(DateTime.UtcNow.AddHours(-1));
        Assert.Equal("fresh (existing)", RestorePointGate.Check(provider, "test", "not applied").Result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-25)]
    public void FutureStaleOrUnavailablePointCannotAuthorize(int relativeHours)
    {
        DateTime? newest = relativeHours == 0 ? null : DateTime.UtcNow.AddHours(relativeHours);
        var provider = FakeRestorePoint.Refused(newest);
        Assert.Throws<SafetyGateException>(() => RestorePointGate.Check(provider, "test", "not applied"));
        Assert.Empty(provider.DeletedShadows);
        Assert.Equal(0, provider.FrequencyWrites);
    }

    [Fact]
    public void UnknownCreationResultCannotAuthorizeWithoutIndependentPoint()
    {
        Assert.Throws<SafetyGateException>(() => RestorePointGate.Check(new UnknownProvider(), "test", "not applied"));
    }

    [Theory]
    [InlineData(0, "CREATED", RestorePointService.PointResult.Created)]
    [InlineData(2, "REFUSED", RestorePointService.PointResult.Refused)]
    [InlineData(4, "UNVERIFIED", RestorePointService.PointResult.CreatedUnverified)]
    [InlineData(0, null, RestorePointService.PointResult.Error)]
    [InlineData(0, "", RestorePointService.PointResult.Error)]
    [InlineData(0, "UNVERIFIED", RestorePointService.PointResult.Error)]
    [InlineData(0, "CREATED extra", RestorePointService.PointResult.Error)]
    [InlineData(2, "CREATED", RestorePointService.PointResult.Error)]
    [InlineData(4, "", RestorePointService.PointResult.Error)]
    [InlineData(3, "ERR unavailable", RestorePointService.PointResult.Error)]
    public void ExitCodeAndCheckpointReceiptMustAgree(int code, string? receipt, RestorePointService.PointResult expected) =>
        Assert.Equal(expected, RestorePointService.Classify(code, receipt).Result);

    [Fact]
    public void FreshnessRequiresAnUnambiguousUtcReceipt()
    {
        var now = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var receipt = $"OK {now:O}";
        Assert.Equal(now, RestorePointService.ParseNewestPoint(0, receipt));
        Assert.Null(RestorePointService.ParseNewestPoint(0, receipt.TrimEnd('Z')));
        Assert.Null(RestorePointService.ParseNewestPoint(0, "OK invalid"));
        Assert.Null(RestorePointService.ParseNewestPoint(null, receipt));
        Assert.Null(RestorePointService.ParseNewestPoint(2, receipt));
        Assert.Null(RestorePointService.ParseNewestPoint(0, null));
    }

    [Fact]
    public void HelperErrorCannotBeConvertedIntoApprovalByAnOlderPoint()
    {
        var provider = FakeRestorePoint.Error();
        provider.SeedForeign((10, 1));
        Assert.Throws<SafetyGateException>(() => RestorePointGate.Check(provider, "test", "not applied"));
        Assert.Empty(provider.DeletedShadows);
        Assert.Equal(0, provider.FrequencyWrites);
    }

    private sealed class UnknownProvider : IRestorePointProvider
    {
        public RestorePointService.Outcome Create(string description) =>
            new(RestorePointService.PointResult.CreatedUnverified, "unknown");
        public DateTime? GetNewestPointUtc() => null;
        public IReadOnlyList<RestorePointInfo> ListPoints() => throw new NotSupportedException();
        public void DeleteShadow(string shadowId) => throw new NotSupportedException();
        public int? ReadCreationFrequency() => throw new NotSupportedException();
        public void WriteCreationFrequency(int? minutes) => throw new NotSupportedException();
    }
}

