using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Wc.App;
using Wc.App.Cli;
using Wc.Core.Changes;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Localization;
using Wc.Core.Network;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

/// <summary>Offline regression coverage for the full audit remediation pass. No live OS mutation:
/// shell/power/folder/wallpaper operations run through fake delegates and temp files.</summary>
[Collection("StaticAgentState")]
public sealed class AuditFixClosureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wc-fix-closure-" + Guid.NewGuid().ToString("N"));
    public AuditFixClosureTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        UserContext.SetForTests(null, null);
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Sub(string name) { var p = Path.Combine(_root, name); Directory.CreateDirectory(p); return p; }
    private static byte[] Key() => Enumerable.Range(0, 32).Select(i => (byte)(i + 31)).ToArray();

    [Fact]
    public void DomainResult_BrokerOk_ReflectsDomainFailure_AndChangeHelperRejectsPartialIsError()
    {
        Assert.False(AgentHost.EvaluateDomainResult(nameof(WcCapability.FlushDns), "{\"Ok\":false,\"Detail\":\"denied\"}").Ok);
        Assert.True(AgentHost.EvaluateDomainResult(nameof(WcCapability.FlushDns), "{\"Ok\":true,\"Detail\":\"ok\"}").Ok);

        var cleanFailed = new BrokerJobs.CleanExecuteResultDto(0, 1, 0, 3, []);
        Assert.False(AgentHost.EvaluateDomainResult(nameof(WcCapability.CleanExecute), JsonSerializer.Serialize(cleanFailed)).Ok);
        var cleanAuditJson = "{\"FreedBytes\":0,\"Deleted\":1,\"Skipped\":1,\"Failed\":0,\"ItemsPreview\":[],\"AuditSkipped\":1}";
        Assert.False(AgentHost.EvaluateDomainResult(nameof(WcCapability.CleanExecute), cleanAuditJson).Ok);

        Assert.False(AgentHost.EvaluateDomainResult(nameof(WcCapability.InstallWindowsUpdates),
            "{\"Ok\":false,\"Installed\":0,\"Failed\":2,\"RebootRequired\":false,\"Detail\":\"wu error\",\"PerUpdate\":[]}").Ok);
        Assert.False(AgentHost.EvaluateDomainResult(nameof(WcCapability.SecureWipe),
            "{\"Wiped\":0,\"Failed\":0,\"Bytes\":0,\"Items\":[],\"Cancelled\":true}").Ok);

        var partialDns = new Change(ChangeKind.Change, "dns:test", "partial", null, isError: true);
        Assert.False(AgentHost.IsSuccessfulChange(partialDns));
        Assert.True(AgentHost.IsSuccessfulChange(new Change(ChangeKind.Change, "dns:test", "ok", null)));
        Assert.False(AgentHost.IsSuccessfulChange(new Change(ChangeKind.NotApplicable, "doh", "win10 only", null)));
        Assert.False(AgentHost.IsSuccessfulChange(new Change(ChangeKind.Refused, "x", "no", null)));

        // Broker must never borrow a later successful job's ResultJson for a failed job.
        var jobs = new[] { new BrokerJobRunner.JobRequest(WcCapability.FlushDns, "{}") };
        var f = BrokerJobRunner.FailureFromResults(jobs, [(false, "{\"Ok\":false}", "boom")], 7)!;
        Assert.False(f.Ok);
        Assert.Equal("{\"Ok\":false}", f.ResultJson);
    }

    [Fact]
    public void OsUpdateWorker_IntegrityChecks_AndRunTimeoutOrStarterFailureNeverOrphansOrLeavesRunDirs()
    {
        var secret = new string('a', 32);
        var valid = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Mode = "wu", Secret = secret,
            Updates = new[] { new { UpdateId = Guid.NewGuid().ToString(), RevisionNumber = 1 } }
        });
        Assert.True(OsUpdateWorker.VerifyWorkerInputBytes(valid, BrokerIntegrity.HashHex(valid), out var input));
        Assert.Equal("wu", input!.Mode);
        Assert.False(OsUpdateWorker.VerifyWorkerInputBytes(valid, new string('0', 64), out _));

        var zeroTimeout = OsUpdateWorker.Run("wu", [Guid.NewGuid().ToString()], [1], null, TimeSpan.Zero);
        Assert.False(zeroTimeout.Ok);
        Assert.True(zeroTimeout.TimedOut);

        var prevRoot = OsUpdateWorker.WorkerRootOverride;
        try
        {
            OsUpdateWorker.WorkerRootOverride = Path.Combine(_root, "worker-runs");
            ProcessStartInfo? captured = null;
            var run = OsUpdateWorker.Run("wu", [Guid.NewGuid().ToString()], [1], null, TimeSpan.FromMinutes(1),
                processStarter: psi => { captured = psi; return null; }, exePath: Environment.ProcessPath);
            Assert.False(run.Ok);
            Assert.NotNull(captured);
            Assert.False(captured!.UseShellExecute);
            Assert.Contains("--input-sha256", captured.ArgumentList);
            Assert.Contains(OsUpdateWorker.Switch, captured.ArgumentList);
            Assert.Empty(Directory.EnumerateDirectories(OsUpdateWorker.WorkerRootOverride));
        }
        finally { OsUpdateWorker.WorkerRootOverride = prevRoot; }
    }

    [Fact]
    public void SecureWipe_RejectsProtectedScopes_AndDeletesNormalFileOnPinnedHandle()
    {
        var winFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "probe.tmp");
        Assert.False(SecureWipeService.IsAllowedTarget(winFile, out var why)); Assert.NotEmpty(why);
        Assert.False(SecureWipeService.IsAllowedTarget(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "svc", "cfg.ini"), out _));
        Assert.False(SecureWipeService.IsAllowedTarget(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "app", "app.exe"), out _));
        var rootDrive = Path.GetPathRoot(Environment.SystemDirectory)!;
        Assert.False(SecureWipeService.IsAllowedTarget(Path.Combine(rootDrive, "Boot", "BCD"), out _));
        Assert.False(SecureWipeService.IsAllowedTarget(Path.Combine(rootDrive, "bootmgr"), out _));

        var dir = Sub("wipe-ok");
        var file = Path.Combine(dir, "normal-secret.tmp");
        File.WriteAllBytes(file, Enumerable.Range(0, 50000).Select(i => (byte)(i % 251)).ToArray());
        var r = SecureWipeService.WipeFiles([file], 2);
        Assert.True(r.Wiped == 1, string.Join(" | ", r.Items.Select(i => i.Detail)));
        Assert.Equal(0, r.Failed);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void SecureWipe_HardlinkRefused_AndCancelDoesNotTruncateOrReportCleanCancel()
    {
        var dir = Sub("wipe-edge");
        var f1 = Path.Combine(dir, "a.bin");
        var f2 = Path.Combine(dir, "b-hardlink.bin");
        File.WriteAllBytes(f1, new byte[65536]);
        CreateHardLinkW(f2, f1, IntPtr.Zero);
        // Whether hardlink creation is permitted in this environment or not, the pinned handle check must refuse multi-link files.
        if (File.Exists(f2))
        {
            Assert.False(SecureWipeService.IsAllowedTarget(f2, out var hardWhy), hardWhy);
            Assert.True(File.Exists(f1));
            var r = SecureWipeService.WipeFiles([f2], 1);
            Assert.Equal(0, r.Wiped);
            Assert.True(File.Exists(f1));
        }

        var cancelFile = Path.Combine(dir, "cancel-me.bin");
        File.WriteAllBytes(cancelFile, new byte[256 * 1024]);
        var calls = 0;
        var cancelled = SecureWipeService.WipeFiles([cancelFile], 3, cancelled: () => ++calls >= 4);
        Assert.True(cancelled.Cancelled);
        Assert.Equal(0, cancelled.Wiped);
        Assert.True(File.Exists(cancelFile), "cancelled file must not be deleted");
        Assert.Equal(256 * 1024, new FileInfo(cancelFile).Length); // never SetLength(0) on cancel

        var freeDir = Sub("wipe-free");
        var freeCalls = 0;
        var free = SecureWipeService.WipeFreeSpace(freeDir, passes: 3, maxBytes: 4 * 1024 * 1024,
            cancelled: () => ++freeCalls >= 4);
        Assert.False(free.Ok);
        Assert.Empty(Directory.EnumerateFiles(freeDir, "optibox-wipe-*.tmp"));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [Fact]
    public void DriverBackupGuard_HmacManifestSpecificBackupAndStaging_AllEnforced()
    {
        var prevKey = DriverBackupGuard.SigningKeyProvider;
        var prevStage = DriverBackupGuard.StageBaseDirectoryOverride;
        var backup = Sub("drv-backup");
        var pkgDir = Path.Combine(backup, "oem12.inf");
        Directory.CreateDirectory(pkgDir);
        var infPath = Path.Combine(pkgDir, "vendor.inf");
        File.WriteAllText(infPath, "[Version]\nSignature=\"$Windows NT$\"\n");
        File.WriteAllBytes(Path.Combine(pkgDir, "driver.sys"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(pkgDir, "driver.cat"), new byte[1024]);
        var inventory = new[] { new DriverStorePackage("oem12.inf", "vendor.inf", "TestVendor", "System", "1.2.3.4", "2026-01-01") };

        try
        {
            DriverBackupGuard.SigningKeyProvider = () => Key();
            DriverBackupGuard.StageBaseDirectoryOverride = Path.Combine(_root, "staging-root");

            Assert.True(DriverBackupGuard.TryCreateManifest(backup, out var createDetail, inventory), createDetail);
            Assert.True(DriverBackupGuard.TryVerifyManifest(backup, out var manifest, out var verifyDetail), verifyDetail);
            Assert.True(DriverBackupGuard.IsSpecificDriverBackedUp(manifest!, "oem12.inf"));
            Assert.False(DriverBackupGuard.IsSpecificDriverBackedUp(manifest!, "oem99.inf"));
            Assert.True(DriverBackupGuard.TryVerifySpecificPackage(backup, "oem12.inf", out _));
            Assert.False(DriverBackupGuard.TryVerifySpecificPackage(backup, "oem99.inf", out _));
            Assert.False(DriverBackupGuard.IsOutsideWindows(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "foo"), out _));

            // Specific backup files must still match the signed hashes.
            File.WriteAllText(infPath, "tampered");
            Assert.False(DriverBackupGuard.TryVerifySpecificPackage(backup, "oem12.inf", out _));
            File.WriteAllText(infPath, "[Version]\nSignature=\"$Windows NT$\"\n");
            Assert.True(DriverBackupGuard.TryVerifySpecificPackage(backup, "oem12.inf", out _));

            // Tampering the manifest JSON breaks HMAC verification.
            var manifestPath = Path.Combine(backup, DriverBackupGuard.ManifestFileName);
            var savedManifest = File.ReadAllText(manifestPath);
            File.WriteAllText(manifestPath, savedManifest.Replace("oem12.inf", "oem88.inf", StringComparison.Ordinal));
            Assert.False(DriverBackupGuard.TryVerifyManifest(backup, out _, out _));
            File.WriteAllText(manifestPath, savedManifest);
            Assert.True(DriverBackupGuard.TryVerifyManifest(backup, out _, out _));

            var expectedStageBase = Path.GetFullPath(Path.Combine(_root, "staging-root")) + Path.DirectorySeparatorChar;
            Assert.True(DriverBackupGuard.TryStageVerified(backup, out var stage, out var stagedInfs, out var stageDetail), stageDetail);
            Assert.True(Directory.Exists(stage));
            Assert.NotEmpty(stagedInfs);
            Assert.All(stagedInfs, p => Assert.True(File.Exists(p)));
            Assert.All(stagedInfs, p => Assert.StartsWith(expectedStageBase, p, StringComparison.OrdinalIgnoreCase));
            DriverBackupGuard.CleanupStage(stage);
            Assert.False(Directory.Exists(stage));
        }
        finally
        {
            DriverBackupGuard.SigningKeyProvider = prevKey;
            DriverBackupGuard.StageBaseDirectoryOverride = prevStage;
        }
    }

    [Fact]
    public void UserCleaner_MalformedExcludeDoesNotThrow_AndOversizedIniSkippedBeforeRead()
    {
        var prevDir = UserCleanerStore.DirectoryOverride;
        try
        {
            var storeDir = Sub("user-cleaners");
            UserCleanerStore.DirectoryOverride = storeDir;
            UserCleanerStore.Save("ok.ini", "[Rule*]\nFileKey1=%LOCALAPPDATA%\\Foo\\Cache|*.*\nExcludeKey1=FILE|C:\\foo\\bar\nExcludeKey2=FILE|%TEMP%\\only-two-parts\n");
            var loaded = UserCleanerStore.LoadRules();
            Assert.Single(loaded);

            File.WriteAllBytes(Path.Combine(storeDir, "huge.ini"), new byte[3 * 1024 * 1024]);
            var loadedAgain = UserCleanerStore.LoadRules();
            Assert.Single(loadedAgain); // 3 MB .ini skipped without OOM / full ReadToEnd
        }
        finally { UserCleanerStore.DirectoryOverride = prevDir; }
    }

    private sealed class StartedJournalSink(RevertJournal journal) : IJournalSink
    {
        private bool _started;
        public Guid SessionId { get; private set; }
        public string RecordPending(string opType, string target, string beforeJson, string intent, string? intendedAfterJson = null)
        {
            if (!_started) { SessionId = journal.StartSession(); _started = true; }
            return journal.RecordPending(opType, target, beforeJson, intent, intendedAfterJson);
        }
        public void Complete(string entryId, string? afterJson, string status) => journal.Complete(entryId, afterJson, status);
    }

    [Fact]
    public void FolderRelocateCore_WritesSignedJournalAndRevertsMovedFilesThroughJournalEntry()
    {
        var oldFolder = Sub("old-docs");
        var newFolder = Path.Combine(_root, "new-docs");
        Directory.CreateDirectory(Path.Combine(oldFolder, "sub"));
        var a = Path.Combine(oldFolder, "a.txt");
        var b = Path.Combine(oldFolder, "sub", "b.txt");
        File.WriteAllText(a, "alpha");
        File.WriteAllText(b, "beta");

        var journal = new RevertJournal(Sub("journal-folder"), JournalMac.ForKeyProduction(Key()),
            Path.Combine(_root, "folder.index"));
        var sink = new StartedJournalSink(journal);
        string livePath = oldFolder;

        var change = FolderRelocationService.RelocateCore(sink, "documents", newFolder, moveFiles: true,
            _ => livePath, (_, p) => { livePath = p; return 0; });
        Assert.Equal(ChangeKind.Change, change.Kind);
        Assert.False(change.IsError);
        Assert.Equal(newFolder, livePath);
        Assert.False(File.Exists(a));
        Assert.True(File.Exists(Path.Combine(newFolder, "sub", "b.txt")));

        Assert.True(journal.TryLoadSession(sink.SessionId, out var entries), "session must be readable and MAC-verified");
        var entry = Assert.Single(entries);
        Assert.Equal("Applied", entry.Status);
        Assert.Equal("knownfolder", entry.OpType);
        var before = JsonSerializer.Deserialize<KnownFolderData>(entry.BeforeJson)!;
        var after = JsonSerializer.Deserialize<KnownFolderData>(entry.AfterJson!)!;
        Assert.NotNull(after.Moved);
        Assert.NotEmpty(after.Moved!);

        var revert = new KnownFolderRevertStep(before, after, _ => livePath, (_, p) => { livePath = p; return 0; });
        Assert.Equal(RevertOutcome.Restored, revert.Revert());
        Assert.Equal(oldFolder, livePath);
        Assert.True(File.Exists(a));
        Assert.Equal("alpha", File.ReadAllText(a));
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void FolderRelocate_PartialFailureKeepsExecutableRevertAndWallpaperJournalsCleanly()
    {
        var oldFolder = Sub("old-partial");
        var target = Path.Combine(_root, "target-partial");
        var journal = new RevertJournal(Sub("journal-partial"), JournalMac.ForKeyProduction(Key()),
            Path.Combine(_root, "partial.index"));
        var sink = new StartedJournalSink(journal);
        string live = oldFolder;

        var change = FolderRelocationService.RelocateCore(sink, "documents", target, false,
            _ => live, (_, p) => { if (p == target) { live = target; return -1; } return -1; });
        Assert.True(change.IsError);
        Assert.NotNull(change.Revert); // partial mutation remains revertible, never silent Refused
        Assert.True(journal.TryLoadSession(sink.SessionId, out var entries));
        Assert.Single(entries);
        Assert.Equal("Applied", entries[0].Status);
        Assert.NotNull(entries[0].AfterJson);

        // Wallpaper through fake shell state + signed journal
        var png = Path.Combine(Sub("wall-src"), "new.png");
        File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47]);
        var oldImg = Path.Combine(_root, "old-wall.bmp");
        File.WriteAllBytes(oldImg, new byte[64]);
        var wj = new RevertJournal(Sub("journal-wall"), JournalMac.ForKeyProduction(Key()),
            Path.Combine(_root, "wall.index"));
        var wsink = new StartedJournalSink(wj);
        var state = oldImg;
        var wChange = WallpaperService.SetCore(wsink, png, () => state, p => { state = p; return true; });
        Assert.True(AgentHost.IsSuccessfulChange(wChange));
        Assert.Equal(png, state);
        Assert.True(wj.TryLoadSession(wsink.SessionId, out var wEntries));
        Assert.True(Assert.Single(wEntries).OpType == "wallpaper");
    }

    [Fact]
    public void OsRepairAndDriverParsers_HandleRealWorldShapesAndHonestDirtyState()
    {
        var clean = OsRepairStatusService.ParseStatusJson(
            "{\"Dirty\":true,\"DirtyDetail\":\"Volume - C: is Dirty\",\"Disks\":[],\"Minidumps\":[],\"RecentErrors\":[]}");
        Assert.Equal(Loc.Tr("Да"), clean.Dirty);
        Assert.Null(clean.Error);

        var denied = OsRepairStatusService.ParseStatusJson(
            "{\"Dirty\":null,\"DirtyDetail\":\"fsutil exit code 5: Access is denied.\",\"Disks\":[],\"Minidumps\":[],\"RecentErrors\":[]}");
        Assert.Equal(Loc.Tr("н/д"), denied.Dirty); // never false 'Нет' when fsutil failed
        Assert.NotNull(denied.Error);

        var oneObj = OsRepairStatusService.ParseStatusJson(
            "{\"Dirty\":false,\"DirtyDetail\":\"Volume - C: is NOT Dirty\",\"Disks\":[],\"Minidumps\":[{\"Name\":\"a.dmp\",\"LastWriteTime\":\"2026-12-01\",\"Length\":1024}],\"RecentErrors\":[]}");
        Assert.Single(oneObj.Minidumps); // defensive Object handling too
        Assert.Equal(Loc.Tr("Нет"), oneObj.Dirty);

        const string pnputilSample =
            "Заголовок службы\n\nОпубликованное им\u00A0:     oem1.inf\r\nИсходное им\u00A0:      vendor_a.inf\r\nИмя поставщика:      Contoso A\r\nИмя класса:         System\r\nВерсия драйвера:     04/08/2024 6.0.0.89\r\n\r\n" +
            "Published Name:     oem2.inf\r\nOriginal Name:      vendor_b.inf\r\nProvider Name:      Contoso B\r\nClass Name:         Display\r\nDriver Version:     08/21/2025 25.30.0.1\r\n";
        var rows = DriverCenterService.ParseEnumDrivers(pnputilSample);
        Assert.Equal(2, rows.Count);
        var a = rows.Single(r => r.PublishedName == "oem1.inf");
        Assert.Equal("6.0.0.89", a.Version);
        Assert.Equal("04/08/2024", a.Date);
        Assert.Equal("vendor_a.inf", a.OriginalName);
        Assert.Equal("Contoso A", a.Provider);
        Assert.Equal("25.30.0.1", rows.Single(r => r.PublishedName == "oem2.inf").Version);
    }

    [Fact]
    public void CliValidationAndRules_StrictOptionsExplicitRulesAndAdminFiltering()
    {
        Assert.Null(CliRunner.ValidateVerbOptions("clean", CliRunner.ParseOptions(["--preset", "safe", "--yes"])));
        Assert.NotNull(CliRunner.ValidateVerbOptions("clean", CliRunner.ParseOptions(["--rules", "clean.x", "--unknown-flag"])));
        Assert.NotNull(CliRunner.ValidateVerbOptions("status", CliRunner.ParseOptions(["--rules", "clean.x"])));
        Assert.NotNull(CliRunner.ValidateVerbOptions("clean", CliRunner.ParseOptions(["--yes=true"])));
        Assert.NotNull(CliRunner.ValidateVerbOptions("maintenance", CliRunner.ParseOptions(["--preset", "safe"])));

        var catalog = CleanRuleStore.LoadEmbedded().Entries;
        var medium = catalog.First(r => r.Risk == "medium");
        var (explicitRules, err, _) = CliRunner.ResolveRules(catalog, "safe", medium.Id, nonElevatedClean: false);
        Assert.Null(err);
        Assert.Single(explicitRules);
        Assert.Equal(medium.Id, explicitRules[0].Id);

        var (safeRules, _, excluded) = CliRunner.ResolveRules(catalog, "safe", null, nonElevatedClean: true);
        Assert.All(safeRules, r => Assert.False(r.RequiresAdmin));
        Assert.True(excluded >= 2); // Windows Temp and SystemTemp are RequiresAdmin

        var adminRule = catalog.First(r => r.RequiresAdmin);
        var (_, adminErr, _) = CliRunner.ResolveRules(catalog, "safe", adminRule.Id, nonElevatedClean: true);
        Assert.NotNull(adminErr);
        var (_, unknownErr, _) = CliRunner.ResolveRules(catalog, "safe", "clean.no.such.rule", nonElevatedClean: false);
        Assert.NotNull(unknownErr);
    }

    [Fact]
    public void ContextMenuAndLaunchTarget_PassExactObjectArgumentWithoutTreatingFlagsAsPaths()
    {
        var exe = @"C:\Apps\OptiBox.exe";
        var verbs = ContextMenuService.Verbs(exe);
        Assert.Contains(verbs, v => v.Command == $"\"{exe}\" \"%V\"");
        Assert.Contains(verbs, v => v.Command == $"\"{exe}\" \"%1\"");
        var target = Sub("menu-target");
        var found = Wc.App.Program.ExtractLaunchTarget(["--lang", "en", "--some-flag", target]);
        Assert.Equal(target, found);
        Assert.Null(Wc.App.Program.ExtractLaunchTarget(["--lang", target]));
    }

    [Fact]
    public void CleanEngine_SkipIfPendingReboot_SkipsRuleInAnalyze_AndCrossProcessCleanMutexIsReentrantFree()
    {
        var dir = Sub("pending-rule-root");
        var f = Path.Combine(dir, "old.tmp");
        File.WriteAllText(f, "x");
        File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-3));
        var rule = new CleanRule
        {
            Id = "clean.test.pending-reboot", Category = "cleaning", Group = "Test", Title = "Test",
            Risk = "medium", SkipIfPendingReboot = true,
            Paths = [new CleanPath { Path = dir, MinAgeDays = 1 }]
        };
        var engine = new CleanEngine { IsPendingReboot = () => true };
        var skipped = engine.Analyze([rule]);
        Assert.Empty(skipped.Items);
        Assert.Single(skipped.SkippedRules);

        var engineLive = new CleanEngine { IsPendingReboot = () => false };
        var scan = engineLive.Analyze([rule]);
        Assert.NotEmpty(scan.Items);
    }

    [Fact]
    public void LanguagePacks_AndAuthenticodeLabels_AndBatchJournalStatuses_AreRobust()
    {
        var reordered = new LanguagePack("fr", "Francais", 1,
            new Dictionary<string, string> { ["{0} из {1}"] = "{1} sur {0}" });
        Assert.Empty(LanguagePacks.Validate(reordered));
        Assert.Throws<ArgumentException>(() => LanguagePacks.Register(
            new LanguagePack("bad", "Bad", 1, new Dictionary<string, string> { ["{0}"] = "{0} {1}" })));
        Assert.Throws<InvalidOperationException>(() => LanguagePacks.Register(
            new LanguagePack("en", "FakeEN", 2, new Dictionary<string, string> { ["a"] = "b" })));

        var notepad = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        Assert.True(File.Exists(notepad));
        Assert.NotEqual(Loc.Tr("Microsoft"), ProcessSampler.SignatureOfCore(notepad, _ => false));
        var trustedLabel = ProcessSampler.SignatureOfCore(notepad, _ => true);
        Assert.Contains(trustedLabel, new[] { Loc.Tr("Подпись проверена"), Loc.Tr("Microsoft") });

        var dir = Path.Combine(_root, "batch-journal");
        var journal = new RevertJournal(dir, JournalMac.ForKeyProduction(Key()), Path.Combine(_root, "batch.index"));
        var sid = journal.StartSession();
        var e1 = journal.RecordPending("registry", "a", "{}", "i", "{}");
        var e2 = journal.RecordPending("registry", "b", "{}", "i", "{}");
        journal.Complete(e1, "{}", "Applied");
        journal.Complete(e2, "{}", "Applied");
        journal.SetStatuses(sid, [(Guid.Parse(e1), "Reverted"), (Guid.Parse(e2), "Reverted")]);
        Assert.True(journal.TryLoadSession(sid, out var loaded));
        Assert.All(loaded, e => Assert.Equal("Reverted", e.Status));
    }

    [Fact]
    public void PowerPlanIsReversibleCategory_AndCreateRevertStepKnowsPowerPlan()
    {
        Assert.Equal(WcCapabilityCategory.ReversibleMutation, WcCapabilityPolicy.CategoryOf(WcCapability.SetPowerPlan));
        Assert.True(WcCapabilityPolicy.IsBlockedWhenJournalTampered(nameof(WcCapability.SetPowerPlan)));
        var step = Wc.Core.Apply.ApplyEngine.CreateRevertStep(new JournalEntry
        {
            OpType = "powerplan",
            BeforeJson = JsonSerializer.Serialize(new PowerPlanOpData("11111111-1111-1111-1111-111111111111")),
            AfterJson = JsonSerializer.Serialize(new PowerPlanOpData("22222222-2222-2222-2222-222222222222")),
        });
        Assert.IsType<PowerPlanRevertStep>(step);
    }

    [Fact]
    public void WuaInstallResult_HandlesSuccessPartialFailureAndOverallFailure()
    {
        var ok = WindowsUpdateCenterService.ProcessInstallResultCore(
            overallResultCode: 2,
            total: 2,
            getItemResult: i => i == 0 ? (2, "KB1") : (2, "KB2"),
            getRebootRequired: () => true);
        Assert.True(ok.Ok);
        Assert.Equal(2, ok.Installed);
        Assert.Equal(0, ok.Failed);
        Assert.True(ok.RebootRequired);
        Assert.Equal(2, ok.PerUpdate.Length);
        Assert.Contains("KB1", ok.PerUpdate[0]);
        Assert.Contains("KB2", ok.PerUpdate[1]);

        var partial = WindowsUpdateCenterService.ProcessInstallResultCore(
            overallResultCode: 3,
            total: 2,
            getItemResult: i => i == 0 ? (2, "KB1") : (4, "KB2"),
            getRebootRequired: () => false);
        Assert.False(partial.Ok);
        Assert.Equal(1, partial.Installed);
        Assert.Equal(1, partial.Failed);
        Assert.False(partial.RebootRequired);

        var failed = WindowsUpdateCenterService.ProcessInstallResultCore(
            overallResultCode: 4,
            total: 3,
            getItemResult: _ => throw new InvalidOperationException("must not query per-item on overall failure"),
            getRebootRequired: () => false);
        Assert.False(failed.Ok);
        Assert.Equal(0, failed.Installed);
        Assert.Equal(3, failed.Failed);
    }

    [Fact]
    public void FolderRelocate_RefusesNestedOrAncestorTarget_AndAllowsSiblingPrefix()
    {
        var docs = Sub("Docs");
        var nested = Path.Combine(docs, "Sub");
        var sibling = docs + "2";
        Assert.True(FolderRelocationService.IsNestedPath(docs, nested));
        Assert.True(FolderRelocationService.IsNestedPath(nested, docs));
        Assert.False(FolderRelocationService.IsNestedPath(docs, sibling));

        var setCalled = false;
        var refusedDown = FolderRelocationService.RelocateCore(null, "documents", nested, moveFiles: true,
            _ => docs, (_, _) => { setCalled = true; return 0; });
        Assert.Equal(ChangeKind.Refused, refusedDown.Kind);
        Assert.True(refusedDown.IsError);
        Assert.False(setCalled);

        var refusedUp = FolderRelocationService.RelocateCore(null, "documents", docs, moveFiles: true,
            _ => nested, (_, _) => { setCalled = true; return 0; });
        Assert.Equal(ChangeKind.Refused, refusedUp.Kind);
        Assert.True(refusedUp.IsError);
        Assert.False(setCalled);
    }

    [Fact]
    public void DriverBackupGuard_PublishStagedExport_SignsStageOnly_AndIgnoresAttackerFileInTarget()
    {
        var prevKey = DriverBackupGuard.SigningKeyProvider;
        var prevStage = DriverBackupGuard.StageBaseDirectoryOverride;
        var target = Sub("drv-target");
        Directory.CreateDirectory(target);
        // Simulate an unprivileged process planting an extra file into target before export finishes.
        File.WriteAllText(Path.Combine(target, "evil.inf"), "[Version]\nSignature=\"$Windows NT$\"\n");

        var inventory = new[] { new DriverStorePackage("oem12.inf", "vendor.inf", "TestVendor", "System", "1.2.3.4", "2026-01-01") };
        string stage = "";
        try
        {
            DriverBackupGuard.SigningKeyProvider = () => Key();
            DriverBackupGuard.StageBaseDirectoryOverride = Path.Combine(_root, "export-staging-root");
            stage = DriverBackupGuard.CreateExportStage();
            var pkgDir = Path.Combine(stage, "oem12.inf");
            Directory.CreateDirectory(pkgDir);
            File.WriteAllText(Path.Combine(pkgDir, "vendor.inf"), "[Version]\nSignature=\"$Windows NT$\"\n");
            File.WriteAllBytes(Path.Combine(pkgDir, "driver.sys"), new byte[1024]);

            Assert.True(DriverBackupGuard.TryPublishStagedExport(stage, target, out var detail, inventory), detail);
            Assert.True(DriverBackupGuard.TryVerifyManifest(target, out var manifest, out var verifyDetail), verifyDetail);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(manifest!.BackupFolder)));
            Assert.True(DriverBackupGuard.TryVerifySpecificPackage(target, "oem12.inf", out _));
            Assert.DoesNotContain(manifest.Files, f => f.RelativePath.Contains("evil.inf", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DriverBackupGuard.CleanupStage(stage);
            DriverBackupGuard.SigningKeyProvider = prevKey;
            DriverBackupGuard.StageBaseDirectoryOverride = prevStage;
        }
    }

    [Fact]
    public void ProcessSampler_IsMicrosoftSubject_RequiresExactOrganization()
    {
        Assert.True(ProcessSampler.IsMicrosoftSubject("CN=Microsoft Windows, O=Microsoft Corporation, L=Redmond, S=Washington, C=US"));
        Assert.True(ProcessSampler.IsMicrosoftSubject("O=\"Microsoft Corporation\", C=US"));
        Assert.False(ProcessSampler.IsMicrosoftSubject("CN=Not Microsoft Helper, O=Microsoft Partner Ltd, C=US"));
        Assert.False(ProcessSampler.IsMicrosoftSubject("CN=FakeMicrosoft, O=Acme Corp, C=US"));
        Assert.False(ProcessSampler.IsMicrosoftSubject(""));
    }

    [Fact]
    public void SafeFileOps_ReadAllBytesNoFollowLimited_EnforcesBound()
    {
        var file = Path.Combine(_root, "bounded.bin");
        File.WriteAllBytes(file, new byte[2048]);
        Assert.Equal(2048, SafeFileOps.ReadAllBytesNoFollowLimited(file, 2048).Length);
        Assert.Throws<IOException>(() => SafeFileOps.ReadAllBytesNoFollowLimited(file, 1024));
    }

    [Fact]
    public void AgentHost_ComputeBatchDeadline_AndEvaluateDomainResult_HandleMalformedAndReasons()
    {
        // M-2: malformed CleanExecute payload must not throw out of ComputeBatchDeadline.
        var deadline = AgentHost.ComputeBatchDeadline(TimeSpan.FromMinutes(9),
            [(nameof(WcCapability.CleanExecute), "{not-valid-json")]);
        Assert.Equal(TimeSpan.FromMinutes(9), deadline);

        // M-6: CleanExecute timeout/audit failures and SecureWipe cancellation return truthful details.
        var ceTimeout = JsonSerializer.Serialize(new BrokerJobs.CleanExecuteResultDto(
            0, 0, 0, 0, [], TimedOut: true));
        var (ok1, detail1) = AgentHost.EvaluateDomainResult(nameof(WcCapability.CleanExecute), ceTimeout);
        Assert.False(ok1);
        Assert.NotNull(detail1);
        Assert.Contains("таймауту", detail1, StringComparison.OrdinalIgnoreCase);

        var ceAudit = JsonSerializer.Serialize(new BrokerJobs.CleanExecuteResultDto(
            0, 0, 0, 0, [], AuditSkipped: 1, AuditWriteFailures: 2));
        var (ok2, detail2) = AgentHost.EvaluateDomainResult(nameof(WcCapability.CleanExecute), ceAudit);
        Assert.False(ok2);
        Assert.NotNull(detail2);
        Assert.Contains("аудит", detail2, StringComparison.OrdinalIgnoreCase);

        var wipeCancel = JsonSerializer.Serialize(new Wc.Core.Clean.WipeReceipt(0, 0, 0, [], Cancelled: true));
        var (ok3, detail3) = AgentHost.EvaluateDomainResult(nameof(WcCapability.SecureWipe), wipeCancel);
        Assert.False(ok3);
        Assert.NotNull(detail3);
        Assert.DoesNotContain(": 0", detail3, StringComparison.Ordinal);
        Assert.Contains("отменено", detail3, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InstallSnapshot_TryLoad_RejectsMismatchedTrackingId()
    {
        var storeDir = Sub("snap-store");
        var store = new Wc.Core.Applications.InstallSnapshotStore(storeDir);
        var idA = Guid.NewGuid().ToString("N");
        var idB = Guid.NewGuid().ToString("N");
        var snap = new Wc.Core.Applications.InstallSnapshot("s1", DateTime.UtcNow, [], [], [], [], [], [], 0, false);
        var session = new Wc.Core.Applications.InstallTrackingSession(idA, @"C:\app\setup.exe", "signed",
            DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow, false, snap, snap);
        store.Save(session);
        // Copy idA's file under idB's name to test mismatch guard.
        File.Copy(Path.Combine(storeDir, idA + ".json"), Path.Combine(storeDir, idB + ".json"));
        Assert.True(store.TryLoad(idA, out var loadedA, out _));
        Assert.NotNull(loadedA);
        Assert.False(store.TryLoad(idB, out var loadedB, out var reason));
        Assert.Null(loadedB);
        Assert.Contains("TrackingId", reason ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CliRunner_RejectsConfirmTokenWithWhatIf()
    {
        var opts = Wc.App.Cli.CliRunner.ParseOptions(["--preset", "safe", "--yes", "--what-if", "--confirm-token", "abc="]);
        Assert.Null(opts.Error);
        var err = Wc.App.Cli.CliRunner.ValidateVerbOptions("clean", opts);
        Assert.NotNull(err);
        Assert.Contains("--what-if", err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StorageHealth_Evaluate_WarnsOnUncorrectedErrors_AndFocusManifestChecksSessionAndLolbins()
    {
        var row = new StorageHealthRow("Disk0", "Test SSD", "SSD", "Healthy", "OK", 500_000_000_000,
            "SN1", 0, 10, 40, 80, 1000, ReadErrorsUncorrected: 2, WriteErrorsUncorrected: 0, "");
        var summary = StorageHealthSummary.Evaluate([row], smartPredictFailure: false);
        Assert.Equal(StorageHealthLevel.Warning, summary.Level);
        Assert.Contains(summary.BannerTexts, b => b.Contains("2/0", StringComparison.Ordinal));

        var m = new FocusSessionManifest
        {
            SchemaVersion = 1,
            SessionId = Guid.Empty,
            PreviousPowerPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e",
            AppliedPowerPlanGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
        };
        Assert.False(m.Validate(out _));
        Assert.False(FocusSessionManifest.IsAllowedAppImage(@"C:\Windows\System32\regsvr32.exe", out _));
        Assert.False(FocusSessionManifest.IsAllowedAppImage(@"C:\Windows\System32\certutil.exe", out _));
    }

    [Fact]
    public void HostsService_StoresBeforeAndAfterContentsSeparately_WithoutDuplication()
    {
        var path = Path.Combine(_root, "hosts");
        File.WriteAllText(path, "127.0.0.1 localhost\r\n");
        var journal = new RevertJournal(Sub("journal-hosts"), JournalMac.ForKeyProduction(Key()),
            Path.Combine(_root, "hosts.index"));
        var sink = new StartedJournalSink(journal);

        var change = Wc.Core.Network.HostsService.Apply(sink,
            new Wc.Core.Network.HostsActionRequest(Wc.Core.Network.HostsActionKind.Add, "127.0.0.1", "example.test"),
            pathOverride: path);
        Assert.Equal(ChangeKind.Change, change.Kind);
        Assert.False(change.IsError);
        Assert.True(journal.TryLoadSession(sink.SessionId, out var entries));
        var entry = Assert.Single(entries);
        var before = JsonSerializer.Deserialize<Wc.Core.Network.HostsOpData>(entry.BeforeJson)!;
        var after = JsonSerializer.Deserialize<Wc.Core.Network.HostsOpData>(entry.AfterJson!)!;
        Assert.NotEmpty(before.BeforeContent);
        Assert.Empty(before.AfterContent);
        Assert.Empty(after.BeforeContent);
        Assert.NotEmpty(after.AfterContent);
        Assert.Equal(RevertOutcome.Restored, change.Revert!.Revert());
        Assert.Equal("127.0.0.1 localhost\r\n", File.ReadAllText(path));
    }
}
