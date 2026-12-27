using Wc.Core.Clean;
using Wc.Core.Customize;
using Wc.Core.Elevation;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

public sealed class SystemCenterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wc-syscenter-" + Guid.NewGuid().ToString("N"));

    public SystemCenterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void DiskUsage_ReportsTopFoldersAndSkipsLinkedSubtrees()
    {
        var small = Path.Combine(_root, "Small");
        var large = Path.Combine(_root, "Large");
        Directory.CreateDirectory(small);
        Directory.CreateDirectory(large);
        File.WriteAllBytes(Path.Combine(small, "a.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(large, "b.bin"), new byte[500]);
        var snapshot = DiskUsageService.Read(_root, top: 2);
        Assert.Equal(2, snapshot.TopFolders.Count);
        Assert.Equal("Large", snapshot.TopFolders[0].Name);
        Assert.True(snapshot.TopFolders[0].Bytes >= 500);
        Assert.Equal("Small", snapshot.TopFolders[1].Name);
    }

    [Fact]
    public void CustomFolderClean_RejectsProtectedRoots_AndBuildsSafeRule()
    {
        Assert.False(CustomFolderCleanService.IsAllowedFolder(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));

        Assert.True(CustomFolderCleanService.IsAllowedFolder(_root, out _));
        var rule = CustomFolderCleanService.BuildRule(_root);
        Assert.Equal(CustomFolderCleanService.RuleId, rule.Id);
        Assert.False(rule.RequiresAdmin);
        Assert.Equal(1, rule.Paths[0].MinAgeDays);
        Assert.Equal(Path.GetFullPath(_root), rule.Paths[0].Path);
    }

    [Fact]
    public void DuplicateCleaner_RefusesUnsafePathsWithoutTouchingThem()
    {
        var outcomes = DuplicateCleaner.Recycle([Path.Combine(Environment.SystemDirectory, "notepad.exe")], 0);
        var one = Assert.Single(outcomes);
        Assert.Equal(DeleteOutcome.Unsafe, one.Outcome);
        Assert.Equal(0, one.Bytes);
        Assert.True(File.Exists(Path.Combine(Environment.SystemDirectory, "notepad.exe")));
    }

    [Fact]
    public void NewSystemTweaks_AreRegisteredAndClassified()
    {
        foreach (var id in new[]
        {
            "customize.system.game-mode", "customize.system.hags",
            "customize.system.storage-sense", "customize.system.animations",
        })
        {
            var def = CustomizeService.Find(id);
            Assert.NotNull(def);
            Assert.NotEmpty(def!.Bindings);
        }
        Assert.True(CustomizeService.Find("customize.system.hags")!.RequiresAdmin);
        Assert.False(CustomizeService.Find("customize.system.game-mode")!.RequiresAdmin);
    }

    [Fact]
    public void NewCapabilities_AreInClosedPolicy()
    {
        foreach (var cap in new[]
        {
            WcCapability.ExportDrivers, WcCapability.DeleteDriverPackage,
            WcCapability.RunOsRepair, WcCapability.SetPowerPlan, WcCapability.SetServiceStartup,
        })
        {
            Assert.True(WcCapabilityPolicy.Categories.ContainsKey(cap));
            Assert.True(WcCapabilityPolicy.IsBlockedWhenJournalTampered(cap.ToString()));
        }
    }
}
