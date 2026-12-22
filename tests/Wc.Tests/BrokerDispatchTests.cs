using Wc.Core.Elevation;
using Xunit;

namespace Wc.Tests;

public sealed class BrokerDispatchTests
{
    [Theory]
    [InlineData(false, true, "{}", true)]
    [InlineData(false, true, null, false)]
    [InlineData(false, false, "{}", false)]
    [InlineData(true, false, "{}", true)]
    public void CompletedStepsRemainVisibleOnPartialCancellation(bool ok, bool cancelled, string? json, bool hasReceipt) =>
        Assert.Equal(hasReceipt, new BrokerResult(ok, cancelled, json, null, 0).HasResultReceipt);

    [Fact]
    public void CancelBeforeDispatchDoesNotSendJobs()
    {
        var session = new BrokerLiveSession();
        Assert.True(session.RequestCancel());
        Assert.False(session.DispatchUnlessCancelled(() =>
            throw new InvalidOperationException("A cancelled batch must not be sent")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void PackageCancellationSkipsEveryNotYetStartedRemoval(int beforeIndex)
    {
        var removed = new List<int>();
        int started = AgentHost.RunRemovalUntilCancelled(3,
            () => removed.Count >= beforeIndex, removed.Add);
        Assert.Equal(beforeIndex, started);
        Assert.Equal(Enumerable.Range(0, beforeIndex).ToArray(), removed);
    }

    [Fact]
    public void CancelBetweenDispatchAndHandlerIsNotDropped()
    {
        var session = new BrokerLiveSession();
        var events = new List<string>();
        Assert.True(session.DispatchUnlessCancelled(() => events.Add("jobs")));
        Assert.True(session.RequestCancel());
        session.AttachCancelHandler(() => events.Add("cancel"));
        Assert.Equal(new[] { "jobs", "cancel" }, events);
    }
}
