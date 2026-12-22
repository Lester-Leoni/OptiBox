using System.Formats.Tar;
using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Localization;
using Wc.Core.Network;
using Wc.Core.Platform;
using Wc.Core.Settings;
using Wc.Core.Status;
using Xunit;

namespace Wc.Tests;

public sealed class NetworkAndToolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-tools-test-" + Guid.NewGuid().ToString("N"));

    public NetworkAndToolsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void HardwareInfo_ReadsSummaryInBothLanguages()
    {
        var before = Loc.Language;
        try
        {
            var hw = HardwareInfo.Read();
            Assert.True(hw.LogicalProcessors > 0);
            Assert.True(hw.TotalRamBytes > 0);

            Loc.SetLanguage(UiLanguage.Russian);
            var ru = HardwareInfo.ToSummaryLines(hw);
            Assert.NotEmpty(ru);

            Loc.SetLanguage(UiLanguage.English);
            var en = HardwareInfo.ToSummaryLines(hw);
            Assert.Equal(ru.Count, en.Count);
            Assert.All(en, line => Assert.DoesNotMatch("[А-Яа-яЁё]", line));
        }
        finally { Loc.SetLanguage(before); }
    }

    [Fact]
    public void FileLockInspector_BlocksCriticalProcessesAndUnsafePaths()
    {
        Assert.False(FileLockInspector.CanTerminateProcess(4, 1000, "System", RmAppType.MainWindow));
        Assert.False(FileLockInspector.CanTerminateProcess(1000, 1000, "OptiBox", RmAppType.MainWindow));
        Assert.False(FileLockInspector.CanTerminateProcess(555, 1000, "csrss", RmAppType.MainWindow));
        Assert.False(FileLockInspector.CanTerminateProcess(555, 1000, "app", RmAppType.Critical));
        Assert.False(FileLockInspector.CanTerminateProcess(555, 1000, "", RmAppType.MainWindow));
        Assert.False(FileLockInspector.CanTerminateProcess(555, 1000, "   ", RmAppType.MainWindow));
        Assert.True(FileLockInspector.CanTerminateProcess(555, 1000, "notepad", RmAppType.MainWindow));

        var unc = FileLockInspector.Inspect(@"\\server\share\file.txt");
        Assert.NotNull(unc.Error);

        var file = Path.Combine(_dir, "open.txt");
        File.WriteAllText(file, "test");
        var report = FileLockInspector.Inspect(file);
        Assert.Null(report.Error);
        Assert.Equal(1, report.InspectedFiles);
    }

    [Fact]
    public void HostsService_ParsesAppliesAndRevertsWithConflictCheck()
    {
        var hosts = Path.Combine(_dir, "hosts");
        File.WriteAllText(hosts, "# comment\r\n127.0.0.1 localhost\r\n");

        var (_, entries, err) = HostsService.Read(hosts);
        Assert.Null(err);
        var initial = Assert.Single(entries);
        Assert.Equal("localhost", initial.Hostname);

        var change = HostsService.Apply(null, new HostsActionRequest(HostsActionKind.Add, "0.0.0.0", "ads.example.com"), hosts);
        Assert.Equal(ChangeKind.Change, change.Kind);
        Assert.NotNull(change.Revert);

        var (_, afterAdd, _) = HostsService.Read(hosts);
        Assert.Equal(2, afterAdd.Count);
        Assert.Equal("ads.example.com", afterAdd[1].Hostname);

        // External edit triggers honest Conflict and does not overwrite user's edit.
        var current = File.ReadAllText(hosts);
        File.WriteAllText(hosts, current + "1.2.3.4 custom.local\r\n");
        Assert.Equal(RevertOutcome.Conflict, change.Revert!.Revert());

        // Restore exact expected after-state, then revert cleanly -> Restored -> AlreadyRestored.
        File.WriteAllText(hosts, current);
        Assert.Equal(RevertOutcome.Restored, change.Revert.Revert());
        Assert.Equal(RevertOutcome.AlreadyRestored, change.Revert.Revert());
        Assert.Single(HostsService.Read(hosts).Entries);
    }

    [Theory]
    [InlineData("0.0.0.0", "ads.example.com", true)]
    [InlineData("::1", "localhost", true)]
    [InlineData("not-an-ip", "example.com", false)]
    [InlineData("0.0.0.0", "bad host!", false)]
    [InlineData("0.0.0.0", "evil.com # inject", false)]
    public void HostsService_ValidatesIpAndHostnameStrictly(string ip, string host, bool expectedOk)
    {
        Assert.Equal(expectedOk, HostsService.IsValidIp(ip) && HostsService.IsValidHostname(host));
    }

    [Fact]
    public void DnsService_ApplyAndRevertRespectBeforeAfterAndConflict()
    {
        var guid = Guid.NewGuid().ToString("B");
        var adapter = new DnsAdapterInfo(guid, "Ethernet", "Test NIC", [], [], []);
        string[] liveV4 = [];
        string[] liveV6 = [];

        var change = DnsService.ApplyCore(
            null,
            guid,
            "cloudflare",
            () => [adapter],
            (_, v4, v6) => { liveV4 = v4; liveV6 = v6; return (true, "OK"); },
            _ => (liveV4, liveV6));

        Assert.Equal(ChangeKind.Change, change.Kind);
        Assert.Equal(["1.1.1.1", "1.0.0.1"], liveV4);

        var step = new DnsRevertStep(
            new DnsOpData(guid, "Ethernet", "cloudflare", [], [], liveV4, liveV6),
            new DnsOpData(guid, "Ethernet", "cloudflare", [], [], liveV4, liveV6),
            _ => (liveV4, liveV6),
            (_, v4, v6) => { liveV4 = v4; liveV6 = v6; return (true, "OK"); });

        // External edit -> Conflict
        liveV4 = ["9.9.9.9"];
        Assert.Equal(RevertOutcome.Conflict, step.Revert());

        // Matching after-state -> Restored -> AlreadyRestored
        liveV4 = ["1.1.1.1", "1.0.0.1"];
        Assert.Equal(RevertOutcome.Restored, step.Revert());
        Assert.Empty(liveV4);
        Assert.Equal(RevertOutcome.AlreadyRestored, step.Revert());
    }

    [Fact]
    public void PrivacyCatalog_ContainsNonDefaultWindowsRepairEntries()
    {
        var privacy = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy);
        var repairs = privacy.Entries.Where(e => e.Id.StartsWith("repair.windows.", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, repairs.Length);
        Assert.All(repairs, e =>
        {
            Assert.False(e.DefaultSelected);
            Assert.All(e.Payload, op => Assert.True(op.Remove));
        });
    }

    [Fact]
    public void WslExportCore_PreservesExistingArchiveByteForByte_OnFailureTimeoutCancelAndCorruptTar()
    {
        var archivePath = Path.Combine(_dir, "ubuntu.tar");
        var originalBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        File.WriteAllBytes(archivePath, originalBytes);
        var originalSha = System.Security.Cryptography.SHA256.HashData(originalBytes);

        // 1. External process fails (e.g. timeout or out-of-space) after writing partial data to temp path
        var failRes = WslService.ExportCore("Ubuntu", archivePath, (tmp, _) =>
        {
            Assert.NotEqual(archivePath, tmp);
            File.WriteAllBytes(tmp, [9, 9, 9]);
            return (-2, "timeout");
        });
        Assert.False(failRes.Ok);
        Assert.Equal(originalSha, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archivePath)));
        Assert.Single(Directory.GetFiles(_dir));

        // 2. Cancelled mid-export (even if a valid tar had been written before cancel fired)
        using var cts = new CancellationTokenSource();
        var cancelRes = WslService.ExportCore("Ubuntu", archivePath, (tmp, ct) =>
        {
            using var fs = File.Create(tmp);
            using var writer = new TarWriter(fs, TarEntryFormat.Pax);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "etc/os-release");
            entry.DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("ID=ubuntu\n"));
            writer.WriteEntry(entry);
            cts.Cancel();
            return (0, "");
        }, cts.Token);
        Assert.False(cancelRes.Ok);
        Assert.Equal(originalSha, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archivePath)));
        Assert.Single(Directory.GetFiles(_dir));

        // 3. ExitCode 0, but corrupt / non-tar file produced
        var corruptRes = WslService.ExportCore("Ubuntu", archivePath, (tmp, _) =>
        {
            File.WriteAllBytes(tmp, System.Text.Encoding.UTF8.GetBytes("not a valid tar archive"));
            return (0, "");
        });
        Assert.False(corruptRes.Ok);
        Assert.Equal(originalBytes, File.ReadAllBytes(archivePath));
        Assert.Single(Directory.GetFiles(_dir));

        // 4. Valid tar produced -> atomically replaces target and cleans up temp file
        var validRes = WslService.ExportCore("Ubuntu", archivePath, (tmp, _) =>
        {
            using var fs = File.Create(tmp);
            using var writer = new TarWriter(fs, TarEntryFormat.Pax);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "etc/os-release");
            entry.DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("ID=ubuntu\n"));
            writer.WriteEntry(entry);
            return (0, "");
        });
        Assert.True(validRes.Ok, validRes.Detail);
        Assert.NotEqual(originalBytes, File.ReadAllBytes(archivePath));
        Assert.Single(Directory.GetFiles(_dir));
        Assert.True(WslService.VerifyExportedTar(archivePath, out var verifyErr), verifyErr);
    }

    [Fact]
    public void WslService_IsSafeExportArchivePath_RejectsDirectoriesAndWindowsDir()
    {
        Assert.False(WslService.IsSafeExportArchivePath(_dir, out _));
        var winTar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "backup.tar");
        Assert.False(WslService.IsSafeExportArchivePath(winTar, out _));
        Assert.False(WslService.IsSafeExportArchivePath(@"\\server\share\ubuntu.tar", out _));
    }
}
