using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Wc.Core;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Settings;
using Xunit;
using Xunit.Abstractions;

namespace Wc.Tests;

public sealed class Wave2AuditTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public Wave2AuditTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "wc-wave2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static byte[] TestKey()
    {
        var k = new byte[32];
        RandomNumberGenerator.Fill(k);
        return k;
    }

    [Fact]
    public void ScanPlanCrypto_EncryptsHidesPaths_RejectsTamperingAndLegacy_AndCleansExpired()
    {
        var mac = JournalMac.ForKey(TestKey());
        var sessionId = Guid.NewGuid();
        var sid = "S-1-5-21-1000-2000-3000-1001";
        var secretPath = @"C:\Users\AlicePrivateName\AppData\Local\SecretApp\cache.bin";
        var scan = new CleanScan
        {
            SessionId = sessionId,
            TargetUserSid = sid,
            StartedUtc = DateTime.UtcNow,
            Items = [new CleanItem("1", "clean.app.secret", "Secret", secretPath, 1234, DateTime.UtcNow.AddDays(-2))],
            MissingPaths = [],
            RejectedPaths = [],
        };

        var envelope = ScanPlanCrypto.Encrypt(scan, mac);
        Assert.NotNull(envelope);
        // No plaintext path or user name on disk
        var text = Encoding.UTF8.GetString(envelope!);
        Assert.DoesNotContain("AlicePrivateName", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretApp", text, StringComparison.OrdinalIgnoreCase);

        // Round-trip
        var loaded = ScanPlanCrypto.Decrypt(envelope!, mac, sessionId, sid, out var reason);
        Assert.Null(reason);
        Assert.NotNull(loaded);
        Assert.Equal(secretPath, Assert.Single(loaded!.Items).Path);

        // Tampered ciphertext
        var badCipher = (byte[])envelope!.Clone();
        badCipher[^1] ^= 0xFF;
        Assert.Null(ScanPlanCrypto.Decrypt(badCipher, mac, sessionId, sid, out var cipherReason));
        Assert.NotNull(cipherReason);

        // Tampered nonce
        var badNonce = (byte[])envelope.Clone();
        badNonce[5] ^= 0xFF;
        Assert.Null(ScanPlanCrypto.Decrypt(badNonce, mac, sessionId, sid, out var nonceReason));
        Assert.NotNull(nonceReason);

        // Wrong session id (AAD mismatch)
        Assert.Null(ScanPlanCrypto.Decrypt(envelope, mac, Guid.NewGuid(), sid, out var sessionReason));
        Assert.NotNull(sessionReason);

        // Wrong SID (AAD mismatch)
        Assert.Null(ScanPlanCrypto.Decrypt(envelope, mac, sessionId, "S-1-5-21-9999", out var sidReason));
        Assert.NotNull(sidReason);

        // Legacy WCJ2 plaintext signed envelope is rejected
        var legacyPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(scan);
        var legacy = JournalMac.BuildEnvelope(mac.Sign(legacyPayload)!, legacyPayload);
        Assert.Null(ScanPlanCrypto.Decrypt(legacy, mac, sessionId, sid, out var legacyReason));
        Assert.Contains("устарел", legacyReason!, StringComparison.OrdinalIgnoreCase);

        // Expired plan cleanup
        var scansDir = Path.Combine(_dir, "CleanScans");
        Directory.CreateDirectory(scansDir);
        var oldFile = Path.Combine(scansDir, $"{Guid.NewGuid():N}.scan.json");
        var freshFile = Path.Combine(scansDir, $"{Guid.NewGuid():N}.scan.json");
        File.WriteAllBytes(oldFile, envelope);
        File.WriteAllBytes(freshFile, envelope);
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(oldFile, now.AddMinutes(-31));
        File.SetLastWriteTimeUtc(freshFile, now.AddMinutes(-5));

        var removed = ScanPlanCrypto.CleanupExpired(scansDir, now, ScanPlanCrypto.PlanLifetime);
        Assert.Equal(1, removed);
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(freshFile));
    }

    [Fact]
    public void DeletionAudit_HashesPathsByDefault_SupportsOptInFullPath_AndRespectsRotation()
    {
        var auditDir = Path.Combine(_dir, "Audit");
        var key = TestKey();
        var deleter = new SafeDeleter(auditDir)
        {
            AuditKeyProvider = () => key,
        };

        var tempDir = Path.Combine(_dir, "TempUser", "AliceSecretUser");
        Directory.CreateDirectory(tempDir);
        var p1 = Path.Combine(tempDir, "file1.tmp");
        var p2 = Path.Combine(tempDir, "file2.tmp");
        File.WriteAllText(p1, "abc");
        File.WriteAllText(p2, "def");

        var h1a = deleter.ComputePathHash(p1);
        var h1b = deleter.ComputePathHash(p1.ToUpperInvariant());
        var h2 = deleter.ComputePathHash(p2);
        Assert.StartsWith("hmac:", h1a);
        Assert.Equal(h1a, h1b);
        Assert.NotEqual(h1a, h2);

        // Default mode: no full path or user name in audit file
        var lines = new List<string>();
        deleter.AuditLineWriter = lines.Add;
        var item1 = new CleanItem("1", "clean.system.user-temp", "Temp", p1, 3, File.GetLastWriteTimeUtc(p1))
            { Identity = SafeDeleter.CaptureIdentity(p1, 3, File.GetLastWriteTimeUtc(p1)) };
        // Delete via Permanent (note: DeletePermanent checks DeletionPathPolicy; use AuditLineWriter + TryAppend via DeletePermanent on allowed path or test ComputePathHash + opt-in)
        // Use a real SafeFileOps rotation check directly on AuditFile:
        var s1 = new AppSettings { IncludeFullPathsInAudit = false }.Normalized();
        Assert.False(s1.IncludeFullPathsInAudit);

        // Opt-in full path mode
        var deleterFull = new SafeDeleter(auditDir)
        {
            AuditKeyProvider = () => key,
            IncludeFullPathsInAudit = true,
        };
        Assert.Equal(h1a, deleterFull.ComputePathHash(p1));

        // Verify DeletePermanent on an allowed temp path (Path.GetTempPath is under %LOCALAPPDATA%\Temp)
        var allowedDir = Path.Combine(Path.GetTempPath(), "wc-audit-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(allowedDir);
        try
        {
            var f1 = Path.Combine(allowedDir, "AliceSecretFile.tmp");
            File.WriteAllText(f1, "hello");
            var info1 = new FileInfo(f1);
            var cleanItem1 = new CleanItem("x1", "clean.system.user-temp", "Temp", f1, info1.Length, info1.LastWriteTimeUtc)
                { Identity = SafeDeleter.CaptureIdentity(f1, info1.Length, info1.LastWriteTimeUtc) };

            var (out1, _) = deleter.DeletePermanent(cleanItem1, Guid.NewGuid());
            Assert.Equal(DeleteOutcome.DeletedPermanent, out1);
            Assert.All(lines, l =>
            {
                Assert.DoesNotContain("AliceSecretFile", l, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("hmac:", l);
            });

            var f2 = Path.Combine(allowedDir, "AliceVisibleFile.tmp");
            File.WriteAllText(f2, "world");
            var info2 = new FileInfo(f2);
            var cleanItem2 = new CleanItem("x2", "clean.system.user-temp", "Temp", f2, info2.Length, info2.LastWriteTimeUtc)
                { Identity = SafeDeleter.CaptureIdentity(f2, info2.Length, info2.LastWriteTimeUtc) };
            var linesFull = new List<string>();
            deleterFull.AuditLineWriter = linesFull.Add;
            var (out2, _) = deleterFull.DeletePermanent(cleanItem2, Guid.NewGuid());
            Assert.Equal(DeleteOutcome.DeletedPermanent, out2);
            Assert.Contains(linesFull, l => l.Contains("AliceVisibleFile.tmp", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { if (Directory.Exists(allowedDir)) Directory.Delete(allowedDir, recursive: true); } catch { }
        }

        // Rotation limit check (2 MB x 2)
        var rotFile = Path.Combine(auditDir, "deletion-audit.jsonl");
        var payload = new string('A', 600_000);
        for (int i = 0; i < 10; i++)
            Wc.Core.Platform.SafeFileOps.AppendLineRotated(rotFile, payload, 2 * 1024 * 1024, 2);
        var rotatedFiles = Directory.GetFiles(auditDir, "deletion-audit.jsonl*");
        Assert.True(rotatedFiles.Length <= 3, $"Expected <=3 files (active + 2 rotated), got {rotatedFiles.Length}");
    }

    [Fact]
    public void LocalTracesService_ClearsOnlyTraces_PreservesJournalSettingsBackupsAndForeignFiles()
    {
        var root = Path.Combine(_dir, "OptiBoxData");
        var agentLogs = Path.Combine(_dir, "AgentLogs");
        Directory.CreateDirectory(WcPaths.CleanScansDir(root));
        Directory.CreateDirectory(WcPaths.AuditDir(root));
        Directory.CreateDirectory(WcPaths.LogDir(root));
        Directory.CreateDirectory(WcPaths.JournalDir(root));
        Directory.CreateDirectory(WcPaths.BackupsDir(root));
        Directory.CreateDirectory(agentLogs);

        var scanFile = Path.Combine(WcPaths.CleanScansDir(root), "abc.scan.json");
        var auditFile = Path.Combine(WcPaths.AuditDir(root), "deletion-audit.jsonl");
        var auditRot = Path.Combine(WcPaths.AuditDir(root), "deletion-audit.jsonl.1");
        var appLog = Path.Combine(WcPaths.LogDir(root), "app.log");
        var brokerLog = Path.Combine(WcPaths.LogDir(root), "ui-broker.log");
        var agentLog = Path.Combine(agentLogs, "agent.log");
        var foreignInLogs = Path.Combine(WcPaths.LogDir(root), "user-note.txt");
        var journalFile = Path.Combine(WcPaths.JournalDir(root), "session.json");
        var backupFile = Path.Combine(WcPaths.BackupsDir(root), "backup.reg");
        var settingsFile = Path.Combine(root, SettingsStore.FileName);

        foreach (var f in new[] { scanFile, auditFile, auditRot, appLog, brokerLog, agentLog, foreignInLogs, journalFile, backupFile, settingsFile })
            File.WriteAllText(f, "data");

        var inspected = LocalTracesService.Inspect(root, agentLogs);
        Assert.Equal(3, inspected.Count(i => i.Deletable));
        Assert.Equal(3, inspected.Count(i => !i.Deletable));

        var res = LocalTracesService.ClearDeletableTraces(root, agentLogs);
        Assert.Equal(6, res.DeletedFiles);
        Assert.Equal(0, res.FailedFiles);

        Assert.False(File.Exists(scanFile));
        Assert.False(File.Exists(auditFile));
        Assert.False(File.Exists(auditRot));
        Assert.False(File.Exists(appLog));
        Assert.False(File.Exists(brokerLog));
        Assert.False(File.Exists(agentLog));

        Assert.True(File.Exists(foreignInLogs));
        Assert.True(File.Exists(journalFile));
        Assert.True(File.Exists(backupFile));
        Assert.True(File.Exists(settingsFile));
    }

    [Fact]
    public void PermanentDelete_WriteAheadAudit_BlocksDeletionWhenAuditFails_AndOrdersIntentBeforeDelete()
    {
        var allowedDir = Path.Combine(Path.GetTempPath(), "wc-p22-perm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(allowedDir);
        try
        {
            var f1 = Path.Combine(allowedDir, "keep-me.tmp");
            File.WriteAllText(f1, "important");
            var info1 = new FileInfo(f1);
            var item1 = new CleanItem("1", "clean.system.user-temp", "Temp", f1, info1.Length, info1.LastWriteTimeUtc)
                { Identity = SafeDeleter.CaptureIdentity(f1, info1.Length, info1.LastWriteTimeUtc) };

            // Fault injection: audit writer throws (disk full / locked / denied)
            var deleterFail = new SafeDeleter(Path.Combine(_dir, "AuditFail"))
            {
                AuditKeyProvider = TestKey,
                AuditLineWriter = _ => throw new IOException("disk full"),
            };
            var rule = new CleanRule
            {
                Id = "clean.system.user-temp",
                Title = "Temp",
                Risk = "low",
                Paths = [new CleanPath { Path = "${TMPDIR}/" + Path.GetFileName(allowedDir), MinAgeDays = 0 }],
            };
            var scan = new CleanScan
            {
                SessionId = Guid.NewGuid(),
                TargetUserSid = "S-1-5-21-1",
                StartedUtc = DateTime.UtcNow,
                Items = [item1],
                MissingPaths = [],
                RejectedPaths = [],
            };
            var engineFail = new CleanEngine(deleterFail);
            var receiptFail = engineFail.Clean(scan, [rule], ["1"], DeleteMode.Permanent);

            Assert.True(File.Exists(f1)); // NOT deleted!
            Assert.Equal(0, receiptFail.FreedBytes);
            Assert.Equal(1, receiptFail.AuditSkippedCount);
            Assert.Equal(CleanOutcome.SkippedAuditUnavailable, Assert.Single(receiptFail.Items).Outcome);

            // Normal path: verify intent is written BEFORE file disappears, and outcome AFTER
            var events = new List<string>();
            var deleterOk = new SafeDeleter(Path.Combine(_dir, "AuditOk"))
            {
                AuditKeyProvider = TestKey,
                AuditLineWriter = line =>
                {
                    var existsAtWrite = File.Exists(f1);
                    events.Add($"{(line.Contains("\"intent\"") ? "intent" : "outcome")}:exists={existsAtWrite}");
                },
            };
            var (outcomeOk, bytesOk) = deleterOk.DeletePermanent(item1, Guid.NewGuid());
            Assert.Equal(DeleteOutcome.DeletedPermanent, outcomeOk);
            Assert.Equal(info1.Length, bytesOk);
            Assert.False(File.Exists(f1));
            Assert.Equal(["intent:exists=True", "outcome:exists=False"], events);
        }
        finally
        {
            try { if (Directory.Exists(allowedDir)) Directory.Delete(allowedDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RecycleDelete_CountsAuditWriteFailures_WithoutBlockingShellRecycle()
    {
        var allowedDir = Path.Combine(Path.GetTempPath(), "wc-p22-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(allowedDir);
        try
        {
            var f1 = Path.Combine(allowedDir, "rec1.tmp");
            File.WriteAllText(f1, "recycle-me");
            var info1 = new FileInfo(f1);
            var item1 = new CleanItem("1", "clean.system.user-temp", "Temp", f1, info1.Length, info1.LastWriteTimeUtc)
                { Identity = SafeDeleter.CaptureIdentity(f1, info1.Length, info1.LastWriteTimeUtc) };

            var deleter = new SafeDeleter(Path.Combine(_dir, "AuditRec"),
                (files, _, _) => files.ToDictionary(x => x.Path, _ => DeleteOutcome.DeletedRecycled))
            {
                AuditKeyProvider = TestKey,
                AuditLineWriter = _ => throw new IOException("audit locked"),
            };
            var rule = new CleanRule
            {
                Id = "clean.system.user-temp",
                Title = "Temp",
                Risk = "low",
                Paths = [new CleanPath { Path = "${TMPDIR}/" + Path.GetFileName(allowedDir), MinAgeDays = 0 }],
            };
            var scan = new CleanScan
            {
                SessionId = Guid.NewGuid(),
                TargetUserSid = "S-1-5-21-1",
                StartedUtc = DateTime.UtcNow,
                Items = [item1],
                MissingPaths = [],
                RejectedPaths = [],
            };
            var receipt = new CleanEngine(deleter).Clean(scan, [rule], ["1"], DeleteMode.Recycle);
            Assert.Equal(CleanOutcome.DeletedRecycled, Assert.Single(receipt.Items).Outcome);
            Assert.Equal(info1.Length, receipt.RecycledBytes);
            Assert.Equal(1, receipt.AuditWriteFailures);
        }
        finally
        {
            try { if (Directory.Exists(allowedDir)) Directory.Delete(allowedDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WcCapabilityPolicy_ClassifiesAllCapabilities_AndBlocksAllMutationsWhenJournalTampered()
    {
        var all = Enum.GetValues<WcCapability>();
        Assert.Equal(27, all.Length);
        foreach (var cap in all)
        {
            Assert.True(WcCapabilityPolicy.Categories.ContainsKey(cap), $"{cap} missing from WcCapabilityPolicy.Categories");
            var cat = WcCapabilityPolicy.CategoryOf(cap);
            var blocked = WcCapabilityPolicy.IsBlockedWhenJournalTampered(cap.ToString());
            var expectedBlocked = cat is not (WcCapabilityCategory.ReadOnly or WcCapabilityCategory.JournalRepair);
            Assert.Equal(expectedBlocked, blocked);
        }

        // Unknown capability name fails closed
        Assert.True(WcCapabilityPolicy.IsBlockedWhenJournalTampered("UnknownFutureCapability"));
        // Revert operations are blocked when journal is tampered
        Assert.True(WcCapabilityPolicy.IsBlockedWhenJournalTampered(nameof(WcCapability.RevertLastSession)));
        Assert.True(WcCapabilityPolicy.IsBlockedWhenJournalTampered(nameof(WcCapability.RevertSession)));
        // ReadOnly and RepairJournal are allowed
        Assert.False(WcCapabilityPolicy.IsBlockedWhenJournalTampered(nameof(WcCapability.JournalIntegrity)));
        Assert.False(WcCapabilityPolicy.IsBlockedWhenJournalTampered(nameof(WcCapability.RepairJournal)));
    }

    [Fact]
    public void CleanEngine_ProcessCheckCache_ReducesCallsDramatically_AndBlocksAfterWindowExpires()
    {
        var allowedDir = Path.Combine(Path.GetTempPath(), "wc-p24-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(allowedDir);
        try
        {
            var f1 = Path.Combine(allowedDir, "real.tmp");
            File.WriteAllText(f1, "x");
            var info1 = new FileInfo(f1);
            var identity = SafeDeleter.CaptureIdentity(f1, info1.Length, info1.LastWriteTimeUtc);
            const int itemCount = 500;
            var items = new List<CleanItem>(itemCount);
            for (int i = 0; i < itemCount; i++)
            {
                items.Add(new CleanItem($"id-{i}", i % 2 == 0 ? "r1" : "r2", "Rule", f1, info1.Length, info1.LastWriteTimeUtc)
                {
                    Identity = identity
                });
            }

            var rules = new[]
            {
                new CleanRule { Id = "r1", Title = "R1", Risk = "low", Paths = [new CleanPath { Path = "${TMPDIR}/" + Path.GetFileName(allowedDir), MinAgeDays = 0 }], SkipIfRunning = ["chrome.exe"] },
                new CleanRule { Id = "r2", Title = "R2", Risk = "low", Paths = [new CleanPath { Path = "${TMPDIR}/" + Path.GetFileName(allowedDir), MinAgeDays = 0 }], SkipIfRunning = ["msedge.exe"] },
            };
            var scan = new CleanScan
            {
                SessionId = Guid.NewGuid(),
                TargetUserSid = "S-1-5-21-1",
                StartedUtc = DateTime.UtcNow,
                Items = items,
                MissingPaths = [],
                RejectedPaths = [],
            };

            var processChecks = 0;
            var fakeNow = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
            var chromeRunning = false;
            var deleter = new SafeDeleter(Path.Combine(_dir, "AuditPerf"),
                (files, _, _) => files.ToDictionary(x => x.Path, _ => DeleteOutcome.DeletedRecycled))
            {
                AuditKeyProvider = TestKey,
                AuditLineWriter = _ => { },
            };
            var engine = new CleanEngine(deleter)
            {
                UtcNow = () => fakeNow,
                IsProcessRunning = img =>
                {
                    Interlocked.Increment(ref processChecks);
                    return img == "chrome.exe" && chromeRunning;
                },
            };

            // 1) 500 items within one 500ms window -> <= 10 process checks (vs 1,000+ uncached)
            var swBatch = Stopwatch.StartNew();
            var receiptBatch = engine.Clean(scan, rules, items.Select(i => i.Id), DeleteMode.Recycle);
            swBatch.Stop();
            _output.WriteLine($"AFTER {itemCount} items: processChecks={processChecks}, elapsedMs={swBatch.ElapsedMilliseconds}");
            Assert.True(processChecks <= 10, $"Expected <= 10 process checks for {itemCount} items, got {processChecks}");
            Assert.Equal(itemCount, receiptBatch.Items.Count);

            // 2) Fake clock advances past 500ms mid-run and chrome.exe "starts" -> r1 becomes SkippedRunning and never unblocks
            processChecks = 0;
            var idx = 0;
            var smallItems = items.Take(20).ToList();
            var smallScan = new CleanScan
            {
                SessionId = Guid.NewGuid(), TargetUserSid = "S-1-5-21-1", StartedUtc = DateTime.UtcNow,
                Items = smallItems, MissingPaths = [], RejectedPaths = [],
            };
            var windowEngine = new CleanEngine(new SafeDeleter(Path.Combine(_dir, "AuditWin"),
                (files, _, _) => files.ToDictionary(x => x.Path, _ => DeleteOutcome.DeletedRecycled))
            {
                AuditKeyProvider = TestKey,
                AuditLineWriter = _ => { },
            })
            {
                UtcNow = () =>
                {
                    if (Interlocked.Increment(ref idx) > 10)
                    {
                        chromeRunning = true;
                        return fakeNow.AddMilliseconds(600);
                    }
                    return fakeNow;
                },
                IsProcessRunning = img =>
                {
                    Interlocked.Increment(ref processChecks);
                    return img == "chrome.exe" && chromeRunning;
                },
            };
            var winReceipt = windowEngine.Clean(smallScan, rules, smallItems.Select(i => i.Id), DeleteMode.Recycle);
            Assert.Contains(winReceipt.Items, i => i.Outcome == CleanOutcome.SkippedRunning);
            Assert.True(processChecks <= 6);
        }
        finally
        {
            try { if (Directory.Exists(allowedDir)) Directory.Delete(allowedDir, recursive: true); } catch { }
        }
    }
}
