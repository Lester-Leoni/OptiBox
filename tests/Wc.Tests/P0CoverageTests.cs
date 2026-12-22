using Wc.Core;
using Wc.Core.Clean;
using Wc.Core.Journal;
using Wc.Core.Settings;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

/// <summary>P0 self-sufficiency batch: local settings (keep-list), the self-check report
/// and the guarantee that the keep-list reaches the scan the user is shown.</summary>
public sealed class P0CoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wc-p0-" + Guid.NewGuid().ToString("N"));

    public P0CoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* cleanup */ }
    }

    [Fact]
    public void Settings_RoundTrip_NormalizesPathsAndRuleIds()
    {
        var keep = "C:" + (char)92 + "Keep";
        var cache = "D:" + (char)92 + "Cache";
        SettingsStore.Save(new AppSettings
        {
            Exclusions = [keep + (char)92, keep.ToLowerInvariant(), "   ", cache],
            PermanentDeleteByDefault = true,
            RememberedCleanRules = ["clean.browser.chrome", "clean.browser.chrome", ""],
        }, _root);

        Assert.True(File.Exists(SettingsStore.FilePath(_root)));
        var loaded = SettingsStore.Load(_root);
        Assert.Equal([keep, cache], loaded.Exclusions);
        Assert.True(loaded.PermanentDeleteByDefault);
        Assert.Equal(["clean.browser.chrome"], loaded.RememberedCleanRules);
    }

    [Fact]
    public void Settings_CorruptFile_FallsBackToDefaults_AndKeepsBrokenCopy()
    {
        File.WriteAllText(SettingsStore.FilePath(_root), "{ this is not json");

        var loaded = SettingsStore.Load(_root);

        Assert.Empty(loaded.Exclusions);
        Assert.False(loaded.PermanentDeleteByDefault);
        Assert.True(File.Exists(SettingsStore.FilePath(_root) + ".broken"));
    }

    [Fact]
    public void Analyze_HonoursKeepList_SoKeptFilesNeverAppearInThePlan()
    {
        var cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        var file = Path.Combine(cache, "old.txt");
        File.WriteAllText(file, new string('x', 42));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        var rule = new CleanRule
        {
            Id = "clean.test.keep-list",
            Title = "test",
            Paths = [new CleanPath { Path = cache, MinAgeDays = 1 }],
        };
        var engine = new CleanEngine();

        Assert.Single(engine.Analyze([rule]).Items);
        Assert.Empty(engine.Analyze([rule], [cache]).Items);
    }

    [Fact]
    public void SelfCheck_SeesPendingEntries_AndUnreadableSessionFiles()
    {
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var mac = JournalMac.ForKey(key);
        var journal = new RevertJournal(WcPaths.JournalDir(_root), mac, Path.Combine(_root, "index.json"));
        journal.StartSession();
        journal.RecordPending("registry", "HKCU:Test", "{}", "тест незавершённой записи");
        // a forged/corrupted file is never silently ignored
        File.WriteAllText(Path.Combine(WcPaths.JournalDir(_root), $"session-{Guid.NewGuid():N}.wcj"), "garbage");

        var report = SelfCheck.Collect(_root, includeRestorePoints: false, logLines: 0, journalMac: mac);

        Assert.Equal(1, report.Journal.Sessions);
        Assert.Equal(1, report.Journal.PendingEntries);
        Assert.Equal(1, report.Journal.UnreadableFiles);
        Assert.Contains(report.Journal.Notes, n => n.Contains("незавершённ", StringComparison.Ordinal));
        Assert.Contains("самодиагностика", report.ToPlainText(), StringComparison.Ordinal);
    }

    [Fact]
    public void SelfCheck_TextCarriesVersionAndDataRoot()
    {
        var report = SelfCheck.Collect(_root, includeRestorePoints: false, logLines: 0);
        var text = report.ToPlainText();

        Assert.False(string.IsNullOrWhiteSpace(report.Version));
        Assert.Contains(report.Version, text, StringComparison.Ordinal);
        Assert.Contains(_root, text, StringComparison.Ordinal);
        Assert.Contains("каталоги:", text, StringComparison.Ordinal);
        Assert.True(report.PrivacyEntries > 0 && report.CleaningRules > 0 && report.AppEntries > 0);
    }
}
