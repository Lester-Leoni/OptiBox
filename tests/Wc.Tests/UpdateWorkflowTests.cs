using System.Text.Json;
using Wc.App;
using Wc.Core.Elevation;
using Wc.Core.Localization;
using Wc.Core.Updates;
using Xunit;

namespace Wc.Tests;

// Synthetic offers only: no WinGet, WUA, UAC, live settings, devices or installers.
public sealed class UpdateWorkflowTests
{
    private static PackageOffer App(string id = "Vendor.App") => new("App", id, "ARP key", "1.0", "2.0", "winget", "");
    private static DriverOffer Driver() => new(new(Guid.NewGuid(), 3), "Test", "Vendor", "Display", DateTime.UnixEpoch, true);
    private static DriverSelection[] Keys() => [Driver().Selection, Driver().Selection, Driver().Selection];
    private static Task<PackageResult> Done(bool reboot = false) => Task.FromResult(new PackageResult(true, reboot, "OK"));

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void BatchNeverPicksExcludedOrOptionalItems(bool excluded, bool recommended, bool expected) =>
        Assert.Equal(expected, UpdateFlow.SelectForBatch(excluded, recommended));

    [Theory]
    [InlineData(false, false, true, true, false, true)]
    [InlineData(true, false, true, false, true, true)]
    [InlineData(true, false, true, true, false, false)]
    [InlineData(false, false, true, false, true, false)]
    [InlineData(false, false, true, true, true, false)]
    [InlineData(true, false, true, false, false, false)]
    [InlineData(false, true, true, true, false, false)]
    [InlineData(true, false, false, false, true, false)]
    public void EnforceLaneAndExplicitChoice(bool drivers, bool excluded, bool marked, bool package, bool driver, bool expected) =>
        Assert.Equal(expected, UpdateFlow.Allowed(drivers, excluded, marked, package, driver));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Unknown")]
    [InlineData("UNKNOWN")]
    [InlineData("Latest")]
    [InlineData("1.0 ")]
    [InlineData("1\n2")]
    public void UnknownOrAmbiguousVersionsCannotAuthorizeInstall(string? value) => Assert.False(PackageUpdates.Known(value));

    [Fact]
    public void ExactTargetRequiresKnownInstalledIdentityAndSingleApplicableKey()
    {
        var app = App();
        Assert.True(PackageUpdates.Exact(app, app.Id, 1, true));
        Assert.False(PackageUpdates.Exact(app, "vendor.app", 1, true));
        Assert.False(PackageUpdates.Exact(app, app.Id, 0, true));
        Assert.False(PackageUpdates.Exact(app, app.Id, 2, true));
        Assert.False(PackageUpdates.Exact(app, app.Id, 1, false));
        Assert.False(PackageUpdates.Exact(app with { InstalledId = "" }, app.Id, 1, true));
        Assert.False(PackageUpdates.Exact(app with { CatalogId = "" }, app.Id, 1, true));
        Assert.False(PackageUpdates.Exact(app with { InstalledVersion = app.Version }, app.Id, 1, true));
        Assert.False(PackageUpdates.Exact(app with { Version = "Unknown" }, app.Id, 1, true));
    }

    [Fact]
    public void CaseVariantsAndDuplicatesAreNotSilentlyMerged()
    {
        var a = App();
        Assert.Equal(a, PackageUpdates.Unique(new[] { App("Other.App"), a }, x => x.Id, a.Id));
        Assert.Null(PackageUpdates.Unique(new[] { a, App("vendor.app") }, x => x.Id, a.Id));
        Assert.Null(PackageUpdates.Unique(new[] { a, a }, x => x.Id, a.Id));
        Assert.Null(PackageUpdates.Unique(new[] { a }, x => x.Id, "vendor.app"));
    }

    [Fact]
    public void AcceptedTermsCannotCarryOverToChangedTerms()
    {
        Assert.True(PackageUpdates.SameAgreements(["A", "B"], ["A", "B"]));
        Assert.False(PackageUpdates.SameAgreements(["A"], ["B"]));
        Assert.False(PackageUpdates.SameAgreements(["A"], ["A", "B"]));
        Assert.False(PackageUpdates.SameAgreements([], []));
        Assert.False(PackageUpdates.SameAgreements([" "], [" "]));
    }

    [Fact]
    public async Task ProgramsStopAfterCurrentAndListEverySkippedRow()
    {
        int called = 0;
        var result = await UpdateFlow.ProgramsAsync([App(), App("B"), App("C")], () => called > 0,
            (_, _) => { called++; return Done(); }, _ => throw new Exception(), (_, _) => false, (_, _) => { });
        Assert.True(result.Cancelled);
        Assert.Equal(1, called);
        Assert.Equal(3, result.Lines.Length);
        Assert.True(result.Lines[0].Installed);
        Assert.All(result.Lines.Skip(1), x => Assert.False(x.Installed));
    }

    [Fact]
    public async Task RebootStopsProgramsWithoutCancellingTheItemThatSucceeded()
    {
        int called = 0;
        var result = await UpdateFlow.ProgramsAsync([App(), App("B")], () => false,
            (_, _) => { called++; return Done(true); }, _ => throw new Exception(), (_, _) => false, (_, _) => { });
        Assert.True(result.RestartRequired);
        Assert.True(result.Lines[0].Reboot);
        Assert.True(result.Lines[0].Installed);
        Assert.False(result.Cancelled);
        Assert.False(result.Lines[1].Installed);
        Assert.Equal(1, called);
    }

    [Theory]
    [InlineData(true, true, 2)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    public async Task RetryOnlyAfterExplicitConsentToActualTerms(bool accept, bool exists, int expected)
    {
        var calls = new List<string[]?>();
        var result = await UpdateFlow.ProgramsAsync([App()], () => false, (_, terms) =>
        {
            calls.Add(terms);
            return terms is null ? Task.FromResult(new PackageResult(false, false, "", NeedsAgreements: true)) : Done();
        }, _ => Task.FromResult<string[]>(exists ? ["original"] : []), (_, _) => accept, (_, _) => { });
        Assert.Equal(expected, calls.Count);
        Assert.Null(calls[0]);
        if (calls.Count == 2) Assert.Equal("original", Assert.Single(calls[1]!));
        Assert.Equal(expected == 2, Assert.Single(result.Lines).Installed);
    }

    [Fact]
    public async Task CancelWhileReadingTermsNeverRetries()
    {
        bool cancel = false;
        int count = 0;
        var result = await UpdateFlow.ProgramsAsync([App(), App("B")], () => cancel, (_, _) =>
        {
            count++;
            return Task.FromResult(new PackageResult(false, false, "", NeedsAgreements: true));
        }, _ => { cancel = true; return Task.FromResult<string[]>(["terms"]); }, (_, _) => true, (_, _) => { });
        Assert.Equal(1, count);
        Assert.True(result.Cancelled);
        Assert.All(result.Lines, row => Assert.False(row.Installed));
    }

    [Fact]
    public async Task UnknownInstallerFailureCannotDiscardEarlierReceiptsOrRunTail()
    {
        int calls = 0;
        var result = await UpdateFlow.ProgramsAsync([App(), App("B"), App("C")], () => false,
            (_, _) => ++calls == 1 ? Done() : throw new InvalidOperationException("private path"),
            _ => throw new Exception(), (_, _) => false, (_, _) => { });
        Assert.Equal(2, calls);
        Assert.True(result.Lines[0].Installed);
        Assert.False(result.Lines[1].Installed);
        Assert.DoesNotContain("private path", result.Lines[1].Detail);
        Assert.False(result.Lines[2].Installed);
    }

    [Theory]
    [InlineData("Display", "HW", "Title", 1, true)]
    [InlineData("Firmware", "HW", "Title", 1, false)]
    [InlineData(" FIRMWARE ", "HW", "Title", 1, false)]
    [InlineData("", "HW", "Title", 1, false)]
    [InlineData("Display", "", "Title", 1, false)]
    [InlineData("Display", "HW", "", 1, false)]
    [InlineData("Display", "HW", "Title", 0, false)]
    public void DriverOffersRequireDeviceIdentityAndExcludeFirmware(
        string kind, string hardware, string title, int revision, bool expected) =>
        Assert.Equal(expected, DriverUpdates.Eligible(kind, hardware, title, Guid.NewGuid(), revision));

    [Theory]
    [InlineData(2, 2, 0, true, false)]
    [InlineData(2, 2, -1, false, false)]
    [InlineData(3, 2, 0, false, false)]
    [InlineData(2, 3, 0, false, false)]
    [InlineData(4, 4, -1, false, false)]
    [InlineData(5, 2, -1, false, true)]
    [InlineData(2, 5, 0, false, true)]
    public void OnlyConsistentWuaSuccessCountsAndRebootIsIndependent(
        int batch, int item, int hresult, bool installed, bool cancelled)
    {
        var row = DriverUpdates.Classify(Driver().Selection, "", batch, item, hresult, true);
        Assert.Equal(installed, row.Installed);
        Assert.Equal(cancelled, row.Cancelled);
        Assert.True(row.RestartRequired);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void OptionalBeatsAssignedAndUnassignedIsNotNecessarilyOptional(bool assigned, bool optional, bool expected)
    {
        var offer = DriverUpdates.MarkSelection(Driver(), assigned, optional);
        Assert.Equal(expected, offer.Recommended);
        Assert.Equal(optional, offer.Optional);
    }

    [Fact]
    public void CancelBeforeFirstDriverSkipsAll()
    {
        var keys = Keys();
        var result = DriverUpdates.RunQueue(keys, () => true, (_, _) => throw new Exception());
        Assert.Equal(keys, result.Outcomes.Select(x => x.Selection));
        Assert.True(result.Cancelled);
        Assert.All(result.Outcomes, x => Assert.False(x.Installed));
    }

    [Fact]
    public void DriverRebootStopsQueueAndPreservesCompletedResults()
    {
        var keys = Keys();
        int calls = 0;
        var result = DriverUpdates.RunQueue(keys, () => false,
            (k, i) => { calls++; return new(k, "Driver", true, "OK", RestartRequired: i == 1); });
        Assert.Equal(2, calls);
        Assert.Equal(keys, result.Outcomes.Select(x => x.Selection));
        Assert.True(result.RestartRequired);
        Assert.False(result.Cancelled);
        Assert.False(result.Outcomes[2].Installed);
        Assert.True(result.Outcomes[1].RestartRequired);
    }

    [Fact]
    public void DriverErrorOrMismatchedReceiptStopsQueueWithoutDroppingItems()
    {
        var keys = Keys();
        foreach (bool mismatch in new[] { true, false })
        {
            int calls = 0;
            var result = DriverUpdates.RunQueue(keys, () => false, (k, i) =>
            {
                calls++;
                if (i == 0) return new(k, "", true, "OK");
                if (!mismatch) throw new InvalidOperationException();
                return new(keys[0], "", true, "OK");
            });
            Assert.Equal(2, calls);
            Assert.Equal(keys, result.Outcomes.Select(x => x.Selection));
            Assert.True(result.Outcomes[0].Installed);
            Assert.All(result.Outcomes.Skip(1), x => Assert.False(x.Installed));
        }
    }

    [Fact]
    public void BrokerMustReturnExactlyOneReceiptPerSelectedRevision()
    {
        var a = Driver();
        var b = Driver();
        var good = new DriverOutcome(a.Selection, "A", true, "OK");
        var other = new DriverOutcome(b.Selection, "B", false, "Skip");
        string Payload(params DriverOutcome[] items) => JsonSerializer.Serialize(new DriverReceipt(items, false, false));
        foreach (var json in new[] { "bad", "{}", Payload(good), Payload(good, good),
            Payload(good, other with { Selection = b.Selection with { Revision = 8 } }) })
        {
            var invalid = UpdateFlow.Drivers([a, b], new BrokerResult(true, false, json, null, 1));
            Assert.Equal(2, invalid.Lines.Length);
            Assert.All(invalid.Lines, row => Assert.False(row.Installed));
        }
        var valid = UpdateFlow.Drivers([a, b], new BrokerResult(true, false, Payload(other, good), null, 1));
        Assert.True(valid.Lines[0].Installed);
        Assert.False(valid.Lines[1].Installed);
    }

    [Fact]
    public void NoElevationNoDriverSuccess()
    {
        var result = UpdateFlow.Drivers([Driver(), Driver()], BrokerResult.UserCancelled);
        Assert.True(result.Cancelled);
        Assert.Equal(2, result.Lines.Length);
        Assert.All(result.Lines, row => Assert.False(row.Installed));
    }

    [Fact]
    public void ReceiptRendersInBothLanguagesWithoutInjectedRows()
    {
        var before = Loc.Language;
        try
        {
            var data = new UpdateReport([new("A\r\nB", true, "OK\n", true)], true, false);
            Loc.SetLanguage(UiLanguage.English);
            Assert.Contains("Installed: 1 of 1.", data.Summary);
            Assert.DoesNotContain("\n", data.Lines[0].ToString());
            Loc.SetLanguage(UiLanguage.Russian);
            Assert.Contains("Установлено: 1 из 1.", data.Summary);
        }
        finally { Loc.SetLanguage(before); }
    }

    [Fact]
    public async Task ProgramsAsyncReportsContinuousOverallProgressAcrossPackages()
    {
        var percentages = new List<int>();
        var result = await UpdateFlow.ProgramsAsync([App("One"), App("Two")], () => false,
            (offer, _, onProgress) =>
            {
                onProgress(new PackageProgress("downloading", 50, "10 MB / 20 MB"));
                onProgress(new PackageProgress("installing", 90, ""));
                return Done();
            },
            _ => Task.FromResult(Array.Empty<string>()),
            (_, _) => false,
            (percent, _, _, _) => percentages.Add(percent));
        Assert.Equal(2, result.Lines.Length);
        Assert.All(result.Lines, x => Assert.True(x.Installed));
        Assert.Equal([0, 25, 45, 50, 50, 75, 95, 100], percentages);
    }
}
