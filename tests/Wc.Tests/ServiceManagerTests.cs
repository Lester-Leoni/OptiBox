using Wc.Core.Primitives;
using Xunit;
using Xunit.Abstractions;

namespace Wc.Tests;

/// <summary>Service primitive: read-only checks always; system mutation only behind
/// the WC_RUN_SYSTEM_TESTS=1 flag AND admin rights (never silent).</summary>
public sealed class ServiceManagerTests
{
    private readonly ITestOutputHelper _output;
    public ServiceManagerTests(ITestOutputHelper output) => _output = output;

    private static bool IsAdmin()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    [Fact]
    public void Read_DiagTrack_ReturnsSnapshot()
    {
        var snap = new ServiceManager().Read("DiagTrack");
        Assert.True(Enum.IsDefined(snap.Start), $"unexpected start type {snap.Start}");
        _output.WriteLine($"DiagTrack: {snap.Start}, delayed={snap.DelayedAutoStart}, running={snap.WasRunning}");
    }

    [Fact]
    public void Read_MissingService_ThrowsTypedError()
    {
        var ex = Assert.Throws<ServiceOperationException>(() => new ServiceManager().Read("OptiBoxDefinitelyNotAService"));
        Assert.Equal(1060, ex.Win32Error); // ERROR_SERVICE_DOES_NOT_EXIST - sentinel, not text parsing
    }

    [Fact]
    public void SetStartup_MissingService_IsNotApplicable()
    {
        var cs = new Wc.Core.Changes.ChangeSet();
        var change = new ServiceManager().SetStartup(cs, "OptiBoxDefinitelyNotAService", ServiceStartType.Disabled);
        Assert.Equal(Wc.Core.Changes.ChangeKind.NotApplicable, change.Kind);
    }

    [LiveFact("WC_RUN_SYSTEM_TESTS")]
    public void SetStartup_SystemService_WhenFlagged_GoesThroughFullCycleWithRevert()
    {
        // Opt-in system mutation: disable MapsBroker, verify, revert, verify read-back.
        if (Environment.GetEnvironmentVariable("WC_RUN_SYSTEM_TESTS") != "1")
        {
            _output.WriteLine("SKIPPED: set WC_RUN_SYSTEM_TESTS=1 to run live service mutation");
            return;
        }
        if (!IsAdmin())
        {
            _output.WriteLine("SKIPPED: admin rights required");
            return;
        }

        var cs = new Wc.Core.Changes.ChangeSet();
        var svc = new ServiceManager();
        var before = svc.Read("MapsBroker");

        try
        {
            var change = svc.SetStartup(cs, "MapsBroker", ServiceStartType.Disabled, stopIfRunning: true);
            Assert.Equal(Wc.Core.Changes.ChangeKind.Change, change.Kind);
            Assert.Equal(ServiceStartType.Disabled, svc.Read("MapsBroker").Start);

            var reverts = cs.RevertAll();
            Assert.Equal(Wc.Core.Changes.RevertOutcome.Restored, Assert.Single(reverts).Outcome);

            var after = svc.Read("MapsBroker");
            Assert.Equal(before.Start, after.Start);
        }
        finally
        {
            // hard guarantee: never leave the system service disabled
            ServiceManager.RestoreCore(new ServiceOpData("MapsBroker", (int)before.Start, before.DelayedAutoStart, before.WasRunning));
        }
    }
}
