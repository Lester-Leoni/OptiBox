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
    public void PartialJobFailure_KeepsCompletedReceiptsForTheUi()
    {
        // AUD-05: job 2 failed, but job 1 already ran (and job 3 may have run too).
        var jobs = new[]
        {
            new BrokerJobRunner.JobRequest(WcCapability.CreateRestorePoint, "{}"),
            new BrokerJobRunner.JobRequest(WcCapability.CleanExecute, "{}"),
            new BrokerJobRunner.JobRequest(WcCapability.FlushDns, "{}"),
        };
        var results = new (bool Ok, string? ResultJson, string? Error)[]
        {
            (true, "{\"Result\":\"created (verified)\"}", null),
            (false, null, "boom"),
            (true, "{\"Ok\":true}", null),
        };
        var failure = BrokerJobRunner.FailureFromResults(jobs, results, 4242);
        Assert.NotNull(failure);
        Assert.False(failure!.Ok);
        Assert.Equal(4242, failure.ChildPid);
        Assert.Contains("CleanExecute", failure.Error, StringComparison.Ordinal);
        Assert.Contains("boom", failure.Error, StringComparison.Ordinal);
        Assert.Equal(3, failure.AllResults.Count);
        Assert.Equal("{\"Result\":\"created (verified)\"}", failure.AllResults[0]);
        Assert.Null(failure.AllResults[1]);
        Assert.Null(failure.ResultJson); // failed job had no receipt; never borrow job 3's JSON
        var withOwnReceipt = BrokerJobRunner.FailureFromResults(jobs,
            [(true, "{\"n\":0}", null), (false, "{\"Ok\":false}", "boom"), (true, "{\"Ok\":true}", null)], 4242);
        Assert.Equal("{\"Ok\":false}", withOwnReceipt!.ResultJson);
        Assert.Null(BrokerJobRunner.FailureFromResults(jobs, results.Select(r => (true, r.ResultJson, r.Error)).ToArray(), 1));
    }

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
