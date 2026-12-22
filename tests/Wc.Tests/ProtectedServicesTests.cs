using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Primitives;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit H-2: services now have the protected list that AppX always had.
/// Disabling or stopping a system-critical service is refused in the primitive itself,
/// before any SCM access, so even a crafted catalog/capability payload cannot do it.</summary>
public sealed class ProtectedServicesTests
{
    [Fact]
    public void ProtectedList_ContainsCoreSecurityServices()
    {
        foreach (var s in new[] { "RpcSs", "DcomLaunch", "WinDefend", "wscsvc", "EventLog", "mpssvc", "SamSs" })
            Assert.True(ServiceManager.IsProtected(s), $"{s} must be protected");
    }

    [Theory]
    [InlineData("rpcss")]      // case-insensitive
    [InlineData("WINDEFEND")]
    public void SetStartup_ProtectedService_IsRefused(string service)
    {
        var cs = new ChangeSet();
        var change = new ServiceManager().SetStartup(cs, service, ServiceStartType.Disabled, stopIfRunning: true);
        Assert.Equal(ChangeKind.Refused, change.Kind);
        Assert.Contains("защищена", change.Detail, StringComparison.Ordinal);
    }

    [LiveFact("WC_RUN_SYSTEM_TESTS")]
    public void SetStartup_ProtectedService_TargetingManual_IsNotBlockedByProtection()
    {
        // starting-type upgrades stay possible (e.g. restoring a service); Windows own
        // ACLs may still refuse the concrete write - but the reason must not be protection.
        // Audit 29.11: the revert must run even when an assert fails, or a real SCM
        // mutation (elevated runner) would survive the test.
        var cs = new ChangeSet();
        try
        {
            var change = new ServiceManager().SetStartup(cs, "WinDefend", ServiceStartType.Manual);
            Assert.DoesNotContain("защищена", change.Detail, StringComparison.Ordinal);
        }
        finally
        {
            cs.RevertAll();
        }
    }

    [LiveFact("WC_RUN_SYSTEM_TESTS")]
    public void StartNow_ProtectedService_IsAllowed()
    {
        // the defender-restore path starts protected services; on a running WinDefend
        // this is an honest Skip. Same finally rule as above.
        var cs = new ChangeSet();
        try
        {
            var change = new ServiceManager().StartNow(cs, "WinDefend");
            Assert.DoesNotContain("защищена", change.Detail, StringComparison.Ordinal);
        }
        finally
        {
            cs.RevertAll();
        }
    }

    [Fact]
    public void CatalogServiceOps_NeverDisableProtectedServices()
    {
        var doc = CatalogStore.LoadEmbedded(Wc.Core.Catalog.EmbeddedCatalog.Privacy);
        foreach (var entry in doc.Entries)
            foreach (var op in entry.Payload.Where(p => p.Op == "service" && p.StartNow != true))
                Assert.False(ServiceManager.IsProtected(op.Name!),
                    $"{entry.Id} disables protected service {op.Name}");
    }

    [Fact]
    public void Plan_ProtectedServiceDisable_PredictsRefusal()
    {
        var engine = new Wc.Core.Apply.ApplyEngine(Path.Combine(Path.GetTempPath(), $"wc-psvc-{Guid.NewGuid():N}"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp());
        var entry = new CatalogEntry
        {
            Id = "privacy.test.psvc",
            Category = "privacy",
            Title = "t",
            Risk = "low",
            Verification = new CatalogVerification { Evidence = "t", VerifiedAt = "2026-11-22", References = [] },
            Payload = [new CatalogOp { Op = "service", Name = "WinDefend", Startup = "Disabled" }],
        };
        var plan = engine.Plan(entry);
        var step = Assert.Single(plan);
        Assert.Equal(ChangeKind.Refused, step.Kind);
        // the plan reason is in the source language (audit 29.11 §3): "защищённая служба..."
        Assert.Contains("защищ", step.Reason, StringComparison.Ordinal);
    }
}
