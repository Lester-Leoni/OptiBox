using System.Text.RegularExpressions;
using Wc.App;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Customize;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Wc.Core.Startup;
using Xunit;

namespace Wc.Tests;

public sealed class CustomizeAndOptimizerDuckTests
{
    [Fact]
    public void PrivacyCatalog_ContainsVerifiedAiPolicies()
    {
        var doc = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy);
        var byId = doc.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);

        Assert.Contains("privacy.ai.recall-machine", byId.Keys);
        Assert.Contains("privacy.ai.click-to-do", byId.Keys);
        Assert.Contains("privacy.ai.fabric-manual", byId.Keys);
        Assert.Contains("privacy.ai.edge", byId.Keys);
        Assert.Contains("privacy.ai.paint", byId.Keys);
        Assert.Contains("privacy.ai.notepad", byId.Keys);

        // WSAIFabricSvc must be set to Manual (never Disabled, which breaks 24H2 tray icons).
        var fabric = Assert.Single(byId["privacy.ai.fabric-manual"].Payload);
        Assert.Equal("service", fabric.Op);
        Assert.Equal("WSAIFabricSvc", fabric.Name);
        Assert.Equal("Manual", fabric.Startup);
    }

    [Fact]
    public void ClassifyPlan_DistinguishesAppliedPartialPendingNotApplicableAndUnavailable()
    {
        Assert.Equal(MainForm.PrivacyLiveState.Applied, MainForm.ClassifyPlan([
            new ApplyEngine.PlannedStep("registry", "t1", ChangeKind.Skip, "ok"),
            new ApplyEngine.PlannedStep("registry", "t2", ChangeKind.Skip, "ok"),
        ]));

        Assert.Equal(MainForm.PrivacyLiveState.Partial, MainForm.ClassifyPlan([
            new ApplyEngine.PlannedStep("registry", "t1", ChangeKind.Skip, "ok"),
            new ApplyEngine.PlannedStep("registry", "t2", ChangeKind.Change, "diff"),
        ]));

        Assert.Equal(MainForm.PrivacyLiveState.Pending, MainForm.ClassifyPlan([
            new ApplyEngine.PlannedStep("registry", "t1", ChangeKind.Change, "diff"),
        ]));

        Assert.Equal(MainForm.PrivacyLiveState.NotApplicable, MainForm.ClassifyPlan([
            new ApplyEngine.PlannedStep("service", "s1", ChangeKind.NotApplicable, "missing"),
        ]));

        Assert.Equal(MainForm.PrivacyLiveState.Unavailable, MainForm.ClassifyPlan([
            new ApplyEngine.PlannedStep("service", "s1", ChangeKind.Refused, "protected"),
        ]));
    }

    [Fact]
    public void CustomizeService_CatalogMetadataBuildGatingAndTranslationsAreValid()
    {
        Assert.True(CustomizeService.All.Count >= 18);
        Assert.Equal(CustomizeService.All.Count, CustomizeService.All.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count());

        var win10 = CustomizeService.Applicable(19045);
        var win11_24h2 = CustomizeService.Applicable(26100);
        Assert.DoesNotContain(win10, s => s.Id == "customize.explorer.classic-menu");
        Assert.DoesNotContain(win10, s => s.Id == "customize.taskbar.end-task");
        Assert.Contains(win11_24h2, s => s.Id == "customize.explorer.classic-menu");
        Assert.Contains(win11_24h2, s => s.Id == "customize.taskbar.end-task");

        var cyrillic = new Regex("[А-Яа-яЁё]", RegexOptions.CultureInvariant);
        foreach (var def in CustomizeService.All)
        {
            Assert.NotEmpty(def.Bindings);
            var enTitle = Loc.TranslateFor(UiLanguage.English, def.Title);
            var enGroup = Loc.TranslateFor(UiLanguage.English, def.Group);
            Assert.False(cyrillic.IsMatch(enTitle), $"Missing EN translation for customize title: {def.Title}");
            Assert.False(cyrillic.IsMatch(enGroup), $"Missing EN translation for customize group: {def.Group}");
        }

        Assert.Throws<InvalidOperationException>(() =>
            CustomizeService.Apply(null, [("customize.unknown.id", true)]));
        var empty = CustomizeService.Apply(null, []);
        Assert.Empty(empty.Changes.Changes);
        Assert.Equal(CustomizeRefreshScope.None, empty.AppliedScope);

        // No-op shell refresh on None must never throw.
        ShellRefresh.Apply(CustomizeRefreshScope.None);
    }

    [Theory]
    [InlineData(@"\Microsoft\Windows\Diagnosis\Scheduled", true)]
    [InlineData(@"\microsoft\Office\ClickToRun", true)]
    [InlineData(@"\Folder\", true)]
    [InlineData(@"\Demo\..\Vendor\Task", true)]
    [InlineData(@"RelativeTask", true)]
    [InlineData(@"\VendorApp\Updater", false)]
    [InlineData(@"\MyCustomTask", false)]
    public void TaskManager_ProtectsMicrosoftAndMalformedPaths(string path, bool expectedProtected) =>
        Assert.Equal(expectedProtected, TaskManager.IsProtectedStartupTaskPath(path));

    [Fact]
    public void StartupOverview_ToggleTarget_AllowsOnlyThirdPartyVisibleTasks()
    {
        var msTask = new StartupItem(StartupOrigin.Scheduler, "Scan", @"\Microsoft\Windows\Defrag\ScheduledDefrag",
            null, StartupWhen.Boot, StartupReach.Machine, StartupSetting.Enabled);
        Assert.Null(MainForm.StartupOverview.ToggleTarget(msTask));

        var hiddenTask = new StartupItem(StartupOrigin.Scheduler, "Updater", @"\Vendor\Updater",
            null, StartupWhen.Logon, StartupReach.User, StartupSetting.Enabled, Hidden: true);
        Assert.Null(MainForm.StartupOverview.ToggleTarget(hiddenTask));

        var unknownTask = new StartupItem(StartupOrigin.Scheduler, "Updater", @"\Vendor\Updater",
            null, StartupWhen.Logon, StartupReach.User, StartupSetting.Unknown);
        Assert.Null(MainForm.StartupOverview.ToggleTarget(unknownTask));

        var thirdPartyTask = new StartupItem(StartupOrigin.Scheduler, "Updater", @"\Vendor\Updater",
            "updater.exe", StartupWhen.Logon, StartupReach.User, StartupSetting.Disabled);
        var action = MainForm.StartupOverview.ToggleTarget(thirdPartyTask);
        Assert.NotNull(action);
        Assert.True(action!.IsTask);
        Assert.Equal(@"\Vendor\Updater", action.Path);
    }

    [Fact]
    public void WslService_ParsesUtf16AndVerboseDistrosAndRejectsUnsafePaths()
    {
        const string sample =
            "  NAME              STATE           VERSION\r\n" +
            "* Ubuntu-24.04      Running         2\r\n" +
            "  docker-desktop    Stopped         2\r\n";

        var utf16 = System.Text.Encoding.Unicode.GetBytes(sample);
        var decoded = WslService.DecodeWslOutput(utf16);
        var parsed = WslService.ParseListVerbose(decoded);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("Ubuntu-24.04", parsed[0].Name);
        Assert.True(parsed[0].IsDefault);
        Assert.Equal("Running", parsed[0].State);
        Assert.Equal(2, parsed[0].Version);

        Assert.Equal("docker-desktop", parsed[1].Name);
        Assert.False(parsed[1].IsDefault);
        Assert.Equal("Stopped", parsed[1].State);

        Assert.True(WslService.IsValidDistroName("Ubuntu-24.04"));
        Assert.False(WslService.IsValidDistroName("--bad-flag"));
        Assert.False(WslService.IsValidDistroName("ubuntu && calc"));

        Assert.False(WslService.IsSafeLocalTargetDirectory(@"C:\", out _));
        Assert.False(WslService.IsSafeLocalTargetDirectory(@"\\server\share\wsl", out _));
        Assert.False(WslService.IsSafeLocalTargetDirectory(@"C:\Windows\System32\wsl", out _));
        Assert.True(WslService.IsSafeLocalTargetDirectory(@"D:\WSL\Ubuntu", out _));

        Assert.False(WslService.IsSafeExportArchivePath(@"\\nas\backups\u.tar", out _));
        Assert.False(WslService.IsSafeExportArchivePath(@"relative\u.tar", out _));
        Assert.True(WslService.IsSafeExportArchivePath(@"D:\Backups\ubuntu.tar", out _));
    }

    [Fact]
    public void DetailPanes_RenderOperationsEvidenceAndRegistryKeys()
    {
        var entry = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy).Entries
            .First(e => e.Id == "privacy.telemetry.diagtrack");
        var privacyDetail = MainForm.FormatPrivacyDetail(entry, MainForm.PrivacyLiveState.Applied);
        Assert.Contains("privacy.telemetry.diagtrack", privacyDetail);
        Assert.Contains("DiagTrack", privacyDetail);
        Assert.Contains(entry.Verification.Evidence, privacyDetail);

        var customizeDef = CustomizeService.Find("customize.explorer.extensions");
        Assert.NotNull(customizeDef);
        var custDetail = MainForm.FormatCustomizeDetail(customizeDef, true);
        Assert.Contains("customize.explorer.extensions", custDetail);
        Assert.Contains("HideFileExt", custDetail);
    }

    [Fact]
    public void PrivacyCatalog_ContainsVerifiedAtlasRules()
    {
        var doc = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy);
        var byId = doc.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);

        string[] expected =
        [
            "privacy.ai.settings-agent",
            "privacy.cloud.clipboard-sync",
            "privacy.consumer.no-devhome-outlook",
            "privacy.telemetry.dotnet-cli",
            "privacy.apps.nvidia-telemetry",
            "privacy.telemetry.kms-avs",
            "privacy.telemetry.perftrack",
        ];

        foreach (var id in expected)
        {
            Assert.True(byId.TryGetValue(id, out var entry), $"Missing Atlas rule: {id}");
            Assert.False(entry!.DefaultSelected);
            var expectedRisk = id == "privacy.telemetry.kms-avs" ? "medium" : "low";
            Assert.Equal(expectedRisk, entry.Risk);
            Assert.NotEmpty(entry.Payload);
        }

        // Dev Home / Outlook guard must use safe workCompleted=1 flags, never destructive DeleteKey.
        var devHome = byId["privacy.consumer.no-devhome-outlook"];
        Assert.Equal(2, devHome.Payload.Count);
        Assert.All(devHome.Payload, op =>
        {
            Assert.False(op.Remove);
            Assert.Equal("workCompleted", op.Name);
            Assert.Equal("1", op.Value);
        });
    }

    [Fact]
    public void CustomizeService_IncludesAtlasQolTweaksAndTranslations()
    {
        string[] qolIds =
        [
            "customize.explorer.transfer-details",
            "customize.explorer.hide-gallery",
            "customize.taskbar.alttab-windows-only",
            "customize.desktop.wallpaper-quality",
            "customize.system.no-call-ducking",
        ];

        foreach (var id in qolIds)
        {
            var def = CustomizeService.Find(id);
            Assert.NotNull(def);
            var en = EnStrings.Map[def!.Title];
            Assert.False(string.IsNullOrWhiteSpace(en));
            Assert.DoesNotMatch(@"\p{IsCyrillic}", en);
        }
    }

    [Fact]
    public void PrivacyDriftService_DetectsDriftedAppliedRulesAndIgnoresReverted()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wc-drift-{Guid.NewGuid():N}");
        try
        {
            var journal = new RevertJournal(dir, indexPath: Path.Combine(dir, "journal.index"));
            var docs = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy).Entries;
            var driftedEntry = docs.First(e => e.Id == "privacy.telemetry.diagtrack");
            var intactEntry = docs.First(e => e.Id == "privacy.cloud.clipboard-sync");
            var revertedEntry = docs.First(e => e.Id == "privacy.ai.notepad");

            journal.StartSession();
            var j1 = journal.RecordPending("registry", "HKLM:\\T1", "{}", "apply diagtrack");
            journal.Complete(j1, "{}", "Applied");
            journal.TagCatalogEntry(driftedEntry.Id);

            journal.StartSession();
            var j2 = journal.RecordPending("registry", "HKLM:\\T2", "{}", "apply clipboard");
            journal.Complete(j2, "{}", "Applied");
            journal.TagCatalogEntry(intactEntry.Id);

            journal.StartSession();
            var j3 = journal.RecordPending("registry", "HKLM:\\T3", "{}", "reverted notepad");
            journal.Complete(j3, "{}", "Reverted");
            journal.TagCatalogEntry(revertedEntry.Id);

            var report = PrivacyDriftService.Check(
                journal,
                [driftedEntry, intactEntry, revertedEntry],
                entry => entry.Id == driftedEntry.Id
                    ? [new ApplyEngine.PlannedStep("registry", "HKLM:\\T1", ChangeKind.Change, "reset by WU")]
                    : [new ApplyEngine.PlannedStep("registry", "HKLM:\\T2", ChangeKind.Skip, "already set")]);

            Assert.Equal(2, report.TrackedCount);
            Assert.Equal(1, report.IntactCount);
            Assert.Equal(0, report.UnavailableCount);
            var singleDrifted = Assert.Single(report.DriftedEntries);
            Assert.Equal(driftedEntry.Id, singleDrifted.Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* cleanup */ }
        }
    }

    [Fact]
    public void Catalogs_ContainJustTheBrowserPoliciesAndKuduV316Caches()
    {
        var privacy = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy).Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var id in new[] { "privacy.ai.chrome", "privacy.ai.firefox", "privacy.browser.edge-bloat", "privacy.browser.brave" })
        {
            Assert.True(privacy.TryGetValue(id, out var entry), $"Missing browser privacy rule: {id}");
            Assert.False(entry!.DefaultSelected);
            Assert.Equal("low", entry.Risk);
            Assert.NotEmpty(entry.Payload);
        }

        var cleaning = Wc.Core.Clean.CleanRuleStore.LoadEmbedded().Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var id in new[] { "clean.system.system-temp", "clean.system.gpu-intel", "clean.browser.opera-gx", "clean.browser.arc", "clean.browser.firefox-forks" })
        {
            Assert.True(cleaning.TryGetValue(id, out var rule), $"Missing Kudu v3.16 cleaning rule: {id}");
            Assert.False(rule!.DefaultSelected);
            Assert.NotEmpty(rule.Paths);
        }

        Assert.Contains(cleaning["clean.browser.chrome"].Paths, p => p.Path.EndsWith("DawnWebGPUCache", StringComparison.Ordinal));
        Assert.Contains(cleaning["clean.browser.edge"].Paths, p => p.Path.EndsWith("extensions_crx_cache", StringComparison.Ordinal));
        Assert.Contains(cleaning["clean.system.gpu-nvidia"].Paths, p => p.Path.EndsWith("ComputeCache", StringComparison.Ordinal));
    }
}
