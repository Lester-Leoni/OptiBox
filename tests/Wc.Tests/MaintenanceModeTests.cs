using Wc.Core.Settings;
using Wc.Core.Updates;
using Xunit;

namespace Wc.Tests;

public sealed class MaintenanceModeTests
{
    [Fact]
    public void OldSettingsOpenInSimpleMode()
    {
        var loaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{"DarkTheme":true}""")!.Normalized();
        Assert.True(loaded.DarkTheme);
        Assert.False(loaded.AdvancedMode);
        Assert.Null(loaded.PrivacyProfileSession);
        Assert.Empty(loaded.ExcludedPackageUpdates);
    }

    [Fact]
    public void NormalizedSettingsKeepModeProfileAndPackageExclusions()
    {
        var session = Guid.NewGuid();
        var normalized = new AppSettings
        {
            AdvancedMode = true,
            PrivacyProfileSession = session,
            ExcludedPackageUpdates = ["Vendor.Sample", " Vendor.Sample ", ""],
        }.Normalized();

        Assert.True(normalized.AdvancedMode);
        Assert.Equal(session, normalized.PrivacyProfileSession);
        Assert.Equal(["Vendor.Sample"], normalized.ExcludedPackageUpdates);
    }

    [Fact]
    public void DriverSelectionRejectsEmptyAndConflictingRevisions()
    {
        var key = new DriverSelection(Guid.NewGuid(), 1);
        DriverUpdates.ValidateSelection([key]);
        Assert.Throws<ArgumentException>(() => DriverUpdates.ValidateSelection([]));
        Assert.Throws<ArgumentException>(() => DriverUpdates.ValidateSelection([key, key with { Revision = 2 }]));
        Assert.Throws<ArgumentException>(() => DriverUpdates.ValidateSelection([new DriverSelection(Guid.Empty, 1)]));
        Assert.Throws<ArgumentException>(() => DriverUpdates.ValidateSelection(
            Enumerable.Range(0, DriverUpdates.MaxSelection + 1).Select(_ => new DriverSelection(Guid.NewGuid(), 1)).ToArray()));
    }
}
