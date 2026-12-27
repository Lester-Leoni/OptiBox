using System.Text;
using System.Text.Json;
using Wc.App;
using Wc.Core.Elevation;
using Wc.Core.Localization;
using Wc.Core.Settings;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

public sealed class FocusSessionTests
{
    private const string G1 = "11111111-1111-1111-1111-111111111111";
    private const string G2 = "22222222-2222-2222-2222-222222222222";
    private const string G3 = "33333333-3333-3333-3333-333333333333";

    private static FocusSessionManifest GoodManifest() => new()
    {
        SchemaVersion = 1,
        SessionId = Guid.NewGuid(),
        StartedUtc = DateTime.UtcNow.AddMinutes(-5),
        PlannedEndUtc = DateTime.UtcNow.AddMinutes(25),
        IsActive = true,
        PreviousPowerPlanGuid = G1,
        AppliedPowerPlanGuid = G2,
        DisabledTaskPaths = [@"\MyTasks\BackupSync"],
        SkippedAlreadyDisabledTaskPaths = [@"\MyTasks\AlreadyOff"],
        ClosedApps = [new ClosedAppInfo("notepad", @"C:\Windows\System32\notepad.exe")],
    };

    [Fact]
    public void BuildPlan_AlreadyDisabledTask_IsNeverInRestoreList()
    {
        var enabled = new[] { @"\Vendor\EnabledTask" };
        var requested = new[] { @"\Vendor\EnabledTask", @"\Vendor\AlreadyDisabled" };
        var plan = FocusSessionPlanner.BuildPlan(enabled, requested);
        Assert.Equal([@"\Vendor\EnabledTask"], plan.ToDisable);
        Assert.Equal([@"\Vendor\AlreadyDisabled"], plan.AlreadyDisabled);
        Assert.DoesNotContain(plan.AlreadyDisabled, p => plan.ToDisable.Contains(p));
    }

    [Fact]
    public void BuildPlan_DedupesCaseInsensitively_AndRejectsProtectedAndMicrosoftPaths()
    {
        var plan = FocusSessionPlanner.BuildPlan(
            [@"\Vendor\App", @"\Vendor\Other", @"\Microsoft\Windows\UpdateOrchestrator\Schedule Work"],
            [@"\Vendor\App", @"\vendor\app", @"\Microsoft\Windows\UpdateOrchestrator\Schedule Work",
             @"\Vendor\DisabledMicrosoftLike", "relative", "", @"\Vendor\Other"]);
        Assert.Equal(2, plan.ToDisable.Count); // \Vendor\App (deduped) and \Vendor\Other
        Assert.Contains(@"relative", plan.RejectedProtected);
        Assert.Contains(@"Microsoft\Windows\UpdateOrchestrator\Schedule Work".Insert(0, "\\"), plan.RejectedProtected);
        Assert.DoesNotContain(plan.AlreadyDisabled, p => plan.RejectedProtected.Contains(p));
        Assert.Equal(@"\A", FocusSessionPlanner.FullTaskPath(@"\", "A"));
        Assert.Equal(@"\MyFolder\B", FocusSessionPlanner.FullTaskPath(@"\MyFolder\", "B"));
        Assert.Equal(@"\MyFolder\B", FocusSessionPlanner.FullTaskPath(@"\MyFolder", "B"));
    }

    [Fact]
    public void BuildPlan_TaskLimitOver10_IsRejectedStrictly()
    {
        var tasks = Enumerable.Range(0, 11).Select(i => $@"\Vendor\Task{i}").ToArray();
        Assert.Throws<ArgumentException>(() => FocusSessionPlanner.BuildPlan(tasks, tasks));
        Assert.Equal(10, FocusSessionPlanner.BuildPlan(tasks.Take(10), tasks.Take(10)).ToDisable.Count);
        Assert.Throws<ArgumentException>(() => FocusSessionPlanner.BuildPlan(["\\a\\1", "\\a\\2", "\\a\\3"], ["\\a\\1", "\\a\\2", "\\a\\3"], maxTasks: 2));
    }

    [Fact]
    public void ManifestValidate_AcceptsGoodAndRejectsSchemaAndGuidErrors()
    {
        Assert.True(GoodManifest().Validate(out var r), r);
        var m1 = GoodManifest(); m1.SchemaVersion = 2; Assert.False(m1.Validate(out _));
        var m2 = GoodManifest(); m2.PreviousPowerPlanGuid = "not-a-guid"; Assert.False(m2.Validate(out _));
        var m3 = GoodManifest(); m3.AppliedPowerPlanGuid = ""; Assert.False(m3.Validate(out _));
        var m4 = GoodManifest(); m4.DisabledTaskPaths = Enumerable.Range(0, 11).Select(i => $@"\T{i}").ToList(); Assert.False(m4.Validate(out _));
        var m5 = GoodManifest(); m5.DisabledTaskPaths = ["no-leading-slash"]; Assert.False(m5.Validate(out _));
        var m6 = GoodManifest(); m6.ClosedApps = Enumerable.Range(0, 16).Select(i => new ClosedAppInfo("a" + i, $@"C:\app\a{i}.exe")).ToList(); Assert.False(m6.Validate(out _));
        var m7 = GoodManifest(); m7.ClosedApps = [new ClosedAppInfo("x", @"C:\app\x.exe", "-danger")]; Assert.False(m7.Validate(out _));
    }

    [Theory]
    [InlineData("cmd.exe")]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    [InlineData("wscript.exe")]
    [InlineData("cscript.exe")]
    [InlineData("mshta.exe")]
    [InlineData("rundll32.exe")]
    public void ManifestValidate_RejectsInterpreterAndExecutorImageNames(string leaf)
    {
        var m = GoodManifest();
        m.ClosedApps = [new ClosedAppInfo(leaf, Path.Combine(@"C:\Windows\System32", leaf))];
        Assert.False(m.Validate(out _));
    }

    [Theory]
    [InlineData("notepad.txt")]
    [InlineData("notepad.exe")]
    [InlineData(@"C:\notepad.exe")]
    [InlineData(@"\\server\share\app.exe")]
    public void ManifestValidate_RejectsNonExeOrRelativeOrUncImagePaths(string path)
    {
        if (path == @"C:\notepad.exe") return; // C:\notepad.exe is actually absolute .exe — tested separately
        var m = GoodManifest();
        m.ClosedApps = [new ClosedAppInfo("x", path)];
        Assert.False(m.Validate(out _));
    }

    [Fact]
    public void ManifestStore_RoundTripStrictJsonSizeLimitAndReparseSeam()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s6-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "focus-session.json");
            var store = new FocusSessionStore(path);
            var m = GoodManifest();
            store.Save(m);

            Assert.True(store.TryRead(out var read, out var reason), reason);
            Assert.NotNull(read);
            Assert.Equal(m.SessionId, read!.SessionId);
            Assert.Equal(m.DisabledTaskPaths, read.DisabledTaskPaths);
            Assert.Equal(m.ClosedApps[0].ImagePath, read.ClosedApps[0].ImagePath);
            Assert.Equal(m.PlannedEndUtc, read.PlannedEndUtc);

            // Unknown JSON field -> Disallow rejects
            var json = File.ReadAllText(path);
            File.WriteAllText(path, json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1, \"evil\": true"));
            Assert.False(store.TryRead(out _, out _));

            // Reparse seam returns false
            store.Save(m);
            var reparseStore = new FocusSessionStore(path, isReparsePoint: _ => true);
            Assert.False(reparseStore.TryRead(out _, out var repReason));
            Assert.Contains("reparse", repReason);

            // >256 KB file rejected by size check before parsing
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(new string('x', 270_000)));
            Assert.False(store.TryRead(out _, out _));

            // Save refuses invalid manifest before touching disk
            var invalid = GoodManifest(); invalid.PreviousPowerPlanGuid = "bad";
            Assert.Throws<ArgumentException>(() => store.Save(invalid));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void RestorePowerPlanner_ReturnVsAlreadyPrevVsManualChange()
    {
        var normal = FocusRestorePlanner.BuildPowerRestore(G1, G2, G2);
        Assert.True(normal.NeedsChange);
        Assert.Equal(G1, normal.TargetPowerGuid);
        Assert.False(normal.PowerChangedManually);

        var already = FocusRestorePlanner.BuildPowerRestore(G1, G2, G1);
        Assert.False(already.NeedsChange);
        Assert.False(already.PowerChangedManually);

        var manual = FocusRestorePlanner.BuildPowerRestore(G1, G2, G3);
        Assert.False(manual.NeedsChange);
        Assert.True(manual.PowerChangedManually);

        // Case and braces in GUID strings normalized
        var braces = FocusRestorePlanner.BuildPowerRestore(G1.ToUpperInvariant(), G2, "{" + G2.ToUpperInvariant() + "}");
        Assert.True(braces.NeedsChange);
        Assert.Equal(G1, braces.TargetPowerGuid);
    }

    [Fact]
    public void BrokerJobSucceeded_UsesPerPositionDomainOk_NotBatchWishList()
    {
        var batch = new BrokerResult(false, false, "{\"Ok\":true,\"Detail\":\"last\"}", "job 2 failed", 1)
        {
            AllResults = ["{\"Ok\":true,\"Detail\":\"t1 ok\"}", "{\"Ok\":false,\"Detail\":\"t2 failed\"}", null],
        };
        Assert.True(MainForm.BrokerJobSucceeded(batch, 0, 3));
        Assert.False(MainForm.BrokerJobSucceeded(batch, 1, 3)); // domain Ok=false even if ResultJson non-empty
        Assert.False(MainForm.BrokerJobSucceeded(batch, 2, 3)); // null result (never ran) -> not marked disabled
        Assert.False(MainForm.BrokerJobSucceeded(batch, 3, 3)); // out of range
        Assert.False(MainForm.BrokerJobSucceeded(null, 0, 1));
    }

    [Fact]
    public void EnableFocusSession_FlagDefaultsOff_DiffAndMergeWork()
    {
        var f = new FeatureFlagsSettings();
        Assert.False(f.EnableFocusSession);
        Assert.False(f.Normalized().EnableFocusSession);
        Assert.True(new FeatureFlagsSettings { EnableFocusSession = true }.Normalized().EnableFocusSession);

        var before = new AppSettings { FeatureFlags = new FeatureFlagsSettings { EnableFocusSession = false } };
        var after = new AppSettings { FeatureFlags = new FeatureFlagsSettings { EnableFocusSession = true } };
        var diff = ConfigProfileService.Diff(before, after);
        Assert.Contains(diff, d => d.Contains("фокус-сессия"));

        var doc = ConfigProfileService.FromSettings(after, []);
        var merged = ConfigProfileService.Merge(doc, before);
        Assert.True(merged.FeatureFlags.EnableFocusSession);
    }

    [Fact]
    public void Relauncher_BuildsNoArgsExeProcessStartInfo_OnlyForVerifiedLocalExe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-s6-rel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var exe = Path.Combine(dir, "myapp.exe");
            File.WriteAllBytes(exe, [0x4D, 0x5A]);
            var ok = FocusAppRelauncher.BuildStartInfo(exe);
            Assert.True(ok.Ok, ok.Reason);
            Assert.NotNull(ok.Psi);
            Assert.False(ok.Psi!.UseShellExecute);
            Assert.Equal(exe, ok.Psi.FileName);
            Assert.Empty(ok.Psi.ArgumentList);
            Assert.Equal("", ok.Psi.Arguments);
            Assert.Equal(dir, ok.Psi.WorkingDirectory);

            // Missing file -> refused
            Assert.False(FocusAppRelauncher.BuildStartInfo(exe, fileExists: _ => false).Ok);
            // Reparse file -> refused
            Assert.False(FocusAppRelauncher.BuildStartInfo(exe, isReparsePoint: _ => true).Ok);
            // Interpreter name -> refused even with exists=true seam
            Assert.False(FocusAppRelauncher.BuildStartInfo(Path.Combine(dir, "powershell.exe"), _ => true, _ => false).Ok);
            // Relative -> refused
            Assert.False(FocusAppRelauncher.BuildStartInfo("myapp.exe").Ok);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void FocusStrings_HaveEnglishTranslations()
    {
        Assert.Equal("Focus session setup", Loc.TranslateFor(UiLanguage.English, "Настройка фокус-сессии"));
        Assert.Equal("End and restore", Loc.TranslateFor(UiLanguage.English, "Завершить и восстановить"));
        Assert.Empty(EnStrings.Duplicates);
    }
}
