using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using Wc.Core.Applications;
using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Clean;
using Wc.Core.Journal;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;
using Wc.Core.Systems;
using Xunit;
using Schedule = Wc.Core.Systems.ScheduledMaintenanceService;

namespace Wc.Tests;

[Collection("StaticAgentState")]
public sealed class Audit19RegressionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "optibox-19-" + Guid.NewGuid().ToString("N"));
    public Audit19RegressionTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);
    private string FileAt(string name) => Path.Combine(root, name);

    private (string Old, string New, KnownFolderData Before, KnownFolderData After) Plan()
    {
        var old = Directory.CreateDirectory(FileAt("old")).FullName;
        var dest = Directory.CreateDirectory(FileAt("new")).FullName;
        var x = Path.Combine(old, "file.txt");
        var y = Path.Combine(dest, "file.txt");
        File.WriteAllText(x, "original");
        List<KnownFolderMovedEntry> moves = [];
        Assert.Equal(0, FolderRelocationService.PlanMoves(old, dest, moves));
        return (x, y, new("documents", old), new("documents", dest, moves.ToArray()) { MoveRequested = true });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void K01_ReconcilesBothLocationsBeforeRedirecting(bool oldExists, bool newExists)
    {
        var (x, y, before, after) = Plan();
        if (newExists) File.Copy(x, y);
        if (!oldExists) File.Delete(x);
        var live = after.Path;
        var step = new KnownFolderRevertStep(before, after, _ => live, (_, p) => { live = p; return 0; });
        if (oldExists == newExists)
        {
            Assert.Equal(RevertOutcome.Conflict, step.Revert());
            Assert.Equal(after.Path, live);
            if (oldExists) File.Delete(x);
            else File.WriteAllText(y, "original");
        }
        Assert.Equal(RevertOutcome.Restored, step.Revert());
        Assert.Equal(before.Path, live);
        Assert.Equal("original", File.ReadAllText(x));
        Assert.False(File.Exists(y));
        Assert.Equal(RevertOutcome.AlreadyRestored, step.Revert());
    }

    [Fact]
    public void K01_LegacyUnknownAndChangedFileStayRetryable()
    {
        var (x, y, before, after) = Plan();
        File.Move(x, y);
        File.WriteAllText(y, "modified");
        var changed = new KnownFolderRevertStep(before, after, _ => after.Path, (_, _) => throw new InvalidOperationException());
        Assert.Equal(RevertOutcome.Conflict, changed.Revert());
        var legacy = new KnownFolderRevertStep(before, new("documents", after.Path), _ => after.Path,
            (_, _) => throw new InvalidOperationException());
        Assert.Equal(RevertOutcome.Conflict, legacy.Revert());
        Assert.Equal("modified", File.ReadAllText(y));
    }

    [Fact]
    public void K01_SignedPendingPlanSurvivesInterruptedCompletion()
    {
        var (x, y, before, after) = Plan();
        var j = new RevertJournal(FileAt("journal"), JournalMac.ForKeyProduction(new byte[32]), FileAt("index"));
        var id = j.StartSession();
        j.ActiveCatalogEntry = "test";
        j.RecordPending("knownfolder", "test", JsonSerializer.Serialize(before), "move", JsonSerializer.Serialize(after));
        File.Move(x, y);
        Assert.True(j.TryLoadSession(id, out var entries));
        var e = Assert.Single(entries);
        Assert.Equal("Pending", e.Status);
        Assert.Equal("test", e.CatalogEntryId);
        var read = JsonSerializer.Deserialize<KnownFolderData>(e.AfterJson!)!;
        var live = after.Path;
        var step = new KnownFolderRevertStep(before, read, _ => live, (_, p) => { live = p; return 0; });
        Assert.Equal(RevertOutcome.Restored, step.Revert());
        Assert.Equal("original", File.ReadAllText(x));
    }

    [Fact]
    public void B01_ManifestBudgetStopsBeforeMovingAnything()
    {
        var (x, y, before, after) = Plan();
        Assert.Throws<InvalidOperationException>(() => FolderRelocationService.PlanMoves(before.Path, after.Path, [], 1));
        Assert.True(File.Exists(x));
        Assert.False(File.Exists(y));
        Assert.True(FolderRelocationService.MaxPlanBytes < RevertJournal.MaxSessionBytes);
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr cb, IntPtr arg, IntPtr err);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close(IntPtr db);

    private static int Exec(IntPtr db, string sql) => sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

    [Fact]
    public void B02_WalSnapshotIncludesCommittedRowsAndKeepsOldBackup()
    {
        var path = FileAt("База.sqlite");
        var old = path + ".optibox-vacuum.bak";
        File.WriteAllText(old, "prior");
        var writer = FileAt("writer.db");
        Assert.Equal(0, sqlite3_open(writer, out var db));
        try
        {
            Assert.Equal(0, Exec(db, "PRAGMA journal_mode=WAL; CREATE TABLE demo(n INTEGER PRIMARY KEY); INSERT INTO demo VALUES(42);"));
            // Keep the exclusive-access refusal. Simulate a closed DB with an uncheckpointed
            // WAL using a quiescent fixture, without touching the writer's own files.
            Assert.False(BrowserDatabaseVacuumService.VacuumFile(writer, "OptiBoxFakeBrowser").Ok);
            foreach (var suffix in new[] { "", "-wal" })
            {
                using var input = new FileStream(writer + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var output = File.Create(path + suffix);
                input.CopyTo(output);
            }
            var result = BrowserDatabaseVacuumService.VacuumCore(path, "OptiBoxFakeBrowser", () => throw new IOException("simulated"));
            Assert.False(result.Ok);
            Assert.Contains("simulated", result.Detail);
            var copy = Assert.Single(Directory.GetFiles(root, "*.optibox-vacuum.bak"), p => p != old);
            Assert.Contains(copy, result.Detail);
            Assert.Equal(0, sqlite3_open(copy, out var clone));
            try { Assert.Equal(19, Exec(clone, "INSERT INTO demo VALUES(42)")); }
            finally { sqlite3_close(clone); }
        }
        finally { sqlite3_close(db); }
        var success = BrowserDatabaseVacuumService.VacuumFile(path, "OptiBoxFakeBrowser");
        Assert.True(success.Ok, success.Detail);
        Assert.Equal("prior", File.ReadAllText(old));
        Assert.Equal(2, Directory.GetFiles(root, "*.optibox-vacuum.bak").Length);
    }

    [Fact]
    public void B02_CorruptDbDoesNotReplaceOldBackup()
    {
        var p = FileAt("broken.db");
        File.WriteAllText(p, "SQLite format 3\0" + new string('x', 4096));
        File.WriteAllText(p + ".optibox-vacuum.bak", "old");
        Assert.False(BrowserDatabaseVacuumService.VacuumFile(p, "OptiBoxFakeBrowser").Ok);
        Assert.Equal("old", File.ReadAllText(p + ".optibox-vacuum.bak"));
    }

    [Fact]
    public void B03_DiffIsSetBasedAndIncludesFlags()
    {
        var a = new AppSettings { Exclusions = ["C:\\A", "C:\\B"], RememberedCleanRules = ["a"], ExcludedPackageUpdates = ["a"] };
        var b = a.Normalized();
        b.Exclusions = ["C:\\b", "C:\\a"];
        Assert.Empty(ConfigProfileService.Diff(a, b));
        b.Exclusions = ["C:\\A", "C:\\C"];
        b.RememberedCleanRules = ["b"];
        b.ExcludedPackageUpdates = ["b"];
        b.IncludeFullPathsInAudit = true;
        b.NotifyUpdates = b.NotifyLowDisk = false;
        b.Widget.HideFullscreen = false;
        b.Widget.X = b.Widget.Y = 100;
        var changes = ConfigProfileService.Diff(a, b);
        Assert.Equal(12, changes.Length);
        Assert.Contains(changes, row => row.Contains("C:\\B"));
        Assert.Contains(changes, row => row.Contains("C:\\C"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"schema\":1,\"app\":\"OptiBox\"}")]
    [InlineData("{\"schema\":1,\"app\":\"OptiBox\",\"settings\":null}")]
    [InlineData("{\"schema\":1,\"app\":\"OptiBox\",\"settings\":{}}")]
    [InlineData("{\"schema\":1,\"app\":\"OptiBox\",\"settings\":{\"widget\":null}}")]
    [InlineData("{\"schema\":1,\"app\":\"OptiBox\",\"settings\":{\"unknown\":false}}")]
    public void B04_RejectsIncompleteOrUnknownProfiles(string value) =>
        Assert.Throws<JsonException>(() => ConfigProfileService.ParseProfile(value, new(), []));

    [Fact]
    public void B04_ExportRefusesOversizeBeforeReplacingFile()
    {
        var path = FileAt("profile.json");
        File.WriteAllText(path, "prior");
        var settings = new AppSettings { Exclusions = Enumerable.Range(1, 200).Select(i => "C:\\" + new string('Я', 120) + i).ToArray() };
        Assert.False(ConfigProfileService.Export(settings, path, []).Ok);
        Assert.Equal("prior", File.ReadAllText(path));
    }

    [Fact]
    public void B05_ScheduleAndSaveErrorsAreDistinct()
    {
        var saved = false;
        var refused = ConfigProfileService.ApplyPreferences(new(), _ => (false, "failed"), _ => saved = true);
        Assert.False(saved);
        Assert.False(refused.Ok);
        Assert.False(refused.ScheduleApplied);
        var partial = ConfigProfileService.ApplyPreferences(new(), _ => (true, ""), _ => throw new IOException("disk"));
        Assert.True(partial.ScheduleApplied);
        Assert.False(partial.Ok);
        Assert.Contains("disk", partial.Detail);
    }

    [Fact]
    public void B06_UninstallMustConfirmAbsence()
    {
        var attempts = 0;
        Assert.False(Schedule.RemoveConfirmed(() => Schedule.TaskPresence.Unknown, () => attempts++).Ok);
        Assert.True(Schedule.RemoveConfirmed(() => Schedule.TaskPresence.Missing, () => attempts++).Ok);
        Assert.Equal(0, attempts);
        Assert.False(Schedule.RemoveConfirmed(() => attempts == 0 ? Schedule.TaskPresence.Present : Schedule.TaskPresence.Unknown, () => attempts++).Ok);
        Assert.Equal(1, attempts);
        Assert.True(Schedule.RemoveConfirmed(() => attempts == 1 ? Schedule.TaskPresence.Present : Schedule.TaskPresence.Missing, () => attempts++).Ok);
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void B07_ScheduleRequiresCliAndStartsTimer(bool cli, bool schedule)
    {
        var settings = new AppSettings { ScheduledMaintenanceEnabled = schedule, FeatureFlags = new() { EnableCli = cli } };
        Assert.Equal(cli && schedule, settings.Normalized().ScheduledMaintenanceEnabled);
        Assert.Equal(schedule, Schedule.NeedsTimer(false, schedule));
        Assert.True(Schedule.NeedsTimer(true, schedule));
        var configureCalls = 0;
        var result = ConfigProfileService.ApplyPreferences(settings, _ => { configureCalls++; return (true, ""); }, _ => { });
        Assert.Equal(cli || !schedule, result.Ok);
        Assert.Equal(result.Ok ? 1 : 0, configureCalls);
    }

    [Fact]
    public void B08_ManualRunDoesNotReplaceMaintenanceOrMislabelPermanentDeletion()
    {
        var previous = Schedule.StatePathOverride;
        try
        {
            Schedule.StatePathOverride = FileAt("run.json");
            var maintenance = LastMaintenanceRun.Create("maintenance", "safe", false, "ok", 0, 0, false);
            Schedule.RecordRun(maintenance);
            var manual = LastMaintenanceRun.Create("clean", "safe", true, "partial", 2, 8192, true);
            Schedule.RecordRun(manual);
            Assert.Equal(maintenance, Schedule.ReadLastRun());
            Assert.Equal(0, manual.Recycled);
            Assert.Equal(0, manual.RecycledBytes);
            Assert.Equal(2, manual.Permanent);
            Assert.Equal(8192, manual.FreedBytes);
            Assert.True(manual.Truncated);
            Assert.Equal("partial", manual.Status);
            Assert.Null(new LastMaintenanceRun(DateTime.UtcNow, "safe", 1, 100).Source);
        }
        finally { Schedule.StatePathOverride = previous; }
    }

    [Fact]
    public void B09_DiscardOnlyOwnDraft()
    {
        var store = new InstallSnapshotStore(root);
        var id = Guid.NewGuid().ToString("N");
        store.SaveDraftBefore(id, new("before", DateTime.UtcNow, [], [], [], [], [], [], 0, false));
        File.WriteAllText(FileAt("other.draft.json"), "keep");
        Assert.True(File.Exists(FileAt(id + ".draft.json")));
        store.DiscardDraft(id);
        Assert.False(File.Exists(FileAt(id + ".draft.json")));
        Assert.True(File.Exists(FileAt("other.draft.json")));
    }

    [Fact]
    public void B10_WingetExportHasAllRequiredSourceFields()
    {
        using var doc = JsonDocument.Parse(WingetBundleService.BuildExportJson(["Git.Git"]));
        Assert.Equal("https://aka.ms/winget-packages.schema.2.0.json", doc.RootElement.GetProperty("$schema").GetString());
        var details = doc.RootElement.GetProperty("Sources")[0].GetProperty("SourceDetails");
        foreach (var key in new[] { "Name", "Argument", "Type", "Identifier" })
            Assert.False(string.IsNullOrWhiteSpace(details.GetProperty(key).GetString()));
    }

    [Fact]
    public void B11_CloudSampleDistinguishesMissingAndDepthLimit()
    {
        Assert.Equal(CloudFootprintAnalyzer.CloudSample.Incomplete, CloudFootprintAnalyzer.SampleCloudAttributes(FileAt("missing"), 10));
        Assert.Equal(CloudFootprintAnalyzer.CloudSample.NoneFound, CloudFootprintAnalyzer.SampleCloudAttributes(root, 10));
        Directory.CreateDirectory(FileAt("a/b/c"));
        Assert.Equal(CloudFootprintAnalyzer.CloudSample.Incomplete, CloudFootprintAnalyzer.SampleCloudAttributes(root, 10));
        Assert.Equal(CloudFootprintAnalyzer.CloudSample.Incomplete, CloudFootprintAnalyzer.SampleCloudAttributes(root, 1));
    }

    [Fact]
    public void B12_LocaleOnlyOmitsShellAndCommands()
    {
        var xml = XDocument.Parse(UnattendGenerator.BuildXml(new UnattendOptions { LocaleOnly = true }));
        var component = Assert.Single(xml.Descendants(), e => e.Name.LocalName == "component");
        Assert.Equal("Microsoft-Windows-International-Core", (string?)component.Attribute("name"));
        Assert.DoesNotContain(xml.Descendants(), e => e.Name.LocalName is "OOBE" or "RunSynchronousCommand");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void N01_BothCliPreviewsExposeScanCompleteness(bool truncated)
    {
        var scan = new CleanScan { Items = [], RejectedPaths = [], MissingPaths = [], Truncated = truncated };
        var dto = new Wc.Core.Elevation.BrokerJobs.CleanAnalyzeResultDto(0, 0, truncated, [], []);
        foreach (var preview in new[]
        {
            Wc.App.Cli.CliRunner.CleanPreview(scan, [], "clean", "safe", true, 0),
            Wc.App.Cli.CliRunner.ElevatedPreview(dto, "maintenance", "safe"),
        })
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(preview));
            Assert.Equal(truncated, json.RootElement.GetProperty("truncated").GetBoolean());
        }
    }

    [Fact]
    public void N02_DiskSummaryReportsLimitAndUnavailableRoot()
    {
        Assert.Equal(1, DiskInsightService.Scan(FileAt("missing")).Unreadable);
        File.WriteAllText(FileAt("1"), "1");
        File.WriteAllText(FileAt("2"), "2");
        Assert.True(DiskInsightService.ScanCore(root, 0, default, 1).Truncated);
        Assert.False(DiskInsightService.Scan(root).Truncated);
        Assert.Throws<OperationCanceledException>(() => DiskInsightService.Scan(root, ct: new CancellationToken(true)));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"Slow\":[{\"Name\":5}]}")]
    [InlineData("{\"Boot\":{}}")]
    public void N03_BadBootProbeReturnsDiagnostic(string value) =>
        Assert.NotNull(BootPerformanceService.ParseJson(value).Error);

    [Fact]
    public void N04_UpdateSearchDistinguishesEmptyPartialAndFailure()
    {
        Assert.False(new UpdateSearchResult([], 0, null).Incomplete);
        Assert.True(new UpdateSearchResult([], null, "COM").Incomplete);
        Assert.True(new UpdateSearchResult([], 101, null).Incomplete);
    }

    [Fact]
    public void N05_NewResetAndRemovedAdaptersDoNotSkewRate()
    {
        var s = new NetworkRateSampler();
        Assert.Equal(0, s.Update(new() { ["A"] = (100, 10) }, 1000));
        Assert.Equal(20, s.Update(new() { ["A"] = (110, 20), ["B"] = (900000, 80000) }, 2000));
        Assert.Equal(10, s.Update(new() { ["B"] = (900010, 5) }, 3000));
        Assert.Equal(0, s.Update(new() { ["A"] = (10000, 10000) }, 4000));
    }

    [Fact]
    public void N06_PartialProfilePreservesLocalSettingsAndOmittedWidgetFields()
    {
        var current = new AppSettings { LastCacheAlertUtc = DateTime.UtcNow, CacheAlertThresholdMb = 4096, Widget = new() { Mode = "expanded" } };
        var doc = ConfigProfileService.ParseProfile("""{"schema":1,"app":"OptiBox","settings":{"widget":{"opacity":80}}}""", current, []);
        var next = ConfigProfileService.Merge(doc, current);
        Assert.Equal(current.LastCacheAlertUtc, next.LastCacheAlertUtc);
        Assert.Equal(4096, next.CacheAlertThresholdMb);
        Assert.Equal("expanded", next.Widget.Mode);
        Assert.Equal(80, next.Widget.Opacity);
    }
}
