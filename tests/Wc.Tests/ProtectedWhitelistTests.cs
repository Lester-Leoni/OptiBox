using Wc.Core.Catalog;
using Wc.Core.Primitives;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit M-13: the AppX whitelist must have ONE source of truth. The executing
/// list lives in AppxService; the apps.json copy is for review - and this test fails the
/// build the moment the two drift apart (someone editing apps.json believing it changes
/// protection would otherwise get a decorative no-op).</summary>
public sealed class ProtectedWhitelistTests
{
    [Fact]
    public void AppsJsonProtectedPackages_MatchAppxService_List()
    {
        var fromCatalog = CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps).ProtectedPackages;
        var fromPrimitive = AppxService.ProtectedPackages;

        Assert.NotEmpty(fromCatalog);
        Assert.Equal(
            fromPrimitive.ToHashSet(StringComparer.OrdinalIgnoreCase),
            fromCatalog.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void RuntimeApplicability_ExcludesFutureBuildEntries_FromCatalog()
    {
        // audit M-14, agent side: an entry whose minBuild is beyond this machine's build
        // is not executable through FindEntry's data source - the same filter the UI uses.
        var doc = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy);
        var build = OsBuildCurrent();
        var applicable = CatalogStore.Applicable(doc);
        Assert.Equal(
            doc.Entries.Count(e => e.Applicability is null || e.Applicability.Covers(build)),
            applicable.Count);

        static int OsBuildCurrent() => Wc.Core.Platform.OsBuild.Current();
    }
}
