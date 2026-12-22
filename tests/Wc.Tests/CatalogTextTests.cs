using System.Text.RegularExpressions;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Localization;
using Xunit;

namespace Wc.Tests;

/// <summary>P2-1: catalog data as the user reads it. The catalogs stay Russian (ids are the
/// identity, build.ps1 validates them), and catalog/i18n/en.json only supplies display text.
/// These tests guard completeness (every id and group translated), the fallback to Russian
/// and the rule that code compares DATA keys, never displayed names.</summary>
public sealed class CatalogTextTests
{
    private static void RussianUi()
    {
        Loc.SetLanguage(UiLanguage.Russian);
        CatalogText.Reload();
    }

    private static void EnglishUi()
    {
        Loc.SetLanguage(UiLanguage.English);
        CatalogText.Reload();
    }

    private static List<string> CatalogIds()
    {
        var ids = new List<string>();
        ids.AddRange(CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy).Entries.Select(e => e.Id));
        ids.AddRange(CleanRuleStore.LoadEmbedded().Entries.Select(e => e.Id));
        ids.AddRange(CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps).Entries.Select(e => e.Id));
        return ids;
    }

    [Fact]
    public void Overlay_IsEmbedded_Parses_AndIsTheRussianSourceTranslated()
    {
        CatalogText.Reload();
        Assert.Null(CatalogText.LoadError);
        var doc = CatalogText.Document;
        Assert.NotNull(doc);
        Assert.Equal(1, doc!.SchemaVersion);
        Assert.Equal("ru", doc.SourceLanguage);
        Assert.NotEmpty(doc.Titles);
        Assert.NotEmpty(doc.Groups);
    }

    [Fact]
    public void Overlay_TranslatesEveryEntryOfEveryCatalog_AndNothingElse()
    {
        CatalogText.Reload();
        var doc = CatalogText.Document!;
        var ids = CatalogIds();
        Assert.Equal(ids.Count, doc.Titles.Count);
        Assert.DoesNotContain(ids, id => !doc.Titles.ContainsKey(id));
        Assert.DoesNotContain(doc.Titles.Keys, id => !ids.Contains(id));
    }

    [Fact]
    public void Overlay_TranslatesEveryCleaningGroup_AndNothingElse()
    {
        CatalogText.Reload();
        var doc = CatalogText.Document!;
        var groups = CleanRuleStore.LoadEmbedded().Entries
            .Select(e => e.Group)
            .Concat(CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy).Entries.Select(e => e.Group))
            .Where(g => !string.IsNullOrEmpty(g))
            .Select(g => g!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(groups.Count, doc.Groups.Count);
        Assert.DoesNotContain(groups, g => !doc.Groups.ContainsKey(g));
        Assert.DoesNotContain(doc.Groups.Keys, g => !groups.Contains(g));
    }

    [Fact]
    public void Overlay_LeavesNoCyrillicAndNoPaddedValues()
    {
        CatalogText.Reload();
        var doc = CatalogText.Document!;
        var cyrillic = new Regex("[А-Яа-яЁё]", RegexOptions.CultureInvariant);
        foreach (var (key, value) in doc.Titles.Concat(doc.Groups))
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"empty translation: {key}");
            Assert.Equal(value, value.Trim());
            Assert.False(cyrillic.IsMatch(value), $"untranslated (Cyrillic) value for {key}: {value}");
        }
    }

    [Fact]
    public void Title_InEnglish_ComesFromTheOverlay_ForBothCatalogKinds()
    {
        EnglishUi();
        try
        {
            var entry = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy).Entries.First(e => e.Id == "privacy.telemetry.diagtrack");
            var doc = CatalogText.Document!;
            Assert.Equal(doc.Titles[entry.Id], CatalogText.Title(entry));
            Assert.Equal(doc.Titles[entry.Id], CatalogText.Title(entry.Id, entry.Title));

            var rule = CleanRuleStore.LoadEmbedded().Entries.First(e => e.Id == "clean.system.user-temp");
            Assert.Equal(doc.Titles[rule.Id], CatalogText.Title(rule));
        }
        finally
        {
            RussianUi();
        }
    }

    [Fact]
    public void Title_InRussian_ReturnsTheCatalogTextItself()
    {
        RussianUi();
        var entry = CleanRuleStore.LoadEmbedded().Entries.First(e => e.Id == "clean.system.user-temp");
        Assert.Equal(entry.Title, CatalogText.Title(entry));
        Assert.Equal("Русский заголовок", CatalogText.Title("no.such.rule", "Русский заголовок"));
    }

    [Fact]
    public void Title_UnknownId_FallsBackToTheCatalogText_EvenInEnglish()
    {
        EnglishUi();
        try
        {
            Assert.Equal("Русский заголовок", CatalogText.Title("no.such.rule", "Русский заголовок"));
        }
        finally
        {
            RussianUi();
        }
    }

    [Fact]
    public void Group_TranslatesKnownGroups_AndPassesUnknownOnesThrough()
    {
        EnglishUi();
        try
        {
            Assert.Equal("System maintenance", CatalogText.Group(CatalogText.MaintenanceGroup));
            Assert.Equal("", CatalogText.Group(null));
            Assert.Equal("", CatalogText.Group(""));
            Assert.Equal("Неизвестная группа", CatalogText.Group("Неизвестная группа"));
        }
        finally
        {
            RussianUi();
        }
        Assert.Equal(CatalogText.MaintenanceGroup, CatalogText.Group(CatalogText.MaintenanceGroup));
    }

    /// <summary>The maintenance action selects its rules by the DATA group key. If code ever
    /// compared the displayed name, the button would silently do nothing in English.</summary>
    [Fact]
    public void MaintenanceGroup_IsComparedByDataKey_NotByDisplayedName()
    {
        EnglishUi();
        try
        {
            Assert.True(CatalogText.IsMaintenanceGroup(CatalogText.MaintenanceGroup));
            Assert.False(CatalogText.IsMaintenanceGroup("System maintenance"));
            Assert.Contains(CleanRuleStore.LoadEmbedded().Entries,
                e => CatalogText.IsMaintenanceGroup(e.Group) && e.Id != "clean.system.recent-docs");
        }
        finally
        {
            RussianUi();
        }
    }

    [Fact]
    public void CleanPlanView_GroupsAndFilterUseTheLocalizedRuleName()
    {
        EnglishUi();
        try
        {
            var rule = CleanRuleStore.LoadEmbedded().Entries.First(e => e.Id == "clean.system.user-temp");
            var items = new List<CleanItem>
            {
                new("id1", rule.Id, rule.Title, @"C:\Users\u\AppData\Local\Temp\a.tmp", 10, DateTime.UnixEpoch),
            };
            var english = CatalogText.Document!.Titles[rule.Id];
            var group = Assert.Single(CleanPlanView.Groups(items));
            // The view keeps the stored (source) title; display translates by rule id, which is
            // why sorting and the dialog both go through CatalogText.
            Assert.Equal(rule.Title, group.Title);
            Assert.Equal(english, CatalogText.Title(group.RuleId, group.Title));
            Assert.Single(CleanPlanView.Filter(items, null, english));
            Assert.Single(CleanPlanView.Filter(items, null, rule.Title)); // stored title still matches
        }
        finally
        {
            RussianUi();
        }
    }

    [Fact]
    public void Parse_RejectsDuplicateKeys()
    {
        const string json = "{\"$schemaVersion\":1,\"sourceLanguage\":\"ru\",\"groups\":{},\"titles\":{\"a\":\"A\",\"a\":\"B\"}}";
        Assert.Null(CatalogText.Parse(json, out var error));
        Assert.Contains("duplicate key", error);
    }

    [Fact]
    public void Parse_RejectsUnknownFields_EmptyValues_AndWrongSchema()
    {
        Assert.Null(CatalogText.Parse("{\"$schemaVersion\":1,\"sourceLanguage\":\"ru\",\"groups\":{},\"titles\":{},\"extra\":1}", out var unknown));
        Assert.NotNull(unknown);

        Assert.Null(CatalogText.Parse("{\"$schemaVersion\":1,\"sourceLanguage\":\"ru\",\"groups\":{},\"titles\":{\"a\":\" \"}}", out var empty));
        Assert.Contains("empty value", empty);

        Assert.Null(CatalogText.Parse("{\"$schemaVersion\":2,\"sourceLanguage\":\"ru\",\"groups\":{},\"titles\":{}}", out var schema));
        Assert.Contains("schema version", schema);

        Assert.Null(CatalogText.Parse("{\"$schemaVersion\":1,\"sourceLanguage\":\"ru\",\"groups\":[],\"titles\":{}}", out var notObject));
        Assert.Contains("not an object", notObject);
    }

    /// <summary>An agent started from a UI forced to another language must render names in the
    /// same language, so the language travels on the command line.</summary>
    [Fact]
    public void BrokerArguments_CarryTheInterfaceLanguage()
    {
        var args = BrokerJobRunner.BuildArguments(@"C:\s", new string('A', 64), language: "en");
        Assert.StartsWith("--agent", args);
        Assert.Contains("--lang en", args);
        Assert.Contains("--lang ru", BrokerJobRunner.BuildArguments(@"C:\s", new string('A', 64), language: "ru"));
    }
}
