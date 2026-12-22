using System.Text.Json;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Xunit;

namespace Wc.Tests;

/// <summary>Pure contract tests: no filesystem mutation, Shell, live tokens, UAC or restore provider.</summary>
public sealed class AuditRemediationCleanTests
{
    private static readonly DateTime Now = new(2026, 10, 2, 16, 30, 0, DateTimeKind.Utc);
    private static readonly CleanFileIdentity Identity = new(5, 7, 9, 11);
    private static readonly CleanItem Item = new("i", "rule", "label", "example.tmp", 100, Now)
    {
        Identity = Identity
    };

    private static CleanScan Plan(Guid session, bool cancelled = false) => new()
    {
        SessionId = session, TargetUserSid = "user-A", StartedUtc = Now,
        Items = [Item], RejectedPaths = [], MissingPaths = [], Cancelled = cancelled
    };

    [Fact]
    public void SignedPayloadStillRequiresTheRequestedSessionAndUser()
    {
        var id = Guid.NewGuid();
        var plan = JsonSerializer.Deserialize<CleanScan>(JsonSerializer.Serialize(Plan(id)));
        Assert.True(AgentHost.IsCurrentPlan(plan, id, "user-A", Now));
        Assert.Equal(Identity, Assert.Single(plan!.Items).Identity);
        Assert.False(AgentHost.IsCurrentPlan(plan, Guid.NewGuid(), "user-A", Now));
        Assert.False(AgentHost.IsCurrentPlan(plan, id, "user-B", Now));
        Assert.False(AgentHost.IsCurrentPlan(Plan(Guid.Empty), Guid.Empty, "user-A", Now));
        Assert.False(AgentHost.IsCurrentPlan(null, id, "user-A", Now));
    }

    [Fact]
    public void ExpiredFutureAndCancelledPlansAreNeverExecutable()
    {
        var id = Guid.NewGuid();
        var plan = Plan(id);
        Assert.True(AgentHost.IsCurrentPlan(plan, id, "user-A", Now.AddMinutes(30)));
        Assert.False(AgentHost.IsCurrentPlan(plan, id, "user-A", Now.AddMinutes(30).AddTicks(1)));
        Assert.False(AgentHost.IsCurrentPlan(plan, id, "user-A", Now.AddTicks(-1)));
        Assert.False(AgentHost.IsCurrentPlan(Plan(id, cancelled: true), id, "user-A", Now));
    }

    [Fact]
    public void TheFinalHandleMustMatchTheOriginalObjectLengthAndTime()
    {
        var t = Now.ToFileTimeUtc();
        Assert.True(SafeDeleter.MatchesSnapshot(Item, Identity, 100, t));
        Assert.False(SafeDeleter.MatchesSnapshot(Item, Identity with { Volume = 4 }, 100, t));
        Assert.False(SafeDeleter.MatchesSnapshot(Item, Identity with { Low = 6 }, 100, t));
        Assert.False(SafeDeleter.MatchesSnapshot(Item, Identity with { High = 6 }, 100, t));
        Assert.False(SafeDeleter.MatchesSnapshot(Item, Identity with { CreationTime = 10 }, 100, t));
        Assert.False(SafeDeleter.MatchesSnapshot(Item, Identity, 101, t));
        Assert.False(SafeDeleter.MatchesSnapshot(Item, Identity, 100, t + 1));
        Assert.False(SafeDeleter.MatchesSnapshot(Item with { Identity = null }, Identity, 100, t));
        Assert.False(SafeDeleter.MatchesSnapshot(Item with { Identity = default(CleanFileIdentity) }, default, 100, t));
    }

    [Fact]
    public void RecycleRequiresAnExplicitRecycleTransferAndNeverAutoConfirms()
    {
        Assert.NotEqual(0u, WindowsRecycler.Flags & 0x80000u); // FOFX_RECYCLEONDELETE
        Assert.NotEqual(0u, WindowsRecycler.Flags & 0x2000u);  // FOF_NO_CONNECTED_ELEMENTS
        Assert.Equal(0u, WindowsRecycler.Flags & 0x10u);      // no FOF_NOCONFIRMATION
        Assert.True(WindowsRecycler.IsRecycle(0x80));
        Assert.False(WindowsRecycler.IsRecycle(0));
        var guard = new RecycleProgress(Item, null);
        Assert.True(guard.PreDeleteItem(0, null!) < 0);
        Assert.Equal(DeleteOutcome.Unsafe, guard.Outcome);
        Assert.True(guard.PostDeleteItem(0, 0, 0, 1) < 0);
        Assert.NotEqual(DeleteOutcome.DeletedRecycled, guard.Outcome);
    }

    [Fact]
    public void RecycleMustHavePositivePerItemConfirmationAndADestination()
    {
        Assert.True(WindowsRecycler.Confirmed(true, 0, 1));
        Assert.True(WindowsRecycler.Confirmed(true, WindowsRecycler.CopyEngineDontProcessChildren, 1));
        Assert.False(WindowsRecycler.Confirmed(false, 0, 1));
        Assert.False(WindowsRecycler.Confirmed(true, 0, 0));
        Assert.False(WindowsRecycler.Confirmed(true, 1, 1));
        Assert.False(WindowsRecycler.Confirmed(true, 0x00270004, 1));
        Assert.False(WindowsRecycler.Confirmed(true, -1, 1));
        var guard = new RecycleProgress(Item, () => true);
        Assert.Equal(DeleteOutcome.Cancelled, guard.Outcome);
        Assert.False(guard.WasPreDeleteCalled);
        Assert.True(guard.PreDeleteItem(0x80, null!) < 0);
        Assert.True(guard.WasPreDeleteCalled);
        Assert.Equal(DeleteOutcome.Cancelled, guard.Outcome);
    }

    [Fact]
    public void RecycleFinalizeReceipts_MarksUnstartedQueuedItemsCancelled_AndPreservesConfirmedSuccesses()
    {
        var item1 = Item with { Path = "a.tmp" };
        var item2 = Item with { Path = "b.tmp" };
        var item3 = Item with { Path = "c.tmp" };
        var item4 = Item with { Path = "d.tmp" };

        // Case A: cancelled before PerformOperations() starts -> queued items with Attempted=false become Cancelled (not Failed).
        var preRun = new Dictionary<string, DeleteOutcome>(StringComparer.OrdinalIgnoreCase);
        WindowsRecycler.FinalizeReceipts(
            [item1, item2, item3],
            [(item1.Path, DeleteOutcome.Failed, false), (item2.Path, DeleteOutcome.Failed, false)],
            performStarted: false,
            isCancelled: true,
            preRun);
        Assert.Equal(DeleteOutcome.Cancelled, preRun[item1.Path]);
        Assert.Equal(DeleteOutcome.Cancelled, preRun[item2.Path]);
        Assert.Equal(DeleteOutcome.Cancelled, preRun[item3.Path]);

        // Case B: mid-batch cancellation -> confirmed item1 stays DeletedRecycled, item2 aborted at PreDelete stays Cancelled,
        // unreached item3 becomes Cancelled, unqueued item4 becomes Cancelled.
        var midBatch = new Dictionary<string, DeleteOutcome>(StringComparer.OrdinalIgnoreCase);
        WindowsRecycler.FinalizeReceipts(
            [item1, item2, item3, item4],
            [
                (item1.Path, DeleteOutcome.DeletedRecycled, true),
                (item2.Path, DeleteOutcome.Cancelled, true),
                (item3.Path, DeleteOutcome.Failed, false),
            ],
            performStarted: true,
            isCancelled: true,
            midBatch);
        Assert.Equal(DeleteOutcome.DeletedRecycled, midBatch[item1.Path]);
        Assert.Equal(DeleteOutcome.Cancelled, midBatch[item2.Path]);
        Assert.Equal(DeleteOutcome.Cancelled, midBatch[item3.Path]);
        Assert.Equal(DeleteOutcome.Cancelled, midBatch[item4.Path]);

        // Case C: rule blocker started mid-chunk -> PreDeleteItem aborts with DeleteOutcome.Running.
        var blockedGuard = new RecycleProgress(Item, () => false, _ => true);
        Assert.True(blockedGuard.PreDeleteItem(0x80, null!) < 0);
        Assert.Equal(DeleteOutcome.Running, blockedGuard.Outcome);
    }
}
