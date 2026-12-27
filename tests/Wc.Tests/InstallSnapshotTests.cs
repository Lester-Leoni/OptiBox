using System.Runtime.InteropServices;
using System.Text.Json;
using Wc.App;
using Wc.Core.Applications;
using Wc.Core.Clean;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class InstallSnapshotTests
{
    private static readonly SnapshotRootInfo PfRoot = new("pf64", @"C:\PF", "all", []);

    private static SnapshotFileEntry F(string root, string rel, long size, long ticks = 100) =>
        new(root, rel, size, ticks);

    private static InstallSnapshot Snap(string id, SnapshotRootInfo[] roots, SnapshotFileEntry[] files,
        SnapshotDirInfo[] dirs, bool truncated = false,
        UninstallEntryInfo[]? un = null, ServiceSnapshotInfo[]? svc = null, TaskSnapshotInfo[]? tasks = null) =>
        new(id, DateTime.UtcNow, roots, files, dirs, un ?? [], svc ?? [], tasks ?? [], files.Length, truncated);

    [Fact]
    public void ComputeDiff_SeparatesNewFoldersFromOldFolderFiles_AndCollapsesNestedDirs()
    {
        var roots = new[] { PfRoot };
        var before = Snap("b", roots, [F("pf64", @"Common\old.dll", 50)],
            [new SnapshotDirInfo("pf64", "Common"), new SnapshotDirInfo("pf64", "ExistingApp")]);
        var after = Snap("a", roots, [
                F("pf64", @"Common\old.dll", 50),           // unchanged in existing folder
                F("pf64", @"Common\brandnew.dll", 70),      // new file in OLD shared folder -> NOT cleanup folder
                F("pf64", @"NewApp\a.bin", 100),
                F("pf64", @"NewApp\b.bin", 200),
                F("pf64", @"NewApp\Sub\c.bin", 300),
            ], [
                new SnapshotDirInfo("pf64", "Common"), new SnapshotDirInfo("pf64", "ExistingApp"),
                new SnapshotDirInfo("pf64", "NewApp"), new SnapshotDirInfo("pf64", @"NewApp\Sub"),
            ]);

        var diff = InstallSnapshotDiff.ComputeDiff(before, after);
        var folder = Assert.Single(diff.AddedRootFolders);
        Assert.Equal("NewApp", folder.RelativePath);
        Assert.Equal(600L, folder.Bytes); // 100+200+300 all inside collapsed folder
        Assert.Equal(3, folder.FileCount);
        Assert.Equal(2, diff.AddedDirs.Length);
        Assert.DoesNotContain(diff.AddedFilesInExistingFolders, f => f.RelativePath.Contains("NewApp"));
        Assert.Contains(diff.AddedFilesInExistingFolders, f => f.RelativePath == @"Common\brandnew.dll");
        Assert.False(diff.IsIncompleteSnapshot);
    }

    [Fact]
    public void ComputeDiff_CaseInsensitivePathsAvoidFalseAddRemove_AndAddedFileChangesTracked()
    {
        var before = Snap("b", [PfRoot], [F("pf64", @"App\file.dll", 10)], [new SnapshotDirInfo("pf64", "App")]);
        var after = Snap("a", [PfRoot], [F("pf64", @"app\FILE.DLL", 10), F("pf64", @"App\second.dll", 20)],
            [new SnapshotDirInfo("pf64", "app")]);
        var diff = InstallSnapshotDiff.ComputeDiff(before, after);
        Assert.Empty(diff.AddedRootFolders);
        Assert.Single(diff.AddedFiles); // only App\second.dll added
        Assert.Empty(diff.RemovedFiles); // App\file.dll case variant matched
    }

    [Fact]
    public void ComputeDiff_TruncatedFlagAndRegServiceTaskDeltas()
    {
        var u1 = new UninstallEntryInfo("HKLM64", "{11111111-1111-1111-1111-111111111111}", "Old", "1", "P", "", "", 1);
        var u2 = new UninstallEntryInfo("HKLM64", "{22222222-2222-2222-2222-222222222222}", "New", "1", "P", "", "", 1);
        var before = Snap("b", [PfRoot], [], [], truncated: true, un: [u1],
            svc: [new ServiceSnapshotInfo("SvcOld", "Old", "Running", "Auto")],
            tasks: [new TaskSnapshotInfo(@"\OldTask", "OldTask", @"\", "Ready")]);
        var after = Snap("a", [PfRoot], [], [], truncated: false, un: [u1, u2],
            svc: [new ServiceSnapshotInfo("SvcOld", "Old", "Running", "Auto"), new ServiceSnapshotInfo("SvcNew", "New", "Stopped", "Manual")],
            tasks: [new TaskSnapshotInfo(@"\OldTask", "OldTask", @"\", "Ready"), new TaskSnapshotInfo(@"\NewTask", "NewTask", @"\", "Ready")]);

        var diff = InstallSnapshotDiff.ComputeDiff(before, after);
        Assert.True(diff.IsIncompleteSnapshot); // Truncated on before triggers incomplete
        Assert.Single(diff.AddedUninstallEntries);
        Assert.Single(diff.AddedServices);
        Assert.Single(diff.AddedTasks);
        Assert.Equal("SvcNew", diff.AddedServices[0].Name);
    }

    [Fact]
    public void ProcessTreeMath_DescendantSet_HandlesDeepChainAndCycles()
    {
        var chain = Enumerable.Range(1, 99).Select(i => (Pid: i + 1, ParentPid: i)).ToArray();
        var set = ProcessTreeMath.ComputeDescendantSet(chain, 1);
        Assert.Equal(100, set.Count); // root included + 99 descendants

        // Cycle 10 <-> 11 must terminate
        var cyclic = new[] { (11, 10), (10, 11), (12, 11) };
        var cset = ProcessTreeMath.ComputeDescendantSet(cyclic, 10);
        Assert.Contains(10, cset);
        Assert.Contains(11, cset);
        Assert.Contains(12, cset);
    }

    [Fact]
    public void ProcessTreeMath_StepTrackedPids_KeepsDeadLauncherChildrenAndCapsCount()
    {
        var snapshot = new[] { (200, 100), (201, 200), (999, 777) };
        var tracked = new HashSet<int> { 100 }; // launcher 100 already exited
        var step1 = ProcessTreeMath.StepTrackedPids(snapshot, tracked);
        Assert.Contains(200, step1); // child of dead launcher 100 found!
        Assert.Contains(201, step1);
        Assert.DoesNotContain(999, step1);

        var capped = ProcessTreeMath.StepTrackedPids(snapshot, step1, maxTracked: 3);
        Assert.Equal(3, capped.Count);
    }

    [Fact]
    public void NativeProcess_ToolhelpStructAndLiveSnapshot_AreConsistent()
    {
        Assert.Equal(260, NativeProcess.ExeFileBufferLength);
        var structType = typeof(NativeProcess).GetNestedType("PROCESSENTRY32W", System.Reflection.BindingFlags.NonPublic)!;
        Assert.NotNull(structType);
        var field = structType.GetField("szExeFile")!;
        var attr = (MarshalAsAttribute?)Attribute.GetCustomAttribute(field, typeof(MarshalAsAttribute));
        Assert.NotNull(attr);
        Assert.Equal(260, attr!.SizeConst);
        Assert.True(NativeProcess.ProcessEntryStructSizeForTest > 520);
        Assert.True(Marshal.SizeOf(structType) == NativeProcess.ProcessEntryStructSizeForTest);

        var live = NativeProcess.SnapshotProcessTree();
        Assert.NotEmpty(live);
        Assert.Contains(live, p => p.Pid == Environment.ProcessId);
    }

    [Fact]
    public void SanitizeRules_InstallLeftoverBranch_AcceptsLiteralMinAge0AndRejectsUnsafe()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "wc-s7-literal-test");
        var good = new CleanRule
        {
            Id = UserCleanerImportService.InstallLeftoverPrefix + "0",
            Title = "test",
            Paths = [new CleanPath { Path = tempFolder, MinAgeDays = 0 }],
        };
        var ok = UserCleanerImportService.SanitizeRules([good], out var rejected);
        Assert.Empty(rejected);
        var rule = Assert.Single(ok);
        Assert.Equal(0, Assert.Single(rule.Paths).MinAgeDays); // 0 preserved ONLY for this branch
        Assert.False(rule.DefaultSelected);
        Assert.StartsWith(UserCleanerImportService.InstallLeftoverPrefix, rule.Id);

        foreach (var badPath in new[] { @"C:\Windows\System32", @"C:\Windows\Temp", @"C:\", @"\\srv\share\app",
                                     tempFolder + @"\..\evil", @"${localappdata}\Temp", tempFolder + @"\sub\*" })
        {
            var bad = new CleanRule
            {
                Id = UserCleanerImportService.InstallLeftoverPrefix + "1",
                Title = "bad",
                Paths = [new CleanPath { Path = badPath, MinAgeDays = 0 }],
            };
            var res = UserCleanerImportService.SanitizeRules([bad], out var rej);
            Assert.Empty(res);
            Assert.NotEmpty(rej);
        }

        // Existing generic user.clean.* branch still requires ${template} and MinAgeDays>=1
        var genericLiteral = new CleanRule { Id = "user.clean.generic1", Paths = [new CleanPath { Path = tempFolder, MinAgeDays = 0 }] };
        Assert.Empty(UserCleanerImportService.SanitizeRules([genericLiteral], out _));
    }

    [Fact]
    public void InstallLeftoverRules_MinAgeZero_ScansFreshTempFileViaCleanEngineAnalyze()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s7-scan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "brand-new.txt");
            File.WriteAllText(f, "fresh leftover bytes");
            var rules = LeftoverChangeGuard.BuildLeftoverRules([dir]);
            Assert.Single(rules);
            Assert.Equal(0, rules[0].Paths[0].MinAgeDays);
            var engine = new CleanEngine { IsPendingReboot = () => false };
            var scan = engine.Analyze(rules, exclusions: []);
            Assert.Single(scan.Items); // fresh file found despite MinAgeDays = 0
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void LeftoverChangeGuard_UserDataChanges_PureComparison()
    {
        var t = DateTime.UtcNow;
        Assert.True(LeftoverChangeGuard.HasUserDataChanges(t, t.AddMinutes(3), false, out var r1));
        Assert.False(string.IsNullOrWhiteSpace(r1));
        Assert.False(LeftoverChangeGuard.HasUserDataChanges(t, t.AddMinutes(1), false, out _));
        Assert.True(LeftoverChangeGuard.HasUserDataChanges(t, null, hasPathsNotInAfterSnapshot: true, out _));
        Assert.False(LeftoverChangeGuard.HasUserDataChanges(t, null, hasPathsNotInAfterSnapshot: false, out _));
    }

    [Fact]
    public void UninstallLaunchPlanner_StrictGuidMsiOnly_NeverExecutesUninstallStringOrInjection()
    {
        var guid = "{12345678-1234-1234-1234-123456789012}";
        var msi = UninstallLaunchPlanner.BuildUninstallStartInfo(guid, out _);
        Assert.Equal(UninstallLaunchPlanner.MsiExecPath, msi.FileName);
        Assert.False(msi.UseShellExecute);
        Assert.Equal(2, msi.ArgumentList.Count);
        Assert.Equal("/x", msi.ArgumentList[0]);
        Assert.Equal(guid, msi.ArgumentList[1]);
        Assert.DoesNotContain(msi.ArgumentList, a => a.Contains("/q") || a.Contains("/quiet") || a.Contains("/norestart"));

        foreach (var evil in new[] { guid + "\" /quiet & calc", "{123} & calc", "{12345678-1234-1234-1234-123456789012} /x", "MyApp" })
        {
            var psi = UninstallLaunchPlanner.BuildUninstallStartInfo(evil, out _);
            Assert.Equal(UninstallLaunchPlanner.ControlExePath, psi.FileName);
            Assert.Equal(["appwiz.cpl"], psi.ArgumentList.ToArray());
            Assert.DoesNotContain(psi.ArgumentList, a => a.Contains("calc") || a.Contains("/quiet"));
        }
        Assert.Equal("ms-settings:appsfeatures", UninstallLaunchPlanner.FallbackSettingsUri);
    }

    [Fact]
    public void InstallTrackerRunner_ValidatesAndBuildsExeOrMsiStartInfo()
    {
        Assert.False(InstallTrackerRunner.ValidateInstallerPath("relative.exe", out _, out _));
        Assert.False(InstallTrackerRunner.ValidateInstallerPath(@"\\server\setup.exe", out _, out _));
        var dir = Path.Combine(Path.GetTempPath(), "wc-s7-inst-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bad = Path.Combine(dir, "script.bat");
            File.WriteAllText(bad, "echo hi");
            Assert.False(InstallTrackerRunner.ValidateInstallerPath(bad, out _, out _));

            var exe = Path.Combine(dir, "setup.exe");
            var msi = Path.Combine(dir, "pkg.msi");
            File.WriteAllBytes(exe, [0x4D, 0x5A]);
            File.WriteAllBytes(msi, [0x4D, 0x5A]);
            Assert.True(InstallTrackerRunner.ValidateInstallerPath(exe, out _, out _));
            var pExe = InstallTrackerRunner.BuildInstallerStartInfo(exe);
            Assert.Equal(exe, pExe.FileName);
            Assert.False(pExe.UseShellExecute);
            Assert.Empty(pExe.ArgumentList);

            Assert.True(InstallTrackerRunner.ValidateInstallerPath(msi, out _, out _));
            var pMsi = InstallTrackerRunner.BuildInstallerStartInfo(msi);
            Assert.EndsWith("msiexec.exe", pMsi.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(["/i", msi], pMsi.ArgumentList.ToArray());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void ProcessSampler_SignatureStatusForPath_NeverCallsUnknownMicrosoft()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s7-sig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "random.exe");
            File.WriteAllBytes(exe, new byte[] { 1, 2, 3, 4, 5 });
            var status = ProcessSampler.SignatureStatusForPath(exe);
            Assert.NotEqual("Microsoft", status);
            Assert.False(string.IsNullOrWhiteSpace(status));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    private static InstallTrackingSession DummySession(int minuteOffset)
    {
        var t = DateTime.UtcNow.AddMinutes(minuteOffset);
        var before = Snap("b", [], [], []);
        var after = Snap("a", [], [], []);
        return new InstallTrackingSession(Guid.NewGuid().ToString("N"), @"C:\setup.exe", "Без подписи", t.AddMinutes(-1), t, false, before, after);
    }

    [Fact]
    public void InstallSnapshotStore_SavesLoadsListsAndRotates20_WithoutTouchingForeignFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s7-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var foreign = Path.Combine(dir, "keep-me.meta.json");
            File.WriteAllText(foreign, "not a session");
            var store = new InstallSnapshotStore(dir);
            var sessions = new List<InstallTrackingSession>();
            for (var i = 0; i < 23; i++)
            {
                var s = DummySession(-30 + i);
                store.Save(s);
                sessions.Add(s);
                if (i < 22) System.Threading.Thread.Sleep(5); // ensure distinct mtime order on fast fs
            }
            var listed = store.ListCompleted();
            Assert.True(listed.Count <= 20);
            Assert.True(listed.Count >= 1);
            Assert.True(File.Exists(foreign)); // foreign meta-like file not deleted by strict regex

            var last = sessions[^1];
            Assert.True(store.TryLoad(last.TrackingId, out var loaded, out var err), err);
            Assert.Equal(last.InstallerPath, loaded!.InstallerPath);
            Assert.False(store.TryLoad("../escape", out _, out _));
            Assert.Throws<ArgumentException>(() => store.Save(DummySession(0) with { TrackingId = "../bad" }));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void EnableInstallSnapshot_FlagDefaultsFalse_AndProfileDiffAndMergeIncludeIt()
    {
        Assert.False(new FeatureFlagsSettings().EnableInstallSnapshot);
        Assert.True(new FeatureFlagsSettings { EnableInstallSnapshot = true }.Normalized().EnableInstallSnapshot);
        var before = new AppSettings { FeatureFlags = new FeatureFlagsSettings { EnableInstallSnapshot = false } };
        var after = new AppSettings { FeatureFlags = new FeatureFlagsSettings { EnableInstallSnapshot = true } };
        Assert.Contains(ConfigProfileService.Diff(before, after), d => d.Contains("снимок установки"));
        Assert.True(ConfigProfileService.Merge(ConfigProfileService.FromSettings(after, []), before).FeatureFlags.EnableInstallSnapshot);
    }

    [Fact]
    public void InstallDiffDialog_DefaultUncheckedAndReturnsOnlySnapshotCandidates()
    {
        var root = new SnapshotRootInfo("local", Path.Combine(Path.GetTempPath(), "wc-s7-dlg-root"), "all", []);
        var before = Snap("b", [root], [], []);
        var after = Snap("a", [root],
            [F("local", @"AppA\f1.dll", 100), F("local", @"AppB\f2.dll", 200)],
            [new SnapshotDirInfo("local", "AppA"), new SnapshotDirInfo("local", "AppB")],
            svc: [new ServiceSnapshotInfo("NewSvc", "NewSvc", "Running", "Auto")]);
        var session = new InstallTrackingSession(Guid.NewGuid().ToString("N"), @"C:\setup.exe", "sig", DateTime.UtcNow, DateTime.UtcNow, false, before, after);

        var dlg = new InstallDiffDialog(session);
        try
        {
            Assert.Empty(dlg.SelectedFoldersForClean);
            Assert.Empty(dlg.SelectedServicesToDisable);
            Assert.Empty(dlg.SelectedTasksToDisable);
            Assert.False(dlg.CleanRequested);

            dlg.SetFolderCheckedForTest(1, true);
            var chosen = dlg.SelectedFoldersForClean;
            Assert.Single(chosen);
            Assert.All(chosen, c => Assert.Contains(c.FullPath, diffPaths(session)));
        }
        finally { dlg.Dispose(); }
    }

    private static IEnumerable<string> diffPaths(InstallTrackingSession s) =>
        s.ComputeDiff().AddedRootFolders.Select(x => x.FullPath);

    [Fact]
    public void FixedRoots_IncludesUserStartAsShortcutsOnlyRoot()
    {
        var roots = InstallSnapshotCapture.FixedRoots();
        var userStart = roots.FirstOrDefault(r => r.RootId == "user-start");
        Assert.NotNull(userStart);
        Assert.Equal("shortcuts", userStart!.Kind);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.Programs), userStart.Path);
    }

    [Fact]
    public void ComputeDiff_UserStartShortcut_IsFileDeltaNotCleanupFolder()
    {
        var us = new SnapshotRootInfo("user-start", @"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs", "shortcuts", []);
        var before = Snap("b", [us], [], []);
        var after = Snap("a", [us], [F("user-start", "TestV3Installer.lnk", 900)], dirs: []);
        var diff = InstallSnapshotDiff.ComputeDiff(before, after);
        Assert.Contains(diff.AddedFiles, f => f.RootId == "user-start" && f.RelativePath == "TestV3Installer.lnk");
        Assert.Empty(diff.AddedRootFolders); // shortcuts roots never record directories -> never cleanup candidates
    }

    [Fact]
    public void S7Strings_AreTranslatedWithoutDuplicateKeys()
    {
        Assert.Equal("New folders", Loc.TranslateFor(UiLanguage.English, "Новые папки"));
        Assert.Equal("Install snapshot", Loc.TranslateFor(UiLanguage.English, "Снимок установки"));
        Assert.Empty(EnStrings.Duplicates);
    }
}
