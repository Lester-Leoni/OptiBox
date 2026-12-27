using System.Text.Json;
using System.Xml.Linq;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Status;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

public sealed class FeaturePackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "optibox-fpack-" + Guid.NewGuid().ToString("N"));

    public FeaturePackTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void F1_PrivacyChangePreview_FormatsRegistryAndServiceOps()
    {
        var entry = new CatalogEntry
        {
            Id = "privacy.test",
            Title = "Test",
            Payload =
            [
                new CatalogOp { Op = "registry", Path = @"HKLM:\SOFTWARE\Test", Name = "Flag", Type = "DWORD", Value = "0" },
                new CatalogOp { Op = "service", Name = "DiagTrack", Startup = "disabled" },
            ],
        };
        var rows = PrivacyChangePreview.ForCatalogEntry(entry);
        Assert.Equal(2, rows.Count);
        Assert.Equal("HKLM", rows[0].Scope);
        Assert.Contains("Flag", rows[0].Target);
        var text = PrivacyChangePreview.FormatAsText(entry);
        Assert.Contains("DiagTrack", text);
    }

    [Fact]
    public void F2_BrowserExtensions_ParsesChromiumAndFirefoxSafely()
    {
        var cr = BrowserExtensionsService.ParseChromiumManifest("Chrome", "abcdef", "1.2.3",
            """{"name":"Ad Guard","version":"2.0.1","permissions":["tabs"],"host_permissions":["<all_urls>"]}""",
            "chrome://extensions");
        Assert.NotNull(cr);
        Assert.Equal("Ad Guard", cr!.Name);
        Assert.Equal(2, cr.PermissionCount);

        var crMsg = BrowserExtensionsService.ParseChromiumManifest("Edge", "id123", "1.0",
            """{"name":"__MSG_extName__","version":"1.0"}""", "edge://extensions");
        Assert.Equal("id123", crMsg!.Name);

        var ff = BrowserExtensionsService.ParseFirefoxExtensionsJson(
            """{"addons":[{"id":"uBlock0@raymondhill.net","type":"extension","location":"app-profile","version":"1.58","defaultLocale":{"name":"uBlock Origin"},"userPermissions":{"permissions":["tabs","webRequest"]}},{"id":"builtin@mozilla","type":"extension","location":"app-builtin","version":"1.0"}]}""");
        var only = Assert.Single(ff);
        Assert.Equal("uBlock Origin", only.Name);
        Assert.Equal(2, only.PermissionCount);
    }

    [Fact]
    public void F3_BrowserVacuum_ValidatesSqliteMagicHeader()
    {
        Assert.True(BrowserDatabaseVacuumService.IsValidSqliteHeader("SQLite format 3\0extra"u8));
        Assert.False(BrowserDatabaseVacuumService.IsValidSqliteHeader("not a sqlite database"u8));
        Assert.False(BrowserDatabaseVacuumService.IsValidSqliteHeader([]));
    }

    [Fact]
    public void F4_CleanExtensionFilter_AllowsOnlySafeMasksAndMatches()
    {
        Assert.True(CleanExtensionFilter.TryParseSafeMask("*.tmp", out var ext));
        Assert.Equal(".tmp", ext);
        Assert.False(CleanExtensionFilter.TryParseSafeMask("*.exe", out _));
        Assert.False(CleanExtensionFilter.TryParseSafeMask("*.docx", out _));

        var dir = Path.Combine(_root, "ext");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.tmp"), "1");
        File.WriteAllText(Path.Combine(dir, "b.txt"), "2");
        var matches = CleanExtensionFilter.EnumerateMatchingFiles(dir, "*.tmp");
        Assert.Single(matches);
        Assert.EndsWith("a.tmp", matches[0]);
    }

    [Fact]
    public void F5_DiskInsightService_CategorizesAndFindsLargestFiles()
    {
        var dir = Path.Combine(_root, "disk");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "clip.mp4"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(dir, "pack.zip"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(dir, "notes.cs"), new byte[512]);
        var res = DiskInsightService.Scan(dir);
        Assert.Equal(3, res.FilesVisited);
        Assert.Equal(4096 + 2048 + 512, res.TotalBytes);
        Assert.EndsWith("clip.mp4", res.LargestFiles[0].Path);
        Assert.Equal(4096, res.LargestFiles[0].Bytes);
    }

    [Fact]
    public void F6_BrokenShortcutFinder_FlagsMissingLocalTargetAndSkipsUncOrVirtual()
    {
        Assert.False(BrokenShortcutFinder.IsBrokenTarget("", out _));
        Assert.False(BrokenShortcutFinder.IsBrokenTarget(@"\\server\share\app.exe", out _));
        Assert.False(BrokenShortcutFinder.IsBrokenTarget(@"Z:\missing\app.exe", out _, _ => false, _ => false));
        Assert.True(BrokenShortcutFinder.IsBrokenTarget(@"C:\missing\app.exe", out var reason, _ => false, _ => true));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.False(BrokenShortcutFinder.IsBrokenTarget(@"C:\exists\app.exe", out _, _ => true, _ => true));
    }

    [Fact]
    public void F7_WingetBundle_RoundTripsAndRejectsInvalidIds()
    {
        var json = WingetBundleService.BuildExportJson(["Git.Git", "bad id;rm -rf", "7zip.7zip", "git.git"]);
        var (ok, ids, _) = WingetBundleService.ParseBundleJson(json);
        Assert.True(ok);
        Assert.Equal(["7zip.7zip", "Git.Git"], ids);

        var (badOk, _, _) = WingetBundleService.ParseBundleJson("""{"nope":true}""");
        Assert.False(badOk);
        Assert.True(InstallCatalogStore.LoadEmbedded().Entries.Count >= 45);
    }

    [Fact]
    public void F8_BootPerformance_ParsesEvent100AndSlowItems()
    {
        const string json = """
            {"Boot":{"TimeUtc":"2026-12-27T10:00:00Z","BootTime":"14500","MainPathBootTime":"9000","BootPostBootTime":"5500"},"Slow":[{"Id":101,"Name":"AppA.exe","TimeMs":"1200"},{"Id":103,"Name":"SvcB","TimeMs":"3400"}],"Error":null}
            """;
        var snap = BootPerformanceService.ParseJson(json);
        Assert.Equal(14500, snap.BootTimeMs);
        Assert.Equal(9000, snap.MainPathBootTimeMs);
        Assert.Equal(2, snap.SlowItems.Count);
        Assert.Equal("SvcB", snap.SlowItems[0].Name);
    }

    [Fact]
    public void F9_AppSleep_GroupsHooksByNormalizedAppKey()
    {
        var groups = AppSleepService.GroupByApp(
        [
            new AppSleepHook("run", @"HKCU\Run\FooApp", true, "FooApp.exe"),
            new AppSleepHook("task", @"\FooAppUpdate", true, "Foo App"),
            new AppSleepHook("svc", "BarSvc", false, "Bar Service"),
        ]);
        Assert.Equal(2, groups.Count);
        Assert.Equal(2, groups[0].Hooks.Count);
        Assert.True(groups[0].AnyEnabled);
        Assert.False(groups[1].AnyEnabled);
    }

    [Fact]
    public void F11_ProcessTuning_RefusesProtectedProcesses()
    {
        var sys = new ProcessRow(4, "System", 0, 0, null, true, 0, "", "");
        var (okPrio, _) = ProcessTuningService.SetPriority(sys, System.Diagnostics.ProcessPriorityClass.BelowNormal);
        var (okEco, _) = ProcessTuningService.SetEfficiencyMode(sys, true);
        Assert.False(okPrio);
        Assert.False(okEco);
    }

    [Fact]
    public void F13_CacheThresholdEvaluator_HonoursThresholdAndCooldown()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(CacheThresholdEvaluator.ShouldNotify(500L * 1024 * 1024, 0, null, now));
        Assert.False(CacheThresholdEvaluator.ShouldNotify(500L * 1024 * 1024, 1024, null, now));
        Assert.True(CacheThresholdEvaluator.ShouldNotify(1500L * 1024 * 1024, 1024, null, now));
        Assert.False(CacheThresholdEvaluator.ShouldNotify(1500L * 1024 * 1024, 1024, now.AddHours(-2), now));
        Assert.True(CacheThresholdEvaluator.ShouldNotify(1500L * 1024 * 1024, 1024, now.AddHours(-13), now));
    }

    [Fact]
    public void F16_F17_UnattendGeneratorAndFirewallParser_WorkCleanly()
    {
        var xml = UnattendGenerator.BuildXml(new UnattendOptions("en-US", "en-US", true, false, true, true, true));
        var parsed = XDocument.Parse(xml);
        Assert.NotNull(parsed.Root);
        Assert.Contains("BypassNRO", xml);
        Assert.Throws<ArgumentException>(() => UnattendGenerator.BuildXml(new UnattendOptions("en-US<bad>", "en-US")));

        var fw = FirewallAuditService.ParseJson(
            """{"Profiles":[{"Name":"Domain","Enabled":true},{"Name":"Private","Enabled":true},{"Name":"Public","Enabled":false}],"OutboundBlockRules":12,"Error":null}""");
        Assert.True(fw.DomainEnabled);
        Assert.True(fw.PrivateEnabled);
        Assert.False(fw.PublicEnabled);
        Assert.Equal(12, fw.OutboundBlockRules);
    }
}
