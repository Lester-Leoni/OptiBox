using System.Text.Json;
using Wc.App;
using Wc.App.Cli;
using Wc.Core.Applications;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Customize;
using Wc.Core.Journal;
using Wc.Core.Localization;
using Wc.Core.Network;
using Wc.Core.Platform;
using Wc.Core.Primitives;
using Wc.Core.Settings;
using Wc.Core.Status;
using Wc.Core.Systems;
using Xunit;

namespace Wc.Tests;

/// <summary>Plan v2 (W0–W16) tests: policy, parsers, profiles, CLI presets and honest handoffs.
/// Nothing here elevates, writes HKLM/HKCU or creates scheduled tasks - live operations stay
/// on a disposable VM.</summary>
public sealed class PlanV2Tests
{
    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), "wc-planv2-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------- W0 ----------------

    [Fact]
    public void W0_FeatureFlags_DefaultSafe_AndRoundTrip()
    {
        var s = new AppSettings().Normalized();
        Assert.True(s.FeatureFlags.EnableWidget);
        Assert.True(s.FeatureFlags.EnableCli);
        Assert.False(s.FeatureFlags.EnableWindowsUpdateWrites);
        Assert.False(s.FeatureFlags.EnableSecureWipe);
        Assert.False(s.FeatureFlags.EnableOptionalFeatures);
        Assert.Equal("compact", s.Widget.Mode);
        Assert.Equal(92, s.Widget.Opacity);

        var root = TempDir("w0");
        try
        {
            s.FeatureFlags.EnableSecureWipe = true;
            s.Widget = new WidgetSettings { Enabled = true, Mode = "mini", Opacity = 150, X = 10, Y = 20 };
            s.ScheduledMaintenanceHour = 99;
            SettingsStore.Save(s, root);
            var loaded = SettingsStore.Load(root);
            Assert.True(loaded.FeatureFlags.EnableSecureWipe);
            Assert.True(loaded.Widget.Enabled);
            Assert.Equal("mini", loaded.Widget.Mode);
            Assert.Equal(100, loaded.Widget.Opacity);
            Assert.Equal(23, loaded.ScheduledMaintenanceHour);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---------------- W1 + W2 ----------------

    [Fact]
    public void W1_CpuPercent_IsDeltaBased_AndClamped()
    {
        Assert.Equal(0, SystemLoadSampler.UsagePercent(0, 0, 0, 0, 0, 0));
        // idle grows by 100, kernel by 100, user by 100 -> busy = 100 of 200
        Assert.Equal(50, SystemLoadSampler.UsagePercent(100, 100, 100, 200, 200, 200), 3);
        // everything busy
        Assert.Equal(100, SystemLoadSampler.UsagePercent(0, 0, 0, 0, 100, 100), 3);
        // idle delta larger than total (counter wrap/odd sample) -> clamped to 0
        Assert.Equal(0, SystemLoadSampler.UsagePercent(0, 0, 0, 500, 100, 100), 3);
    }

    [Fact]
    public void W1_Sampler_ReturnsPlausibleMemory_AndSecondSampleHasCpu()
    {
        var sampler = new SystemLoadSampler();
        var first = sampler.Sample();
        Assert.True(first.TotalRamBytes > 0);
        Assert.True(first.AvailableRamBytes <= first.TotalRamBytes);
        Assert.InRange(first.RamUsedPercent, 0, 100);
        Thread.Sleep(60);
        var second = sampler.Sample();
        Assert.InRange(second.CpuPercent, 0, 100);
        Assert.True(second.CommitLimitBytes >= second.CommitTotalBytes);
        Assert.False(string.IsNullOrWhiteSpace(SystemLoadWidget.Describe(second)));
    }

    [Fact]
    public void W2_ProcessService_ProtectsSystemImages_AndListsOwnProcess()
    {
        Assert.True(ProcessService.IsProtectedName("lsass"));
        Assert.True(ProcessService.IsProtectedName("LSASS.EXE"));
        Assert.True(ProcessService.IsProtectedName("csrss.exe"));
        Assert.False(ProcessService.IsProtectedName("notepad++"));
        var rows = ProcessService.List(2000);
        Assert.NotEmpty(rows);
        Assert.Contains(rows, r => r.Pid == Environment.ProcessId);
        Assert.All(rows, r => Assert.True(r.WorkingSetBytes >= 0));
        var denied = ProcessService.Terminate(Environment.ProcessId, "whatever", null);
        Assert.False(denied.Ok);
        var protectedDenied = ProcessService.Terminate(4, "System", null);
        Assert.False(protectedDenied.Ok);
    }

    // ---------------- W3 ----------------

    [Fact]
    public void W3_ConfigureWindowsUpdate_ValidatesArgumentsBeforeTouchingRegistry()
    {
        Assert.Throws<InvalidOperationException>(() =>
            WindowsUpdateCenterService.Configure(null, "ActiveHours", 5, 5, 0));
        Assert.Throws<InvalidOperationException>(() =>
            WindowsUpdateCenterService.Configure(null, "ActiveHours", 24, 5, 0));
        Assert.Throws<InvalidOperationException>(() =>
            WindowsUpdateCenterService.Configure(null, "Pause", 0, 0, 99));
        Assert.Throws<InvalidOperationException>(() =>
            WindowsUpdateCenterService.Configure(null, "Forever", 0, 0, 0));
    }

    [Fact]
    public void W3_SearchPending_DoesNotThrow_AndReturnsList()
    {
        var offers = WindowsUpdateCenterService.SearchPending(false);
        Assert.NotNull(offers);
        Assert.All(offers, o => Assert.False(string.IsNullOrWhiteSpace(o.UpdateId)));
    }

    // ---------------- W4 ----------------

    [Fact]
    public void W4_ConfigProfile_ExportPreviewMerge_AndStrictImport()
    {
        var dir = TempDir("w4");
        try
        {
            var path = Path.Combine(dir, "profile.json");
            var current = new AppSettings
            {
                Language = "en", DarkTheme = true, InstalledUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Exclusions = ["C:\\Keep"], FeatureFlags = new FeatureFlagsSettings { EnableSecureWipe = true },
                Widget = new WidgetSettings { Enabled = true, Mode = "expanded" },
            };
            var (ok, detail) = ConfigProfileService.Export(current, path);
            Assert.True(ok, detail);
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("InstalledUtc", text, StringComparison.OrdinalIgnoreCase);

            var preview = ConfigProfileService.PreviewImport(path, current);
            Assert.True(preview.Ok, preview.Error);
            Assert.Empty(preview.Changes);

            var other = new AppSettings { Language = "ru", DarkTheme = false };
            var diff = ConfigProfileService.PreviewImport(path, other);
            Assert.True(diff.Ok);
            Assert.Contains(diff.Changes, c => c.Contains("Язык"));
            var merged = ConfigProfileService.Merge(diff.Document!, other);
            Assert.Equal("en", merged.Language);
            Assert.True(merged.DarkTheme);
            Assert.True(merged.FeatureFlags.EnableSecureWipe);
            Assert.Equal("expanded", merged.Widget.Mode);
            Assert.Equal(other.InstalledUtc, merged.InstalledUtc);

            File.WriteAllText(path, "{\"schema\":1,\"app\":\"OptiBox\",\"unknownField\":1,\"settings\":{}}");
            var unknown = ConfigProfileService.PreviewImport(path, current);
            Assert.False(unknown.Ok);

            File.WriteAllText(path, "{\"schema\":2,\"app\":\"OptiBox\",\"settings\":{}}");
            Assert.False(ConfigProfileService.PreviewImport(path, current).Ok);

            File.WriteAllText(path, "{\"schema\":1,\"app\":\"Other\",\"settings\":{}}");
            Assert.False(ConfigProfileService.PreviewImport(path, current).Ok);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---------------- W5 + W6 ----------------

    [Fact]
    public void W5_Presets_AreClosed_AndSelectByRisk()
    {
        var all = CleanRuleStore.LoadEmbedded().Entries;
        var safe = CliPresets.SelectRules(all, "safe");
        Assert.NotEmpty(safe);
        Assert.All(safe, r => Assert.Equal("low", r.Risk, StringComparer.OrdinalIgnoreCase));
        var standard = CliPresets.SelectRules(all, "standard");
        Assert.All(standard, r => Assert.True(r.Risk is "low" or "medium"));
        Assert.True(standard.Length >= safe.Length);
        Assert.Equal(all.Count, CliPresets.SelectRules(all, "advanced").Length);
        Assert.Throws<InvalidOperationException>(() => CliPresets.SelectRules(all, "everything"));
        Assert.True(CliPresets.IsValid("safe"));
        Assert.False(CliPresets.IsValid("safe; rm -rf"));
    }

    [Fact]
    public void W5_Cli_Help_And_UnknownVerb_ReturnDocumentedExitCodes()
    {
        Assert.True(CliRunner.IsInvocation(["--cli", "status"]));
        Assert.False(CliRunner.IsInvocation(["--agent"]));
        Assert.Equal(0, CliRunner.Run(["--cli", "help"]));
        Assert.Equal(2, CliRunner.Run(["--cli", "definitely-not-a-verb"]));
        Assert.Equal(2, CliRunner.Run(["--cli", "clean", "--preset", "bogus", "--yes"]));
        // destructive verb without --yes must refuse with exit code 2 and change nothing
        Assert.Equal(2, CliRunner.Run(["--cli", "clean", "--preset", "safe"]));
    }

    [Fact]
    public void W6_ScheduledMaintenance_HasFixedCommandLine_AndClosedPresets()
    {
        Assert.Equal("--cli maintenance run --preset safe --yes", ScheduledMaintenanceService.BuildArguments("safe"));
        // W6: an unattended run is fixed to the safe preset - standard/advanced are manual-only
        Assert.Throws<InvalidOperationException>(() => ScheduledMaintenanceService.BuildArguments("standard"));
        Assert.Throws<InvalidOperationException>(() => ScheduledMaintenanceService.BuildArguments("advanced"));
        Assert.Throws<InvalidOperationException>(() => ScheduledMaintenanceService.BuildArguments("safe --evil"));
        Assert.True(ScheduledMaintenanceService.IsValidPreset("safe"));
        Assert.False(ScheduledMaintenanceService.IsValidPreset("advanced; del *"));
        Assert.Equal("safe", new AppSettings { ScheduledMaintenancePreset = "advanced" }.Normalized().ScheduledMaintenancePreset);
        Assert.Equal(@"\OptiBox\OptiBox Maintenance", ScheduledMaintenanceService.TaskPath);
        Assert.IsType<bool>(ScheduledMaintenanceService.IsInstalled());
    }

    // ---------------- W7 ----------------

    [Fact]
    public void W7_NewSystemTargets_AreAllowed_ButWindowsOldAndWindowsTreeAreNot()
    {
        foreach (var target in DeletionPathPolicy.SystemRootTargets())
        {
            Assert.True(DeletionPathPolicy.IsAllowed(target, out var why), $"{target}: {why}");
            Assert.True(DeletionPathPolicy.IsAllowedFile(Path.Combine(target, "nested", "file.tmp"), out var why2), $"{target}: {why2}");
        }
        Assert.False(DeletionPathPolicy.IsAllowed(@"C:\Windows.old\Windows\explorer.exe", out _));
        Assert.False(DeletionPathPolicy.IsAllowed(@"D:\Backup\Windows.old", out _));
        Assert.False(DeletionPathPolicy.IsAllowed(@"C:\Windows\System32\drivers\etc\hosts", out _));
        Assert.False(DeletionPathPolicy.IsAllowed(@"C:\Windows\explorer.exe", out _));
        Assert.True(CatalogValidator.IsSystemRootTargetTemplate("${SYSTEMDRIVE}/$WinREAgent"));
        Assert.True(CatalogValidator.IsSystemRootTargetTemplate("${SYSTEMDRIVE}\\$Windows.~WS"));
        Assert.False(CatalogValidator.IsSystemRootTargetTemplate("${SYSTEMDRIVE}/$WinREAgent/Backup"));
        Assert.False(CatalogValidator.IsSystemRootTargetTemplate("${SYSTEMDRIVE}/Windows.old"));

        var doc = CleanRuleStore.LoadEmbedded();
        foreach (var id in new[] { "clean.system.winreagent", "clean.system.sysreset", "clean.system.windows-ws",
                     "clean.system.getcurrent", "clean.system.esd", "clean.system.perflogs" })
        {
            var rule = doc.Entries.Single(r => r.Id == id);
            Assert.False(rule.DefaultSelected);
            Assert.True(rule.RequiresAdmin);
            Assert.All(rule.Paths, p => Assert.True(p.MinAgeDays >= 1));
        }
        Assert.DoesNotContain(doc.Entries, r => r.Paths.Any(p => p.Path.Contains("Windows.old", StringComparison.OrdinalIgnoreCase)));
    }

    // ---------------- W8 ----------------

    private const string SampleUserIni = """
        ; own test fixture
        [Demo App *]
        FileKey1=%LOCALAPPDATA%\DemoApp\Cache|*.*
        FileKey2=%LOCALAPPDATA%\DemoApp\Logs|*
        ExcludeKey1=FILE|%LOCALAPPDATA%\DemoApp\Cache\keep.dat|*.*
        FileKey3=%LOCALAPPDATA%\DemoApp\Data|*.tmp

        [Traversal]
        FileKey1=%LOCALAPPDATA%\Demo\..\..\Windows\System32|*.*

        [WindowsDir]
        FileKey1=%WINDIR%\System32|*.*

        [UnknownVar]
        FileKey1=%TOTALLY_UNKNOWN%\Cache|*.*
        """;

    [Fact]
    public void W8_UserCleanerImport_ParsesSafely_AndRejectsDangerousPaths()
    {
        var result = UserCleanerImportService.Parse(SampleUserIni, "sample.ini");
        var rule = Assert.Single(result.Rules);
        Assert.StartsWith("user.clean.", rule.Id);
        Assert.Equal("high", rule.Risk);
        Assert.False(rule.DefaultSelected);
        Assert.Equal(2, rule.Paths.Count);
        Assert.All(rule.Paths, p => Assert.Equal(1, p.MinAgeDays));
        Assert.All(rule.Paths, p => Assert.StartsWith("${LOCALAPPDATA}\\DemoApp\\", p.Path));
        var exclusionsJoined = string.Join(" | ", result.Exclusions);
        Assert.True(exclusionsJoined.EndsWith(@"\keep.dat", StringComparison.OrdinalIgnoreCase), exclusionsJoined);
        var warningsJoined = string.Join(" | ", result.Warnings);
        Assert.True(warningsJoined.IndexOf("маск", StringComparison.OrdinalIgnoreCase) >= 0, warningsJoined);
        Assert.Equal(3, result.Rejected.Length);

        var sanitized = UserCleanerImportService.SanitizeRule(rule, out var why);
        Assert.NotNull(sanitized);
        Assert.Null(why);
        Assert.Equal("high", sanitized!.Risk);
        Assert.False(sanitized.DefaultSelected);

        var notUser = new CleanRule { Id = "clean.system.esd", Paths = [new CleanPath { Path = "${SYSTEMDRIVE}/ESD", MinAgeDays = 1 }] };
        Assert.Null(UserCleanerImportService.SanitizeRule(notUser, out _));

        var badPath = new CleanRule { Id = "user.clean.evil-1", Paths = [new CleanPath { Path = "${WINDIR}/System32", MinAgeDays = 1 }] };
        Assert.Null(UserCleanerImportService.SanitizeRule(badPath, out _));
    }

    // ---------------- W9 ----------------

    [Fact]
    public void W9_SecureWipe_OverwritesAndDeletesTempFile_AndRejectsDirectories()
    {
        var dir = TempDir("w9");
        try
        {
            var file = Path.Combine(dir, "secret.tmp");
            File.WriteAllBytes(file, new byte[4096]);
            Assert.True(SecureWipeService.IsAllowedTarget(file, out var why), why);
            var receipt = SecureWipeService.WipeFiles([file], 3);
            Assert.Equal(1, receipt.Wiped);
            Assert.Equal(0, receipt.Failed);
            Assert.Equal(4096, receipt.Bytes);
            Assert.False(File.Exists(file));

            Assert.False(SecureWipeService.IsAllowedTarget(dir, out _));
            var refused = SecureWipeService.WipeFiles([dir], 1);
            Assert.Equal(0, refused.Wiped);
            Assert.Equal(1, refused.Failed);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---------------- W10 ----------------

    [Fact]
    public void W10_DriverStoreParser_HandlesEnglishAndRussianOutput()
    {
        const string output = """
            Published Name:     oem12.inf
            Original Name:      nvme.inf
            Provider Name:      Contoso
            Class Name:         Disk drives
            Driver Version:     1.2.3.4
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            Опубликованное имя: oem5.inf
            Исходное имя: net.inf
            Поставщик: Realtek
            Класс: Сетевые адаптеры
            Версия драйвера: 10.1.2.3
            Дата: 01/02/2025
            """;
        var rows = DriverCenterService.ParseEnumDrivers(output);
        Assert.Equal(2, rows.Count);
        var nvme = rows.Single(r => r.PublishedName == "oem12.inf");
        Assert.Equal("nvme.inf", nvme.OriginalName);
        Assert.Equal("1.2.3.4", nvme.Version);
        var net = rows.Single(r => r.PublishedName == "oem5.inf");
        Assert.Equal("net.inf", net.OriginalName);
        Assert.Equal("10.1.2.3", net.Version);
        Assert.Empty(DriverCenterService.ParseEnumDrivers("garbage without blocks"));
    }

    // ---------------- W11 + W14 ----------------

    [Fact]
    public void W11_InstallCatalog_IsStrict_AndOwnCurated()
    {
        var doc = InstallCatalogStore.LoadEmbedded();
        Assert.NotEmpty(doc.Entries);
        Assert.All(doc.Entries, e =>
        {
            Assert.StartsWith("install.", e.Id);
            Assert.False(string.IsNullOrWhiteSpace(e.WingetId));
            Assert.False(string.IsNullOrWhiteSpace(e.Title));
        });
        Assert.Equal(doc.Entries.Count, doc.Entries.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.Throws<InvalidOperationException>(() => InstallCatalogStore.Parse(
            "{\"$schemaVersion\":1,\"category\":\"install\",\"entries\":[{\"id\":\"install.a\",\"wingetId\":\"A.B\",\"title\":\"A\",\"group\":\"g\",\"note\":\"n\"},{\"id\":\"install.a\",\"wingetId\":\"A.C\",\"title\":\"A\",\"group\":\"g\",\"note\":\"n\"}]}"));
        Assert.Throws<InvalidOperationException>(() => InstallCatalogStore.Parse(
            "{\"$schemaVersion\":1,\"category\":\"install\",\"entries\":[{\"id\":\"install.a\",\"wingetId\":\"bad id; calc\",\"title\":\"A\",\"group\":\"g\",\"note\":\"n\"}]}"));
        Assert.Throws<JsonException>(() => InstallCatalogStore.Parse(
            "{\"$schemaVersion\":1,\"category\":\"install\",\"entries\":[{\"id\":\"install.a\",\"wingetId\":\"A.B\",\"title\":\"A\",\"group\":\"g\",\"note\":\"n\",\"extra\":1}]}"));
    }

    [Fact]
    public void W14_OemCatalog_IsClosed_AndProtectedPackagesAreNeverAllowed()
    {
        var doc = OemCatalogStore.LoadEmbedded();
        Assert.NotEmpty(doc.Entries);
        Assert.All(doc.Entries, e =>
        {
            Assert.StartsWith("oem.", e.Id);
            Assert.False(AppxService.IsProtected(e.Package));
        });
        Assert.True(ProvisioningService.IsAllowedPackage("Microsoft.BingNews"));
        Assert.False(ProvisioningService.IsAllowedPackage("Microsoft.WindowsStore"));
        Assert.False(ProvisioningService.IsAllowedPackage("Microsoft.BingNews'; Remove-Item C:\\"));
        Assert.False(ProvisioningService.IsAllowedPackage("NotInCatalog"));
    }

    // ---------------- W12 + W13 + W15 ----------------

    [Fact]
    public void W12_OptionalFeatures_AndFolderTargets_AreAllowlisted()
    {
        Assert.True(OptionalFeaturesService.IsAllowed("VirtualMachinePlatform"));
        Assert.True(OptionalFeaturesService.IsAllowed("Microsoft-Windows-Subsystem-Linux"));
        Assert.False(OptionalFeaturesService.IsAllowed("Random-Feature"));
        Assert.False(OptionalFeaturesService.IsAllowed(null));

        Assert.False(FolderRelocationService.IsAllowedTarget(@"C:\", out _));
        Assert.False(FolderRelocationService.IsAllowedTarget(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), out _));
        Assert.False(FolderRelocationService.IsAllowedTarget(@"\\server\share\folder", out _));
        Assert.False(FolderRelocationService.IsAllowedTarget("relative\\folder", out _));
        var dir = TempDir("w12");
        try
        {
            Assert.True(FolderRelocationService.IsAllowedTarget(dir, out var why), why);
            Assert.NotEmpty(FolderRelocationService.ReadCurrent());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void W13_UserPath_AndContextMenu_AreValidatedAndClosed()
    {
        Assert.True(UserPathService.IsValidEntry(@"C:\Tools", out _));
        Assert.True(UserPathService.IsValidEntry(@"%USERPROFILE%\bin", out _));
        Assert.False(UserPathService.IsValidEntry(@"", out _));
        Assert.False(UserPathService.IsValidEntry(@"relative\path", out _));
        Assert.False(UserPathService.IsValidEntry(@"C:\Tools\..\Windows", out _));
        Assert.False(UserPathService.IsValidEntry(@"\\server\share", out _));
        Assert.False(UserPathService.IsValidEntry("C:\\Tools\"; calc", out _));

        Assert.NotNull(ContextMenuService.Find("optibox.open-directory", @"C:\Apps\OptiBox.exe"));
        Assert.Null(ContextMenuService.Find("optibox.evil", @"C:\Apps\OptiBox.exe"));
        Assert.Throws<InvalidOperationException>(() => ContextMenuService.SetVerb(null, @"C:\Apps\OptiBox.exe", "optibox.evil", true));
    }

    [Fact]
    public void W15_DohPresets_NetworkAndHardwareProbes_AreHonestAndNeverThrow()
    {
        Assert.NotNull(DohService.FindPreset("cloudflare"));
        Assert.NotNull(DohService.FindPreset("google"));
        Assert.NotNull(DohService.FindPreset("quad9"));
        Assert.Null(DohService.FindPreset("evil-dns"));
        Assert.All(DohService.Presets, p => Assert.StartsWith("https://", p.Template));

        Assert.IsType<bool>(DohService.IsSupported());
        Assert.NotNull(NetworkDiagnosticsService.ReadAdapters());
        Assert.NotNull(NetworkDiagnosticsService.ReadTcpConnections(5));
        var health = HardwareHealthService.Read();
        Assert.NotNull(health.SmartDetail);
        Assert.NotNull(health.TemperatureDetail);
        Assert.NotNull(health.Disks);
    }

    [Fact]
    public void W8_DetectOs_UnsupportedSection_IsSkippedWithWarning()
    {
        const string ini = """
            [Old App]
            DetectOS=Windows XP
            FileKey1=%LOCALAPPDATA%\OldApp\Cache|*.*

            [Win App]
            DetectOS=Windows 10
            FileKey1=%LOCALAPPDATA%\WinApp\Cache|*.*
            """;
        var result = UserCleanerImportService.Parse(ini, "os.ini");
        var rule = Assert.Single(result.Rules);
        Assert.Equal("Win App", rule.Title);
        Assert.Contains(result.Warnings, w => w.Contains("DetectOS", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void W9_SecureWipe_Audit_IsWrittenOnlyByAgentJob_AndReceiptHasCounts()
    {
        // The audit line itself is written by the elevated job; here we only assert the receipt
        // shape and that a wipe of zero files reports zero without throwing.
        var receipt = SecureWipeService.WipeFiles([], 1);
        Assert.Equal(0, receipt.Wiped);
        Assert.Equal(0, receipt.Failed);
        Assert.Empty(receipt.Items);
    }

    [Fact]
    public void W13_NewTweaks_Exist_AndUacState_IsReadableButNeverWritten()
    {
        Assert.NotNull(CustomizeService.Find("customize.system.toast-notifications"));
        Assert.NotNull(CustomizeService.Find("customize.start.recommendations"));
        Assert.NotNull(CustomizeService.Find("customize.start.recent-apps"));
        Assert.All(new[] { "customize.system.toast-notifications", "customize.start.recommendations", "customize.start.recent-apps" },
            id => Assert.All(CustomizeService.Find(id)!.Bindings, b => Assert.StartsWith("HKCU:", b.Path, StringComparison.Ordinal)));
        var uac = UacInfoService.Read();
        Assert.InRange(uac.EnableLua, 0, 1);
        Assert.InRange(uac.PromptOnSecureDesktop, 0, 1);
        // no write API exists for UAC: the service exposes only Read()
        Assert.Null(typeof(UacInfoService).GetMethod("Set"));
        Assert.Null(typeof(UacInfoService).GetMethod("Write"));
    }

    [Fact]
    public void PlanV2_JournalRevert_KnowsNewOpTypes()
    {
        var known = new JournalEntry
        {
            OpType = "knownfolder",
            BeforeJson = JsonSerializer.Serialize(new KnownFolderData("documents", @"C:/Users/Old/Documents")),
            AfterJson = JsonSerializer.Serialize(new KnownFolderData("documents", @"D:/Docs")),
        };
        Assert.IsType<KnownFolderRevertStep>(ApplyEngine.CreateRevertStep(known));

        var doh = new JournalEntry
        {
            OpType = "doh",
            BeforeJson = JsonSerializer.Serialize(new[] { new DohEntry("1.1.1.1", "https://cloudflare-dns.com/dns-query") }),
            AfterJson = JsonSerializer.Serialize(new[] { new DohEntry("1.1.1.1", "https://dns.google/dns-query") }),
        };
        Assert.IsType<DohRevertStep>(ApplyEngine.CreateRevertStep(doh));

        Assert.Throws<InvalidOperationException>(() => ApplyEngine.CreateRevertStep(new JournalEntry { OpType = "mystery", BeforeJson = "{}", AfterJson = "{}" }));
    }

    // ---------------- second pass: closed gaps ----------------

    [Fact]
    public void W1_WidgetHotkeys_ParseClosedList_AndFallback()
    {
        var hk = WidgetHotkeys.Parse("Ctrl+Alt+O");
        Assert.NotNull(hk);
        Assert.Equal((uint)0x0001 | 0x0002, hk!.Modifiers);
        Assert.Equal((uint)'O', hk.VirtualKey);
        Assert.Null(WidgetHotkeys.Parse("Нет"));
        Assert.Equal(WidgetHotkeys.Default, WidgetHotkeys.Normalize("Ctrl+Alt+Z"));
        var alt = WidgetHotkeys.Parse("Ctrl+Alt+W");
        Assert.NotNull(alt);
        Assert.Equal((uint)'W', alt!.VirtualKey);
        Assert.All(WidgetHotkeys.Choices, c => Assert.Equal(c, WidgetHotkeys.Normalize(c)));
    }

    [Fact]
    public void W1_Snapshot_ExposesDiskAndNetwork_AndCpuSamplerWorks()
    {
        using var sampler = new SystemLoadSampler();
        sampler.Sample();
        Thread.Sleep(80);
        var s = sampler.Sample();
        Assert.True(s.NetworkBytesPerSec >= 0);
        if (s.DiskBusyPercent is { } disk) Assert.InRange(disk, 0, 100);
        var rows = ProcessSampler.Sample(10, 60);
        Assert.NotEmpty(rows);
        Assert.All(rows, r =>
        {
            Assert.InRange(r.CpuPercent, 0, 100);
            Assert.NotNull(r.Signature);
        });
        Assert.NotEmpty(ProcessService.ListWithCpu(10, 60));
    }

    [Fact]
    public void W6_ScheduledDays_AreClamped_AndLastRunState_RoundTrips()
    {
        var dir = TempDir("w6");
        var previous = ScheduledMaintenanceService.StatePathOverride;
        try
        {
            Assert.Equal(7, new AppSettings { ScheduledMaintenanceDays = 99 }.Normalized().ScheduledMaintenanceDays);
            Assert.Equal(1, new AppSettings { ScheduledMaintenanceDays = 0 }.Normalized().ScheduledMaintenanceDays);
            ScheduledMaintenanceService.StatePathOverride = Path.Combine(dir, "last.json");
            Assert.Null(ScheduledMaintenanceService.ReadLastRun());
            ScheduledMaintenanceService.RecordRun("safe", 12, 4096);
            var run = ScheduledMaintenanceService.ReadLastRun();
            Assert.NotNull(run);
            Assert.Equal("safe", run!.Preset);
            Assert.Equal(12, run.Recycled);
            Assert.Equal(4096, run.RecycledBytes);
        }
        finally
        {
            ScheduledMaintenanceService.StatePathOverride = previous;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void W9_FreeSpaceWipe_WritesAndRemovesItsTemporaryFile()
    {
        var dir = TempDir("w9free");
        try
        {
            var (written, ok, detail) = SecureWipeService.WipeFreeSpace(dir, 1, 512 * 1024);
            Assert.True(ok, detail);
            Assert.Equal(512 * 1024, written);
            Assert.Empty(Directory.EnumerateFiles(dir, "optibox-wipe-*.tmp"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void W12_FolderTarget_RejectsDriveRoot_AndAllowsTempSubfolder()
    {
        Assert.False(FolderRelocationService.IsAllowedTarget(@"C:/", out _));
        Assert.False(FolderRelocationService.IsAllowedTarget(@"D:/", out _));
        var dir = TempDir("w12b");
        try { Assert.True(FolderRelocationService.IsAllowedTarget(dir, out var why), why); }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void W13_WallpaperValidation_Verbs_AndNewTweaks()
    {
        var dir = TempDir("w13");
        try
        {
            var txt = Path.Combine(dir, "note.txt");
            File.WriteAllText(txt, "x");
            Assert.False(WallpaperService.IsAllowedImage(txt, out _));
            var png = Path.Combine(dir, "wall.png");
            File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47]);
            Assert.True(WallpaperService.IsAllowedImage(png, out var why), why);
            Assert.False(WallpaperService.IsAllowedImage(Path.Combine(dir, "missing.png"), out _));

            var verbs = ContextMenuService.Verbs(@"C:\Apps\OptiBox.exe");
            Assert.Equal(3, verbs.Count);
            Assert.Contains(verbs, v => v.KeyPath == @"HKCU:\Software\Classes\*\shell\OptiBox");
            Assert.All(verbs, v => Assert.StartsWith("HKCU:", v.KeyPath, StringComparison.Ordinal));

            foreach (var id in new[] { "customize.system.time-24h", "customize.system.date-iso" })
            {
                var def = CustomizeService.Find(id);
                Assert.NotNull(def);
                Assert.All(def!.Bindings, b => Assert.StartsWith("HKCU:", b.Path, StringComparison.Ordinal));
            }

            var entry = new JournalEntry
            {
                OpType = "wallpaper",
                BeforeJson = JsonSerializer.Serialize(new WallpaperData(@"C:/old.jpg")),
                AfterJson = JsonSerializer.Serialize(new WallpaperData(@"C:/new.jpg")),
            };
            Assert.IsType<WallpaperRevertStep>(ApplyEngine.CreateRevertStep(entry));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void W14_Sysprep_IsVmGuarded_AndOemHelpersAreReadOnly()
    {
        Assert.IsType<bool>(ProvisioningService.IsVirtualMachine());
        Assert.NotNull(ProvisioningService.InstalledOemPackages());
        // RunSysprepAudit is intentionally NOT called here: on a VM it would really run sysprep.
        Assert.False(new FeatureFlagsSettings().EnableSysprep);
    }

    [Fact]
    public void W15_RenewDhcp_RejectsUnknownAdapter_AndHardwareSnapshotHasActivityList()
    {
        var (ok, _) = NetworkDiagnosticsService.RenewDhcp("definitely-not-an-adapter-" + Guid.NewGuid().ToString("N"));
        Assert.False(ok);
        var health = HardwareHealthService.Read();
        Assert.NotNull(health.DiskActivity);
    }

    [Fact]
    public void W16_LanguagePacks_ValidateAndFallbackToRussian()
    {
        Assert.True(LanguagePacks.TryGet("en", out var en));
        Assert.Equal("en", en.Code);
        Assert.Equal(1, en.Version);
        Assert.Equal(EnStrings.Count, en.Map.Count);
        var allowed = Wc.Core.Journal.JournalRepair.ReadmeName;
        var issues = LanguagePacks.Validate(en, value => value.Contains(allowed, StringComparison.Ordinal));
        Assert.True(issues.Count == 0, string.Join("\n", issues.Take(10)));

        var fake = new LanguagePack("de", "Deutsch", 1, new Dictionary<string, string>
        {
            ["Привет {0}"] = "Hallo",           // lost placeholder
            ["Прощай"] = "Tschüss Привет",      // Cyrillic in a non-Russian pack
            ["Пусто"] = "",                     // empty value
        });
        var fakeIssues = LanguagePacks.Validate(fake);
        Assert.Contains(fakeIssues, i => i.Contains("placeholder mismatch", StringComparison.Ordinal));
        Assert.Contains(fakeIssues, i => i.Contains("Cyrillic", StringComparison.Ordinal));
        Assert.Contains(fakeIssues, i => i.Contains("empty value", StringComparison.Ordinal));

        Assert.Throws<ArgumentException>(() => LanguagePacks.Register(fake));
        Assert.False(LanguagePacks.TryGet("de", out _));
        var valid = new LanguagePack("de", "Deutsch", 1, new Dictionary<string, string> { ["Привет {0}"] = "Hallo {0}" });
        LanguagePacks.Register(valid);
        Assert.True(LanguagePacks.TryGet("de", out var de));
        Assert.Equal("de", de.Code);
        // a registered non-English pack does not change the UI language: Russian fallback stays
        Assert.Equal("неизвестный шаблон", Loc.TranslateFor(UiLanguage.English, "неизвестный шаблон"));
        LanguagePacks.Unregister("de");
        Assert.False(LanguagePacks.TryGet("de", out _));
        Assert.True(LanguagePacks.TryGet("en", out _));
    }

    // ---------------- W16 ----------------

    [Fact]
    public void W16_NewUiStrings_HaveEnglishPairs_AndFallbackStillWorks()
    {
        foreach (var ru in new[] { "Процессы", "Центр Windows", "Виджет нагрузки (OptiBox Pulse)", "Затереть файлы…" })
            Assert.NotEqual(ru, Loc.TranslateFor(UiLanguage.English, ru));
        var unknown = "неизвестная строка плана v2 777";
        Assert.Equal(unknown, Loc.TranslateFor(UiLanguage.English, unknown));
    }
}
