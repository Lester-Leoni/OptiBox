using System.Text;
using System.Text.Json;
using Wc.Core.Localization;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

public sealed class CloudFootprintAndLanguageTemplateTests
{
    private const int Reparse = CloudFootprintAnalyzer.FileAttributeReparsePoint;
    private const int Offline = CloudFootprintAnalyzer.FileAttributeOffline;
    private const int RecallOpen = CloudFootprintAnalyzer.FileAttributeRecallOnOpen;
    private const int RecallData = CloudFootprintAnalyzer.FileAttributeRecallOnDataAccess;

    [Fact]
    public void ClassifyCloudFile_OrdinaryFile_OutsideIsNormalInsideIsLocal()
    {
        Assert.Equal(CloudFileCategory.Normal, CloudFootprintAnalyzer.ClassifyCloudFile(0x80, insideSyncRoot: false));
        Assert.Equal(CloudFileCategory.LocalCloudFile, CloudFootprintAnalyzer.ClassifyCloudFile(0x20, insideSyncRoot: true));
    }

    [Fact]
    public void ClassifyCloudFile_ReparseWithoutRecall_OutsideUnknownInsideLocal()
    {
        Assert.Equal(CloudFileCategory.UnknownReparse, CloudFootprintAnalyzer.ClassifyCloudFile(Reparse));
        Assert.Equal(CloudFileCategory.LocalCloudFile, CloudFootprintAnalyzer.ClassifyCloudFile(Reparse, insideSyncRoot: true));
    }

    [Theory]
    [InlineData(Reparse | RecallData)]
    [InlineData(Reparse | RecallOpen)]
    [InlineData(Reparse | RecallOpen | RecallData)]
    public void ClassifyCloudFile_RecallBits_AreCloudPlaceholders(int raw)
    {
        Assert.Equal(CloudFileCategory.CloudPlaceholder, CloudFootprintAnalyzer.ClassifyCloudFile(raw, insideSyncRoot: true));
        Assert.Equal(CloudFileCategory.CloudPlaceholder, CloudFootprintAnalyzer.ClassifyCloudFile(raw, insideSyncRoot: false));
    }

    [Fact]
    public void ClassifyCloudFile_OfflineBit_TakesPrecedenceOverReparse()
    {
        Assert.Equal(CloudFileCategory.OfflineAttribute, CloudFootprintAnalyzer.ClassifyCloudFile(Offline | Reparse | RecallData, insideSyncRoot: true));
        Assert.False(CloudFootprintAnalyzer.IsLocalAvailableCategory(CloudFileCategory.OfflineAttribute));
        Assert.False(CloudFootprintAnalyzer.IsLocalAvailableCategory(CloudFileCategory.CloudPlaceholder));
        Assert.True(CloudFootprintAnalyzer.IsLocalAvailableCategory(CloudFileCategory.LocalCloudFile));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Users\user")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\Cloud")]
    [InlineData(@"\\server\share\OneDrive")]
    [InlineData(@"relative\OneDrive")]
    [InlineData(@"C:\Users\user\..\Windows\Cloud")]
    [InlineData("")]
    [InlineData(null)]
    public void IsValidSyncRootPath_RejectsDangerousOrMalformedRoots(string? candidate)
    {
        Assert.False(CloudFootprintAnalyzer.IsValidSyncRootPath(candidate, directoryExists: _ => true,
            windowsDir: @"C:\Windows", userProfile: @"C:\Users\user"));
    }

    [Fact]
    public void IsValidSyncRootPath_AcceptsSyncSubfolder_AndHonoursDirectoryExistsSeam()
    {
        Assert.True(CloudFootprintAnalyzer.IsValidSyncRootPath(@"C:\Users\user\OneDrive", directoryExists: _ => true,
            windowsDir: @"C:\Windows", userProfile: @"C:\Users\user"));
        Assert.False(CloudFootprintAnalyzer.IsValidSyncRootPath(@"C:\Users\user\OneDrive", directoryExists: _ => false,
            windowsDir: @"C:\Windows", userProfile: @"C:\Users\user"));
    }

    [Fact]
    public void WalkModel_NeverEntersReparseDirectories_AndCountsCloudVsLocalSeparately()
    {
        var linkTargetChild = new CloudTreeNode("secret.txt", false, 0x20, 999_999);
        var reparseDir = new CloudTreeNode("link-dir", true, Reparse, 0, new[] { linkTargetChild });
        var placeholder = new CloudTreeNode("cloud.bin", false, Reparse | RecallData, 5_000);
        var offline = new CloudTreeNode("off.bin", false, Offline, 3_000);
        var local = new CloudTreeNode("local.txt", false, 0x20, 1_000);
        var root = new CloudTreeNode("root", true, 0x10, 0, new CloudTreeNode[] { reparseDir, placeholder, offline, local });

        var stats = CloudFootprintAnalyzer.WalkModel(root);
        Assert.Equal(3, stats.FilesVisited);
        Assert.Equal(1, stats.LocalFiles);
        Assert.Equal(1_000, stats.LocalAvailableBytes);
        Assert.Equal(2, stats.CloudOnlyFiles);
        Assert.Equal(8_000, stats.CloudOnlyBytes);
        Assert.False(stats.DepthCapped);
    }

    [Fact]
    public void WalkModel_DepthLimit_SetsDepthCappedAndDoesNotDescendFurther()
    {
        var leafFile = new CloudTreeNode("deep.txt", false, 0x20, 777);
        var level2 = new CloudTreeNode("l2", true, 0x10, 0, new CloudTreeNode[] { leafFile });
        var level1 = new CloudTreeNode("l1", true, 0x10, 0, new CloudTreeNode[] { level2 });
        var root = new CloudTreeNode("root", true, 0x10, 0, new CloudTreeNode[] { level1 });

        var stats = CloudFootprintAnalyzer.WalkModel(root, maxDepth: 1);
        Assert.True(stats.DepthCapped);
        Assert.Equal(0, stats.FilesVisited); // file lives at depth 3, below maxDepth=1
    }

    [Fact]
    public void WalkModel_PreCancelledToken_ThrowsOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var root = new CloudTreeNode("root", true, 0x10, 0, new CloudTreeNode[] { new("a.txt", false, 0x20, 10) });
        Assert.Throws<OperationCanceledException>(() => CloudFootprintAnalyzer.WalkModel(root, ct: cts.Token));
    }

    [Fact]
    public void WalkModel_FileCap_StopsCountingAndSetsFlag()
    {
        var children = Enumerable.Range(0, 5).Select(i => new CloudTreeNode($"f{i}.txt", false, 0x20, 100)).ToArray();
        var root = new CloudTreeNode("root", true, 0x10, 0, children);
        var stats = CloudFootprintAnalyzer.WalkModel(root, maxDepth: 4, maxFiles: 2);
        Assert.True(stats.FileCapReached);
        Assert.Equal(2, stats.FilesVisited);
        Assert.Equal(200, stats.LocalAvailableBytes);
    }

    [Fact]
    public void ScanSyncRoot_RejectsUnsafeRootsBeforeTouchingDisk()
    {
        Assert.Throws<ArgumentException>(() => CloudFootprintAnalyzer.ScanSyncRoot(@"C:\"));
        Assert.Throws<ArgumentException>(() => CloudFootprintAnalyzer.ScanSyncRoot(@"\\server\share"));
    }

    [Fact]
    public void BuildTranslationTemplate_RoundTripsWithZeroIssues_AndDoesNotMutateRegistry()
    {
        var allBefore = LanguagePacks.All.Count;
        Assert.False(LanguagePacks.TryGet("zztpl", out _));

        var json = LanguagePacks.BuildTranslationTemplate("en", "zztpl");
        Assert.True(Encoding.UTF8.GetByteCount(json) <= LanguagePacks.MaxPackFileBytes);

        Assert.True(LanguagePacks.TryParsePackJson(json, out var pack, out var issues), string.Join("; ", issues));
        Assert.NotNull(pack);
        Assert.Equal("zztpl", pack!.Code);
        Assert.Empty(LanguagePacks.Validate(pack, v => v.Contains(Wc.Core.Journal.JournalRepair.ReadmeName, StringComparison.Ordinal)));
        Assert.Empty(LanguagePacks.ValidatePackForInstall(pack));
        var cov = LanguagePacks.CoverageOf(pack);
        Assert.Equal(cov.TotalSourceKeys, cov.CoveredKeys);
        Assert.False(LanguagePacks.TryGet("zztpl", out _));
        Assert.Equal(allBefore, LanguagePacks.All.Count);
    }

    [Fact]
    public void TryParsePackJson_RejectsPlaceholderMismatch_CyrillicValue_BadCodeAndUnknownFields()
    {
        // Broken placeholder pair (missing {0} in value)
        var brokenSlot = JsonSerializer.Serialize(new { code = "de", displayName = "Deutsch", version = 1, map = new Dictionary<string, string> { ["Открыто: {0}"] = "Geöffnet" } });
        Assert.False(LanguagePacks.TryParsePackJson(brokenSlot, out _, out var slotIssues));
        Assert.Contains(slotIssues, i => i.Contains("placeholder", StringComparison.OrdinalIgnoreCase));

        // Cyrillic value in non-Russian pack
        var cyr = JsonSerializer.Serialize(new { code = "de", displayName = "Deutsch", version = 1, map = new Dictionary<string, string> { ["Привет"] = "Привет мир" } });
        Assert.False(LanguagePacks.TryParsePackJson(cyr, out _, out var cyrIssues));
        Assert.NotEmpty(cyrIssues);

        // Bad code characters
        var badCode = JsonSerializer.Serialize(new { code = "de_DE!", displayName = "X", version = 1, map = new Dictionary<string, string> { ["Hello"] = "Hallo" } });
        Assert.False(LanguagePacks.TryParsePackJson(badCode, out _, out _));

        // Unmapped member is rejected by Disallow
        var extra = "{\"code\":\"de\",\"displayName\":\"Deutsch\",\"version\":1,\"map\":{},\"evil\":1}";
        Assert.False(LanguagePacks.TryParsePackJson(extra, out _, out _));
    }

    [Fact]
    public void ValidatePackForInstall_RejectsEnglishReplacement()
    {
        var pack = new LanguagePack("en", "Fake English", 1, new Dictionary<string, string> { ["a"] = "b" });
        var issues = LanguagePacks.ValidatePackForInstall(pack);
        Assert.Contains(issues, i => i.Contains("'en'", StringComparison.Ordinal));
    }

    [Fact]
    public void PackJsonAndFileLimit_TwoMegabytesAreEnforced()
    {
        var hugeJson = "{\"code\":\"de\",\"displayName\":\"" + new string('a', (int)LanguagePacks.MaxPackFileBytes + 16) + "\",\"version\":1,\"map\":{}}";
        Assert.False(LanguagePacks.TryParsePackJson(hugeJson, out _, out var sizeIssues));
        Assert.Contains(sizeIssues, i => i.Contains("2 МБ", StringComparison.Ordinal));

        var dir = Path.Combine(Path.GetTempPath(), "wc-s10-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bigFile = Path.Combine(dir, "big.json");
            using (var fs = new FileStream(bigFile, FileMode.CreateNew, FileAccess.Write))
            {
                fs.SetLength(LanguagePacks.MaxPackFileBytes + 1);
            }
            Assert.False(LanguagePacks.TryLoadPackFile(bigFile, out _, out _));

            var goodJson = LanguagePacks.BuildTranslationTemplate("en", "zzfile");
            var goodFile = Path.Combine(dir, "good.json");
            File.WriteAllText(goodFile, goodJson, new UTF8Encoding(false));
            Assert.True(LanguagePacks.TryLoadPackFile(goodFile, out var loaded, out var okIssues), string.Join("; ", okIssues));
            Assert.NotNull(loaded);
            Assert.Equal("zzfile", loaded!.Code);

            var cov = LanguagePacks.CoverageOf(loaded);
            Assert.Equal(cov.TotalSourceKeys, cov.CoveredKeys);
            Assert.Equal(0, cov.MissingKeyCount);

            // Directory path and relative path are rejected cleanly without throwing
            Assert.False(LanguagePacks.TryLoadPackFile(dir, out _, out _));
            Assert.False(LanguagePacks.TryLoadPackFile("relative.json", out _, out _));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
