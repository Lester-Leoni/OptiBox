using System.Globalization;
using System.Text.RegularExpressions;
using Wc.Core.Localization;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Xunit;

namespace Wc.Tests;

/// <summary>P1-8: English localization. Russian stays the source language - every literal in the
/// code is Russian and English comes only from a lookup table, so a missing line degrades to
/// Russian (never to an empty label) and is recorded in <see cref="Loc.Missing"/>.
/// These tests guard the table and the formatting rules, not the wording.</summary>
public sealed class LocalizationTests
{
    /// <summary>Collections run sequentially (see AssemblyInfo.cs): Loc is process-wide state,
    /// so every test that switches the language switches it back.</summary>
    private static void Reset() => Loc.SetLanguage(UiLanguage.Russian);

    [Theory]
    [InlineData("en", UiLanguage.English)]
    [InlineData("EN", UiLanguage.English)]
    [InlineData(" eng ", UiLanguage.English)]
    [InlineData("English", UiLanguage.English)]
    [InlineData("ru", UiLanguage.Russian)]
    [InlineData("", UiLanguage.Russian)]
    [InlineData("de", UiLanguage.Russian)]
    [InlineData(null, UiLanguage.Russian)]
    public void Parse_AcceptsTheDocumentedCodes_AndFallsBackToRussian(string? code, UiLanguage expected) =>
        Assert.Equal(expected, Loc.Parse(code));

    [Fact]
    public void Code_AndName_RoundTrip_AndEachNameIsWrittenInItsOwnLanguage()
    {
        Assert.Equal("ru", Loc.Code(UiLanguage.Russian));
        Assert.Equal("en", Loc.Code(UiLanguage.English));
        Assert.Equal(UiLanguage.Russian, Loc.Parse(Loc.Code(UiLanguage.Russian)));
        Assert.Equal(UiLanguage.English, Loc.Parse(Loc.Code(UiLanguage.English)));
        // a language picker must show every language in that language
        Assert.Equal("Русский", Loc.Name(UiLanguage.Russian));
        Assert.Equal("English", Loc.Name(UiLanguage.English));
    }

    [Fact]
    public void Tr_InRussian_ReturnsTheSourceTextUnchanged()
    {
        Reset();
        Assert.Equal("НАСТРОЙКИ", Loc.Tr("НАСТРОЙКИ"));
        Assert.Equal("{0} из {1}", Loc.Tr("{0} из {1}"));
    }

    [Fact]
    public void Tr_InEnglish_TranslatesKnownText()
    {
        Loc.SetLanguage(UiLanguage.English);
        try
        {
            Assert.Equal("SETTINGS", Loc.Tr("НАСТРОЙКИ"));
            Assert.Equal("DASHBOARD", Loc.Tr("ДАШБОРД"));
            Assert.Equal("{0} of {1}", Loc.Tr("{0} из {1}"));
        }
        finally
        {
            Reset();
        }
    }

    [Fact]
    public void Tr_UnknownText_FallsBackToRussian_AndIsRecorded()
    {
        Loc.SetLanguage(UiLanguage.English);
        try
        {
            const string unknown = "текст, которого нет в таблице 12345";
            Assert.Equal(unknown, Loc.Tr(unknown));
            Assert.Contains(unknown, Loc.Missing);
        }
        finally
        {
            Reset();
        }
    }

    [Fact]
    public void TranslateFor_IsPure_SoAProbeDoesNotTouchTheUi()
    {
        Reset();
        const string unknown = "ещё один непереведённый текст 67890";
        Assert.Equal(unknown, Loc.TranslateFor(UiLanguage.Russian, unknown));
        Assert.Equal(unknown, Loc.TranslateFor(UiLanguage.English, unknown));
        Assert.Equal("SETTINGS", Loc.TranslateFor(UiLanguage.English, "НАСТРОЙКИ"));
        Assert.Equal("НАСТРОЙКИ", Loc.TranslateFor(UiLanguage.Russian, "НАСТРОЙКИ"));
        Assert.DoesNotContain(unknown, Loc.Missing);
    }

    [Fact]
    public void Tr_Interpolated_SeparatesTemplateFromValues_SoWordOrderIsFree()
    {
        Loc.SetLanguage(UiLanguage.English);
        try
        {
            var applied = 3;
            var total = 7;
            Assert.Equal("3 of 7", Loc.Tr($"{applied} из {total}"));

            var name = "LTSC";
            Assert.Equal("Windows: build LTSC", Loc.Tr($"Windows: сборка {name}"));
        }
        finally
        {
            Reset();
        }
    }

    /// <summary>The dashboard footer is the hardest real case: three holes, one of them a ternary
    /// whose Russian literals are data for the hole and are localized separately.</summary>
    [Fact]
    public void Tr_Interpolated_WithTernaryAndFormat_IsTranslated()
    {
        var probe = new LocalizedText(80, 3);
        probe.AppendLiteral("сборка Windows ");
        probe.AppendFormatted(26300);
        probe.AppendLiteral("\nправа админа: ");
        probe.AppendFormatted(false ? "есть" : "нет (нормально)");
        probe.AppendLiteral("\nобновлено ");
        probe.AppendFormatted(new DateTime(2026, 11, 28, 17, 17, 59, DateTimeKind.Local), "HH:mm:ss");

        Assert.True(EnStrings.Map.ContainsKey(probe.Template),
            "missing template: " + probe.Template.Replace("\n", "\\n"));

        var rendered = probe.RenderIn(UiLanguage.English);
        Assert.StartsWith("Windows build 26300", rendered, StringComparison.Ordinal);
        Assert.Contains("admin rights: нет (нормально)", rendered);
        Assert.Contains("updated 17:17:59", rendered);
        Assert.DoesNotContain("сборка", rendered);

        var russian = probe.RenderIn(UiLanguage.Russian);
        Assert.StartsWith("сборка Windows 26300", russian, StringComparison.Ordinal);
    }

    /// <summary>Numbers follow the text, not the OS locale: a Russian window keeps its comma,
    /// while the English one must not inherit it.</summary>
    [Fact]
    public void Render_UsesTheCultureOfTheLanguage_NotTheOsLocale()
    {
        Loc.SetLanguage(UiLanguage.English);
        try
        {
            Assert.Equal("1.5 GB", Loc.Tr($"{1.5:F1} ГБ"));
            Assert.Equal("1.50 GB", ByteSize.Format(1610612736));
            Assert.Equal("2 KB", ByteSize.Format(2048));
        }
        finally
        {
            Reset();
        }

        Assert.Equal("1,5 ГБ", Loc.Tr($"{1.5:F1} ГБ"));
        Assert.Equal("1,50 ГБ", ByteSize.Format(1610612736));
    }

    [Fact]
    public void Render_KeepsAlignmentAndFormat()
    {
        var text = new LocalizedText(64, 2);
        text.AppendLiteral("freed ");
        text.AppendFormatted(12, 6);
        text.AppendLiteral(" / ");
        text.AppendFormatted(12.34, -8, "F1");
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal("freed     12 / 12.3    ", text.RenderIn(UiLanguage.English));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Fact]
    public void Render_WithANullValue_DoesNotThrow_AndShowsNothing()
    {
        Loc.SetLanguage(UiLanguage.English);
        try
        {
            // a hole with a null value renders as nothing - but the template is still translated
            string? nothing = null;
            Assert.Equal("   [REFUSED] ", Loc.Tr($"   [ОТКАЗ] {nothing}"));

            var probe = new LocalizedText(32, 1);
            probe.AppendLiteral("q: ");
            probe.AppendFormatted(nothing);
            Assert.Equal("q: ", probe.RenderIn(UiLanguage.English));
        }
        finally
        {
            Reset();
        }
    }

    [Fact]
    public void Map_HasNoDuplicateKeys()
    {
        Assert.Empty(EnStrings.Duplicates);
    }

    [Fact]
    public void Map_HasExpectedMinimumInventory()
    {
        // the table was built from every literal in src/ (504 keys); a big drop means the
        // extraction or the merge broke, not that the UI shrank
        Assert.True(EnStrings.Count >= 500, "only " + EnStrings.Count + " templates translated");
    }

    /// <summary>Placeholders must survive translation: a lost {0} throws at render time or shows
    /// the wrong number.</summary>
    [Fact]
    public void Map_EveryPlaceholderSurvivesTranslation()
    {
        var problems = new List<string>();
        foreach (var (ru, en) in EnStrings.Map)
        {
            var ruSlots = Slots(ru);
            var enSlots = Slots(en);
            if (!ruSlots.SequenceEqual(enSlots))
                problems.Add("[" + ruSlots + "] vs [" + enSlots + "]: " + ru);
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems.Take(20)));
    }

    /// <summary>Indexes plus format specifier (alignment may legitimately differ by language).</summary>
    private static List<string> Slots(string template) =>
        Regex.Matches(template, @"\{(\d+)(?:,-?\d+)?(?::([^}]*))?\}")
            .Select(m => m.Groups[1].Value + (m.Groups[2].Success ? ":" + m.Groups[2].Value : string.Empty))
            .ToList();

    [Fact]
    public void Map_NoEnglishValueContainsCyrillic()
    {
        // the only allowed exception is the quarantine readme file name, which exists on disk
        var allowed = Wc.Core.Journal.JournalRepair.ReadmeName;
        var problems = EnStrings.Map
            .Where(p => Regex.IsMatch(p.Value.Replace(allowed, string.Empty), "[\u0400-\u04FF]"))
            .Select(p => p.Key)
            .Take(20)
            .ToList();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("EN", "en")]
    [InlineData("English", "en")]
    [InlineData("ru", "ru")]
    [InlineData("de", "ru")]
    [InlineData("", "ru")]
    [InlineData(null, "ru")]
    public void Settings_LanguageIsClampedToKnownCodes(string? stored, string expected) =>
        Assert.Equal(expected, new AppSettings { Language = stored! }.Normalized().Language);

    [Fact]
    public void Settings_JsonRoundTrip_KeepsTheLanguage()
    {
        var root = Path.Combine(Path.GetTempPath(), "wc-p18-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            SettingsStore.Save(new AppSettings { Language = "en" }, root);
            Assert.Equal("en", SettingsStore.Load(root).Language);
            Assert.Contains("\"language\": \"en\"", File.ReadAllText(SettingsStore.FilePath(root)));

            SettingsStore.Save(new AppSettings { Language = "klingon" }, root);
            Assert.Equal("ru", SettingsStore.Load(root).Language);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }
}
