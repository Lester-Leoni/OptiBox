using Wc.Core.Catalog;
using Xunit;

namespace Wc.Tests;

/// <summary>alpha16: the catalog validator moved from catalog\validate.ps1 +
/// validate-overlay.ps1 into Wc.Core (one implementation for the build, the app's
/// --validate-catalogs verb and these tests). Each test mutates a minimal valid catalog,
/// so a rule cannot be dropped without a red test.</summary>
public sealed class CatalogValidatorTests
{
    private const string Entry = """
        {
          "id": "privacy.test.entry",
          "category": "privacy",
          "title": "Test entry",
          "risk": "low",
          "defaultSelected": false,
          "requiresAdmin": false,
          "verification": { "evidence": "e", "verifiedAt": "2026-01-01", "references": [] },
          "payload": [ { "op": "registry", "path": "HKCU:\\Software\\Test", "name": "N", "type": "dword", "value": "0" } ]
        }
        """;

    private const string CleanEntry = """
        {
          "id": "clean.test.entry",
          "category": "cleaning",
          "group": "Тест",
          "title": "Test rule",
          "risk": "low",
          "defaultSelected": false,
          "requiresAdmin": false,
          "verification": { "evidence": "e", "verifiedAt": "2026-01-01", "references": [] },
          "paths": [ { "path": "${LOCALAPPDATA}/Test/Cache", "minAgeDays": 1 } ]
        }
        """;

    private static string Doc(string entry, string category = "privacy") =>
        $"{{\n  \"$schemaVersion\": 1,\n  \"category\": \"{category}\",\n  \"entries\": [ {entry} ]\n}}";

    private static CatalogReport Validate(string entry, string category = "privacy", DateTime? today = null) =>
        CatalogValidator.ValidateCatalogText(Doc(entry, category), "test.json", today);

    private static void AssertError(CatalogReport report, string code)
    {
        Assert.False(report.Ok, $"expected a '{code}' error, got none");
        Assert.Contains(report.Issues, i => i.IsError && i.Code == code);
    }

    private static string CatalogDirectory()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir, "catalog", "privacy.json"))) return Path.Combine(dir, "catalog");
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }

        throw new DirectoryNotFoundException("catalog folder not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void RealCatalogs_PassWithNoErrors()
    {
        var report = CatalogValidator.ValidateDirectory(CatalogDirectory());
        Assert.True(report.Ok, string.Join("; ", report.Issues.Where(i => i.IsError).Select(i => i.Message)));
        Assert.Equal(6, report.FilesChecked); // five rule catalogs + en.json
        Assert.Equal(210, report.EntriesChecked); // 174 core + 18 install + 18 OEM
        Assert.Contains(report.EntryIds, id => id == "privacy.telemetry.diagtrack");
        Assert.Contains(report.EntryIds, id => id == "privacy.ai.click-to-do");
        Assert.Contains(report.EntryIds, id => id == "privacy.ai.edge");
        Assert.Contains(report.EntryIds, id => id == "privacy.ai.settings-agent");
        Assert.Contains(report.EntryIds, id => id == "privacy.cloud.clipboard-sync");
        Assert.Contains(report.EntryIds, id => id == "privacy.consumer.no-devhome-outlook");
        Assert.Contains(report.EntryIds, id => id == "privacy.ai.chrome");
        Assert.Contains(report.EntryIds, id => id == "privacy.ai.firefox");
        Assert.Contains(report.EntryIds, id => id == "privacy.browser.edge-bloat");
        Assert.Contains(report.EntryIds, id => id == "privacy.browser.brave");
        Assert.Contains(report.EntryIds, id => id == "privacy.telemetry.powershell-cli");
        Assert.Contains(report.EntryIds, id => id == "privacy.telemetry.dev-cli");
        Assert.Contains(report.EntryIds, id => id == "privacy.telemetry.etw-autologger");
        Assert.Contains(report.EntryIds, id => id == "privacy.search.cloud-search");
        Assert.Contains(report.EntryIds, id => id == "apps.bloat.microsoft.copilot");
        Assert.Contains(report.EntryIds, id => id == "apps.bloat.microsoft.outlookforwindows");
        Assert.Contains(report.EntryIds, id => id == "apps.bloat.microsoftcorporationii.quickassist");
        Assert.Contains(report.EntryIds, id => id == "apps.bloat.microsoft.powerautomatedesktop");
        Assert.Contains(report.EntryIds, id => id == "apps.bloat.microsoft.windows.devhome");
        Assert.Contains(report.EntryIds, id => id == "apps.bloat.microsoft.bingtranslator");
        Assert.Contains(report.EntryIds, id => id == "clean.system.system-temp");
        Assert.Contains(report.EntryIds, id => id == "clean.system.gpu-intel");
        Assert.Contains(report.EntryIds, id => id == "clean.browser.opera-gx");
        Assert.Contains(report.EntryIds, id => id == "clean.browser.arc");
        Assert.Contains(report.EntryIds, id => id == "clean.browser.firefox-forks");
        Assert.Contains(report.EntryIds, id => id == "clean.games.steam");
        Assert.Contains(report.EntryIds, id => id == "clean.games.epic");
        Assert.Contains(report.EntryIds, id => id == "clean.games.battlenet");
        Assert.Contains(report.EntryIds, id => id == "clean.games.riot");
        Assert.Contains(report.EntryIds, id => id == "clean.games.gog");
        Assert.Contains(report.EntryIds, id => id == "clean.app.uv");
        Assert.Contains(report.EntryIds, id => id == "clean.app.poetry");
        Assert.Contains(report.CleaningGroups, g => g == "Браузеры");
        Assert.Contains(report.CleaningGroups, g => g == "Игровые лаунчеры");
    }

    [Fact]
    public void EmbeddedCatalogs_PassWithNoErrors()
    {
        var report = CatalogValidator.ValidateEmbedded();
        Assert.True(report.Ok, string.Join("; ", report.Issues.Where(i => i.IsError).Select(i => i.Message)));
        Assert.Equal(210, report.EntriesChecked);
    }

    [Fact]
    public void AllEmbeddedEntries_HaveVerificationEvidenceDateAndReferences()
    {
        foreach (var cat in new[] { EmbeddedCatalog.Privacy, EmbeddedCatalog.Apps })
        {
            var doc = CatalogStore.LoadEmbedded(cat);
            foreach (var entry in doc.Entries)
            {
                Assert.False(string.IsNullOrWhiteSpace(entry.Verification.Evidence), $"Missing evidence: {entry.Id}");
                Assert.False(string.IsNullOrWhiteSpace(entry.Verification.VerifiedAt), $"Missing verifiedAt: {entry.Id}");
                Assert.NotEmpty(entry.Verification.References);
                Assert.All(entry.Verification.References, r => Assert.False(string.IsNullOrWhiteSpace(r)));
            }
        }
        var clean = Wc.Core.Clean.CleanRuleStore.LoadEmbedded();
        foreach (var rule in clean.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Verification.Evidence), $"Missing evidence: {rule.Id}");
            Assert.False(string.IsNullOrWhiteSpace(rule.Verification.VerifiedAt), $"Missing verifiedAt: {rule.Id}");
            Assert.NotEmpty(rule.Verification.References);
        }
    }

    [Fact]
    public void UnknownEntryField_IsError()
    {
        var report = Validate(Entry.Replace("\"title\": \"Test entry\",", "\"title\": \"Test entry\", \"oops\": 1,"));
        AssertError(report, "unknown-field");
    }

    [Fact]
    public void UnknownFileField_IsError()
    {
        var json = Doc(Entry).Replace("\"category\": \"privacy\",", "\"category\": \"privacy\", \"surprise\": [],");
        AssertError(CatalogValidator.ValidateCatalogText(json, "test.json"), "unknown-field");
    }

    [Fact]
    public void DuplicateId_IsError()
    {
        var json = Doc(Entry + "," + Entry);
        AssertError(CatalogValidator.ValidateCatalogText(json, "test.json"), "duplicate-id");
    }

    [Fact]
    public void BadRisk_OnCleaningEntry_IsError()
    {
        // The old PowerShell validator checked risk/defaultSelected only on payload entries:
        // a cleaning rule with risk "banana" passed the build (audit finding M-).
        var report = Validate(CleanEntry.Replace("\"risk\": \"low\"", "\"risk\": \"banana\""), "cleaning");
        AssertError(report, "risk");
    }

    [Fact]
    public void DefaultSelectedTrue_IsError()
    {
        var report = Validate(Entry.Replace("\"defaultSelected\": false", "\"defaultSelected\": true"));
        AssertError(report, "default-selected");
    }

    [Fact]
    public void IdWithoutThreeSegments_IsError()
    {
        var report = Validate(Entry.Replace("privacy.test.entry", "privacy.test"));
        AssertError(report, "id-format");
    }

    [Fact]
    public void TitleLongerThan120_IsError()
    {
        var report = Validate(Entry.Replace("\"title\": \"Test entry\"", "\"title\": \"" + new string('x', 121) + "\""));
        AssertError(report, "title-length");
    }

    [Fact]
    public void PathsEntryMustBeCategoryCleaning_IsError()
    {
        var entry = CleanEntry.Replace("\"category\": \"cleaning\"", "\"category\": \"privacy\"");
        AssertError(Validate(entry, "privacy"), "category");
    }

    [Fact]
    public void PathsAndPayloadTogether_IsError()
    {
        var entry = CleanEntry.Replace("\"paths\":",
            "\"payload\": [ { \"op\": \"service\", \"name\": \"S\", \"startup\": \"Disabled\" } ],\n  \"paths\":");
        AssertError(Validate(entry, "cleaning"), "both-kinds");
    }

    [Fact]
    public void DwordOutOfRange_IsError()
    {
        var report = Validate(Entry.Replace("\"value\": \"0\"", "\"value\": \"99999999999\""));
        AssertError(report, "registry-range");
    }

    [Fact]
    public void DwordNonInteger_IsError()
    {
        var report = Validate(Entry.Replace("\"value\": \"0\"", "\"value\": \"zero\""));
        AssertError(report, "registry-range");
    }

    [Fact]
    public void RegistryRootOutsideAllowlist_IsError()
    {
        var report = Validate(Entry.Replace("HKCU:\\\\Software\\\\Test", "C:\\\\Windows\\\\x"));
        AssertError(report, "registry-path");
    }

    [Fact]
    public void RegistryPathVariableOutsideAllowlist_IsError()
    {
        var report = Validate(Entry.Replace("HKCU:\\\\Software\\\\Test", "${SYSTEMROOT}\\\\x"));
        AssertError(report, "registry-path");
    }

    [Fact]
    public void CleaningPathTraversal_IsError()
    {
        var entry = CleanEntry.Replace("${LOCALAPPDATA}/Test/Cache", "${LOCALAPPDATA}/Test/../../Cache");
        AssertError(Validate(entry, "cleaning"), "clean-path");
    }

    [Fact]
    public void CleaningPathEightThreeName_IsError()
    {
        var entry = CleanEntry.Replace("${LOCALAPPDATA}/Test/Cache", "${LOCALAPPDATA}/TEST~1/Cache");
        AssertError(Validate(entry, "cleaning"), "clean-path");
    }

    [Fact]
    public void CleaningPathSensitiveLeaf_IsError()
    {
        var entry = CleanEntry.Replace("${LOCALAPPDATA}/Test/Cache", "${LOCALAPPDATA}/Test/Cookies");
        AssertError(Validate(entry, "cleaning"), "clean-sensitive");
    }

    [Fact]
    public void CleaningPathOutsideCleaningArea_IsError()
    {
        var entry = CleanEntry.Replace("${LOCALAPPDATA}/Test/Cache", "${LOCALAPPDATA}/Test/Config");
        AssertError(Validate(entry, "cleaning"), "clean-area");
    }

    [Fact]
    public void CleaningPathWithoutVariable_IsError()
    {
        var entry = CleanEntry.Replace("${LOCALAPPDATA}/Test/Cache", "/Test/Cache");
        AssertError(Validate(entry, "cleaning"), "clean-path-var");
    }

    [Fact]
    public void StarDirectlyUnderVariableRoot_IsError()
    {
        var entry = CleanEntry.Replace("${LOCALAPPDATA}/Test/Cache", "${LOCALAPPDATA}/*/Cache");
        AssertError(Validate(entry, "cleaning"), "clean-star");
    }

    [Fact]
    public void StarMustBeAWholeSegment_IsError()
    {
        var entry = CleanEntry.Replace("${LOCALAPPDATA}/Test/Cache", "${LOCALAPPDATA}/Test/Cache*/x/Cache");
        AssertError(Validate(entry, "cleaning"), "clean-star");
    }

    [Fact]
    public void MissingMinAgeDays_IsError()
    {
        var entry = CleanEntry.Replace(", \"minAgeDays\": 1", "");
        AssertError(Validate(entry, "cleaning"), "min-age");
    }

    [Fact]
    public void MinAgeZero_IsWarningOnly_AndReportStaysOk()
    {
        var report = Validate(CleanEntry.Replace("\"minAgeDays\": 1", "\"minAgeDays\": 0"), "cleaning");
        Assert.True(report.Ok, "warnings must not block the build");
        Assert.Contains(report.Issues, i => !i.IsError && i.Code == "min-age-zero");
    }

    [Fact]
    public void MinAgeZero_RequiresSkipIfRunningJustificationAndConfirmedCacheLeaf()
    {
        // Even with detailed evidence, missing skipIfRunning or non-one-shot cache leaf MUST warn.
        var noGuard = """
            {
              "id": "clean.test.noguard",
              "category": "cleaning",
              "group": "Тест",
              "title": "Test rule",
              "risk": "low",
              "defaultSelected": false,
              "requiresAdmin": false,
              "verification": { "evidence": "Только одноразовый кэш, minAgeDays=0, skipIfRunning", "verifiedAt": "2026-12-18", "references": ["ref"] },
              "paths": [ { "path": "${LOCALAPPDATA}/Test/Cache/Cache_Data", "minAgeDays": 0 } ]
            }
            """;
        Assert.Contains(Validate(noGuard, "cleaning").Issues, i => !i.IsError && i.Code == "min-age-zero");

        var crx = """
            {
              "id": "clean.test.crx",
              "category": "cleaning",
              "group": "Тест",
              "title": "Test rule",
              "risk": "low",
              "defaultSelected": false,
              "requiresAdmin": false,
              "verification": { "evidence": "Только одноразовый кэш, minAgeDays=0, skipIfRunning", "verifiedAt": "2026-12-18", "references": ["ref"] },
              "paths": [ { "path": "${LOCALAPPDATA}/Test/extensions_crx_cache", "minAgeDays": 0 } ],
              "skipIfRunning": [ "chrome.exe" ]
            }
            """;
        Assert.Contains(Validate(crx, "cleaning").Issues, i => !i.IsError && i.Code == "min-age-zero");

        // Real catalogs (disk + embedded) must have 0 unresolved warnings after audit.
        var diskReport = CatalogValidator.ValidateDirectory(CatalogDirectory());
        Assert.True(diskReport.Ok);
        Assert.Equal(0, diskReport.Warnings);

        var embReport = CatalogValidator.ValidateEmbedded();
        Assert.True(embReport.Ok);
        Assert.Equal(0, embReport.Warnings);
    }

    [Fact]
    public void SkipIfRunningMustBeAProcessImageName_IsError()
    {
        var entry = CleanEntry.Replace("\"paths\":", "\"skipIfRunning\": [ \"chrome\" ],\n  \"paths\":");
        AssertError(Validate(entry, "cleaning"), "skip-if-running");
    }

    [Fact]
    public void ApplicabilityBelowWindows10_IsError()
    {
        var entry = Entry.Replace("\"requiresAdmin\": false,",
            "\"requiresAdmin\": false,\n  \"applicability\": { \"minBuild\": 7600 },");
        AssertError(Validate(entry), "applicability");
    }

    [Fact]
    public void ApplicabilityMinAboveMax_IsError()
    {
        var entry = Entry.Replace("\"requiresAdmin\": false,",
            "\"requiresAdmin\": false,\n  \"applicability\": { \"minBuild\": 26100, \"maxBuild\": 19041 },");
        AssertError(Validate(entry), "applicability");
    }

    [Fact]
    public void VerificationDateNotIso_IsError()
    {
        var report = Validate(Entry.Replace("2026-01-01", "soon"));
        AssertError(report, "verification");
    }

    [Fact]
    public void StaleVerification_IsWarningOnly()
    {
        var report = Validate(Entry, today: new DateTime(2029, 1, 1));
        Assert.True(report.Ok);
        Assert.Contains(report.Issues, i => !i.IsError && i.Message.Contains("older than"));
    }

    [Fact]
    public void TaskPathOutsideMicrosoftWindows_IsError()
    {
        var entry = Entry.Replace(
            "{ \"op\": \"registry\", \"path\": \"HKCU:\\\\Software\\\\Test\", \"name\": \"N\", \"type\": \"dword\", \"value\": \"0\" }",
            "{ \"op\": \"task\", \"path\": \"\\\\MyTasks\\\\T\", \"state\": \"Disabled\" }");
        AssertError(Validate(entry), "task-path");
    }

    [Fact]
    public void UnknownOpType_IsError()
    {
        var entry = Entry.Replace("\"op\": \"registry\"", "\"op\": \"telnet\"");
        AssertError(Validate(entry), "op-unknown");
    }

    [Fact]
    public void ServiceWithoutStartupAndWithoutStartNow_IsError()
    {
        var entry = Entry.Replace(
            "{ \"op\": \"registry\", \"path\": \"HKCU:\\\\Software\\\\Test\", \"name\": \"N\", \"type\": \"dword\", \"value\": \"0\" }",
            "{ \"op\": \"service\", \"name\": \"DiagTrack\" }");
        AssertError(Validate(entry), "service-startup");
    }

    [Fact]
    public void AppxWithoutPackage_IsError()
    {
        var entry = Entry.Replace(
            "{ \"op\": \"registry\", \"path\": \"HKCU:\\\\Software\\\\Test\", \"name\": \"N\", \"type\": \"dword\", \"value\": \"0\" }",
            "{ \"op\": \"appx\", \"deprovision\": true }");
        AssertError(Validate(entry), "appx-package");
    }

    [Fact]
    public void OverlayMissingTranslation_IsError()
    {
        const string overlay = "{ \"$schemaVersion\": 1, \"sourceLanguage\": \"ru\", \"groups\": { \"G\": \"G\" }, \"titles\": {} }";
        var report = CatalogValidator.ValidateOverlayText(overlay, "en.json", ["a.b.c"], ["G"]);
        AssertError(report, "overlay-coverage");
    }

    [Fact]
    public void OverlayExtraTranslation_IsError()
    {
        const string overlay = "{ \"$schemaVersion\": 1, \"sourceLanguage\": \"ru\", \"groups\": {}, \"titles\": { \"a.b.c\": \"A\", \"x.y.z\": \"X\" } }";
        var report = CatalogValidator.ValidateOverlayText(overlay, "en.json", ["a.b.c"], []);
        AssertError(report, "overlay-coverage");
    }

    [Fact]
    public void OverlayLeftoverCyrillic_IsError()
    {
        const string overlay = "{ \"$schemaVersion\": 1, \"sourceLanguage\": \"ru\", \"groups\": {}, \"titles\": { \"a.b.c\": \"Кэш\" } }";
        var report = CatalogValidator.ValidateOverlayText(overlay, "en.json", ["a.b.c"], []);
        AssertError(report, "overlay-value");
    }

    [Fact]
    public void OverlayWithoutGroupsSection_IsError()
    {
        const string overlay = "{ \"$schemaVersion\": 1, \"sourceLanguage\": \"ru\", \"titles\": { \"a.b.c\": \"A\" } }";
        var report = CatalogValidator.ValidateOverlayText(overlay, "en.json", ["a.b.c"], []);
        AssertError(report, "overlay-json");
    }

    [Fact]
    public void OverlayWithWrongSourceLanguage_IsError()
    {
        const string overlay = "{ \"$schemaVersion\": 1, \"sourceLanguage\": \"en\", \"groups\": {}, \"titles\": { \"a.b.c\": \"A\" } }";
        var report = CatalogValidator.ValidateOverlayText(overlay, "en.json", ["a.b.c"], []);
        AssertError(report, "overlay-source");
    }

    [Fact]
    public void MissingCatalogFile_IsError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-val-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var report = CatalogValidator.ValidateDirectory(dir);
            Assert.False(report.Ok);
            Assert.Equal(5, report.Issues.Count(i => i.IsError && i.Code == "file-missing"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RiskGrades_SelectAllAndRememberedSelection_ExcludeMediumAndHighRules()
    {
        var allRules = Wc.Core.Clean.CleanRuleStore.LoadEmbedded().Entries;
        Assert.All(allRules, r => Assert.False(r.DefaultSelected));
        Assert.Equal("high", Assert.Single(allRules, r => r.Id == "clean.app.spotify").Risk);
        Assert.Equal("high", Assert.Single(allRules, r => r.Id == "clean.system.recent-docs").Risk);
        Assert.Equal("medium", Assert.Single(allRules, r => r.Id == "clean.app.pnpm").Risk);
        Assert.Equal("medium", Assert.Single(allRules, r => r.Id == "clean.app.cargo").Risk);
        Assert.Equal("medium", Assert.Single(allRules, r => r.Id == "clean.app.gradle").Risk);
        Assert.Equal("medium", Assert.Single(allRules, r => r.Id == "clean.app.nuget").Risk);

        var apps = Wc.Core.Catalog.CatalogStore.LoadEmbedded(Wc.Core.Catalog.EmbeddedCatalog.Apps).Entries;
        Assert.All(apps, a => Assert.True(!a.DefaultSelected && a.Risk is "medium" or "high", $"{a.Id} should be defaultSelected=false and >= medium"));

        var bulk = Wc.App.MainForm.SelectBulkCleanRuleIds(allRules);
        Assert.NotEmpty(bulk);
        Assert.DoesNotContain("clean.app.spotify", bulk);
        Assert.DoesNotContain("clean.system.recent-docs", bulk);
        Assert.DoesNotContain("clean.app.pnpm", bulk);
        Assert.DoesNotContain("clean.app.cargo", bulk);
        Assert.All(bulk, id => Assert.Equal("low", Assert.Single(allRules, r => r.Id == id).Risk));

        var remembered = Wc.App.MainForm.FilterRememberedCleanRuleIds(
            ["clean.system.user-temp", "clean.app.pnpm", "clean.app.spotify", "clean.system.recent-docs"],
            allRules);
        Assert.Equal(["clean.system.user-temp"], remembered);

        var elevated = Wc.App.MainForm.GetElevatedRiskCleanRules(
            ["clean.system.user-temp", "clean.app.pnpm", "clean.app.spotify"], allRules);
        Assert.Equal(2, elevated.Length);
        var warning = Wc.App.MainForm.FormatElevatedRiskCleanWarning(elevated, permanent: true);
        Assert.Contains("Spotify", warning);
        Assert.Contains("pnpm", warning);
        Assert.Contains("точка восстановления эти файлы не вернёт", warning);
    }
}
