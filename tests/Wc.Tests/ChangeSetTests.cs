using Wc.Core.Changes;
using Xunit;

namespace Wc.Tests;

public class ChangeSetTests
{
    private sealed class FakeStep(RevertOutcome outcome) : IRevertStep
    {
        public int Calls { get; private set; }
        public string Description => "fake step";
        public RevertOutcome Revert() { Calls++; return outcome; }
    }

    private sealed class ThrowingStep : IRevertStep
    {
        public string Description => "throwing step";
        public RevertOutcome Revert() => throw new InvalidOperationException("boom");
    }

    private static Change Applied(IRevertStep? step = null) =>
        new(ChangeKind.Change, "t", "applied", step);

    [Fact]
    public void Add_AppliedWithoutRevert_IsRejected()
    {
        var cs = new ChangeSet();
        Assert.Throws<InvalidOperationException>(() => cs.Add(Applied(step: null)));
    }

    [Fact]
    public void Add_SkipWithoutRevert_IsAllowed()
    {
        var cs = new ChangeSet();
        cs.Add(new Change(ChangeKind.Skip, "t", "already", null));
        Assert.Single(cs.Changes);
        Assert.Empty(cs.UncompensatedChanges);
    }

    [Fact]
    public void Add_AllKindsWithoutRevert_AreAllowed()
    {
        // Only Change is compensable-mandatory; the other kinds never mutate.
        var cs = new ChangeSet();
        cs.Add(new Change(ChangeKind.Skip, "t", "skip", null));
        cs.Add(new Change(ChangeKind.NotApplicable, "t", "missing", null));
        cs.Add(new Change(ChangeKind.Refused, "t", "denied", null));
        cs.Add(new Change(ChangeKind.Irreversible, "t", "opaque", null));
        Assert.Equal(4, cs.Changes.Count);
        Assert.Empty(cs.UncompensatedChanges);
    }

    [Fact]
    public void RevertAll_GoesInReverseOrder()
    {
        var cs = new ChangeSet();
        var first = new FakeStep(RevertOutcome.Restored);
        var second = new FakeStep(RevertOutcome.Restored);
        cs.Add(Applied(first));
        cs.Add(Applied(second));
        cs.Add(new Change(ChangeKind.Skip, "t", "skip", null));

        var results = cs.RevertAll();

        Assert.Equal(2, results.Count);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.Equal(RevertOutcome.Restored, results[0].Outcome);
        Assert.Equal(RevertOutcome.Restored, results[1].Outcome);
    }

    [Fact]
    public void RevertAll_OneFailingStep_DoesNotStopTheRest()
    {
        var cs = new ChangeSet();
        var good = new FakeStep(RevertOutcome.Restored);
        cs.Add(Applied(new ThrowingStep()));
        cs.Add(Applied(good));

        var results = cs.RevertAll();

        Assert.Equal(2, results.Count);
        // reverse order: the good step was added last, so it reverts first
        Assert.Equal(RevertOutcome.Restored, results[0].Outcome);
        Assert.Equal(RevertOutcome.Failed, results[1].Outcome);
        Assert.Equal(1, good.Calls);
    }

    [Fact]
    public void RevertAll_PreservesOutcomeClassification()
    {
        var cs = new ChangeSet();
        cs.Add(Applied(new FakeStep(RevertOutcome.Conflict)));
        cs.Add(Applied(new FakeStep(RevertOutcome.AlreadyRestored)));

        var results = cs.RevertAll();

        Assert.Equal(RevertOutcome.AlreadyRestored, results[0].Outcome);
        Assert.Equal(RevertOutcome.Conflict, results[1].Outcome);
    }
}
