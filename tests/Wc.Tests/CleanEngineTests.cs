using Wc.Core.Clean;
using Xunit;
using Xunit.Abstractions;

namespace Wc.Tests;

public sealed class CleanEngineTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir;
    private readonly string _outsideDir; // junction target - OUTSIDE the scanned root
    private readonly string _auditDir;

    public CleanEngineTests(ITestOutputHelper output)
    {
        _out = output;
        _dir = Path.Combine(Path.GetTempPath(), "wc-clean-" + Guid.NewGuid().ToString("N"));
        _outsideDir = _dir + "-outside";
        _auditDir = Path.Combine(_dir, "audit-out");
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_auditDir);
        Directory.CreateDirectory(Path.Combine(_dir, "nested"));
        Directory.CreateDirectory(_outsideDir);

        var old = DateTime.UtcNow.AddDays(-5);
        WriteFile("old.txt", "0123456789", old);            // 10 bytes, old
        WriteFile("fresh.txt", "fresh", DateTime.UtcNow);   // protected by age
        WriteFile(@"nested\old2.bin", new string('x', 1000), DateTime.UtcNow.AddDays(-3));
        WriteFile("locked.txt", "locked content here", old);
        // lives OUTSIDE the scanned root, reachable only through the junction below
        File.WriteAllText(Path.Combine(_outsideDir, "outer.txt"), "outer");
        File.SetLastWriteTimeUtc(Path.Combine(_outsideDir, "outer.txt"), old);

        // Junction (mklink /J needs no admin); scanner must not follow it.
        var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{Path.Combine(_dir, "junction")}\" \"{_outsideDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        mk!.WaitForExit();
        Assert.True(Directory.Exists(Path.Combine(_dir, "junction")), "junction fixture failed to create");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
        try { Directory.Delete(_outsideDir, recursive: true); } catch { }
    }

    private void WriteFile(string relative, string content, DateTime lastWriteUtc)
    {
        var full = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        File.SetLastWriteTimeUtc(full, lastWriteUtc);
    }

    private CleanRule Rule(int minAgeDays = 1) => new()
    {
        Id = "clean.test.app",
        Category = "cleaning",
        Title = "Тестовое правило",
        Risk = "low",
        Paths = [new CleanPath { Path = _dir, MinAgeDays = minAgeDays }],
    };

    private CleanEngine Engine() => new(new SafeDeleter(_auditDir));

    /// <summary>Rebuilds a scan with one item replaced - the shape a forged plan file has.</summary>
    private static CleanScan Tamper(CleanScan scan, string id, CleanItem replacement) => new()
    {
        SessionId = scan.SessionId,
        StartedUtc = scan.StartedUtc,
        Items = scan.Items.Select(i => i.Id == id ? replacement : i).ToArray(),
        MissingPaths = scan.MissingPaths,
        RejectedPaths = scan.RejectedPaths,
        SkippedRules = scan.SkippedRules,
        Truncated = scan.Truncated,
    };

    // ---------------- PathResolver ----------------

    [Fact]
    public void PathResolver_ResolvesKnownVars()
    {
        var resolved = PathResolver.Resolve(@"${LOCALAPPDATA}/some/Cache");
        Assert.DoesNotContain("${", resolved);
        Assert.Contains(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), resolved);
        Assert.DoesNotContain('/', resolved);
    }

    [Fact]
    public void PathResolver_UnknownVar_Throws()
    {
        Assert.ThrowsAny<ArgumentException>(() => PathResolver.Resolve(@"${EVIL_PATH}\x"));
    }

    // ---------------- DeletionPathPolicy ----------------

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:")]
    [InlineData(@"\\?\C:\some\path")]
    [InlineData(@"\\server\share\folder")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\config")]
    public void Policy_RejectsDangerousPaths(string path)
    {
        Assert.False(DeletionPathPolicy.IsAllowed(path, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData(@"C:\Users\somebody\AppData\Local\discord\Cache")]
    [InlineData(@"C:\Windows\SoftwareDistribution\Download")]
    public void Policy_AllowsNormalCachePaths(string path)
    {
        Assert.True(DeletionPathPolicy.IsAllowed(path, out _));
    }

    // ---------------- Analyze ----------------

    [Fact]
    public void Analyze_FindsOnlyOldFiles_SkipsFreshAndJunction()
    {
        var scan = Engine().Analyze([Rule()]);
        var paths = scan.Items.Select(i => Path.GetFileName(i.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("old.txt", paths);
        Assert.Contains("old2.bin", paths);
        Assert.Contains("locked.txt", paths);
        Assert.DoesNotContain("fresh.txt", paths);          // age guard
        Assert.DoesNotContain("outer.txt", paths);           // junction not followed
        Assert.DoesNotContain("junction", paths);
        Assert.False(scan.Truncated);
        Assert.Equal(10 + 1000 + 19, scan.TotalBytes);
    }

    [Fact]
    public void Analyze_AgeZeroIncludesEverything()
    {
        var scan = Engine().Analyze([Rule(minAgeDays: 0)]);
        var names = scan.Items.Select(i => Path.GetFileName(i.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("fresh.txt", names);
        Assert.Contains("old.txt", names);
    }

    [Fact]
    public void Analyze_RejectedPath_Reported()
    {
        // audit A5: policy rejections are visible in the scan result, never silent
        var rule = new CleanRule
        {
            Id = "clean.test.rejected",
            Category = "cleaning",
            Title = "rejected",
            Paths = [new CleanPath { Path = "${NOT_IN_ALLOWLIST}/x", MinAgeDays = 1 }],
        };
        var scan = Engine().Analyze([rule]);
        Assert.Empty(scan.Items);
        Assert.Contains(scan.RejectedPaths, r => r.Contains("NOT_IN_ALLOWLIST", StringComparison.Ordinal));
    }

    [Fact]
    public void Analyze_MissingPath_Reported()
    {
        var rule = new CleanRule
        {
            Id = "clean.test.missing",
            Category = "cleaning",
            Title = "missing",
            Paths = [new CleanPath { Path = Path.Combine(_dir, "no-such-dir"), MinAgeDays = 1 }],
        };
        var scan = Engine().Analyze([rule]);
        Assert.Single(scan.MissingPaths);
        Assert.Empty(scan.Items);
    }

    // ---------------- Clean ----------------

    [Fact]
    public void Clean_DeletesListedItemsAndAudits()
    {
        var engine = Engine();
        var scan = engine.Analyze([Rule()]);
        var ids = scan.Items.Where(i => Path.GetFileName(i.Path) == "old.txt")
                            .Select(i => i.Id).ToList();

        var receipt = engine.Clean(scan, [Rule()], ids, DeleteMode.Permanent);

        var item = Assert.Single(receipt.Items);
        Assert.Equal(CleanOutcome.DeletedPermanent, item.Outcome);
        Assert.Equal(10, item.Bytes);
        Assert.False(File.Exists(Path.Combine(_dir, "old.txt")));
        Assert.True(File.Exists(_engine_audit()), "audit log missing");
        var auditText = File.ReadAllText(_engine_audit());
        Assert.DoesNotContain("old.txt", auditText, StringComparison.Ordinal);
        Assert.Contains("\"PathHash\":", auditText, StringComparison.Ordinal);
        Assert.Contains("\"Mode\":\"Permanent\"", auditText, StringComparison.Ordinal);
    }

    [Fact]
    public void Clean_RecycleMode_CountsOnlyConfirmedReceipts()
    {
        var engine = new CleanEngine(new SafeDeleter(_auditDir, (items, _, _) =>
            items.ToDictionary(i => i.Path, _ => DeleteOutcome.DeletedRecycled)));
        var scan = engine.Analyze([Rule()]);
        var id = scan.Items.First(i => Path.GetFileName(i.Path) == "old.txt").Id;

        var receipt = engine.Clean(scan, [Rule()], [id], DeleteMode.Recycle);

        Assert.Equal(CleanOutcome.DeletedRecycled, Assert.Single(receipt.Items).Outcome);
        Assert.Equal(0, receipt.FreedBytes);
        Assert.Equal(10, receipt.RecycledBytes);
        Assert.True(File.Exists(Path.Combine(_dir, "old.txt"))); // mock, no real Shell operation
    }

    [Fact]
    public void Clean_UnknownId_FailsClosed()
    {
        var engine = Engine();
        var scan = engine.Analyze([Rule()]);
        var bogusId = "DEADBEEF000000000000000000000000";

        var receipt = engine.Clean(scan, [Rule()], [bogusId], DeleteMode.Permanent);

        var item = Assert.Single(receipt.Items);
        Assert.Equal(CleanOutcome.NotInSession, item.Outcome);
        Assert.Equal(0, receipt.FreedBytes);
    }

    [Fact]
    public void Clean_FileChangedAfterScan_Skipped()
    {
        var engine = Engine();
        var scan = engine.Analyze([Rule()]);
        var target = scan.Items.First(i => Path.GetFileName(i.Path) == "old2.bin");
        File.AppendAllText(target.Path, "APPENDED"); // changes size + mtime

        var receipt = engine.Clean(scan, [Rule()], [target.Id], DeleteMode.Permanent);

        var item = Assert.Single(receipt.Items);
        Assert.Equal(CleanOutcome.SkippedChanged, item.Outcome);
        Assert.True(File.Exists(target.Path));
    }

    [Fact]
    public void Clean_LockedFile_SkippedWithReason()
    {
        var engine = Engine();
        var scan = engine.Analyze([Rule()]);
        var lockedPath = Path.Combine(_dir, "locked.txt");
        var id = scan.Items.First(i => i.Path == lockedPath).Id;

        using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var receipt = engine.Clean(scan, [Rule()], [id], DeleteMode.Permanent);
            Assert.Equal(CleanOutcome.SkippedLocked, Assert.Single(receipt.Items).Outcome);
        }
        Assert.True(File.Exists(lockedPath));
    }

    [Fact]
    public void Clean_Exclusions_SkipListedPaths()
    {
        var engine = Engine();
        var scan = engine.Analyze([Rule()]);
        var oldId = scan.Items.First(i => Path.GetFileName(i.Path) == "old.txt").Id;

        var receipt = engine.Clean(scan, [Rule()], [oldId], DeleteMode.Permanent,
            exclusions: [Path.Combine(_dir, "old.txt")]);

        Assert.Equal(CleanOutcome.SkippedExcluded, Assert.Single(receipt.Items).Outcome);
        Assert.True(File.Exists(Path.Combine(_dir, "old.txt")));
    }

    [Fact]
    public void Clean_ItemOutsideItsRuleRoot_IsSkippedUnsafe()
    {
        // audit S1: the plan is a user-writable file. Even a well-formed item (right id,
        // right size/mtime) must not be deleted when its path is outside the roots of the
        // rule it claims to belong to - otherwise a forged plan drives an ELEVATED delete
        // into any folder the user can name.
        var engine = Engine();
        var scan = engine.Analyze([Rule()]);
        var target = scan.Items.First(i => Path.GetFileName(i.Path) == "old.txt");
        var outside = Path.Combine(_outsideDir, "outer.txt");
        var info = new FileInfo(outside);
        var forged = target with { Path = outside, Bytes = info.Length, LastWriteUtc = info.LastWriteTimeUtc };
        var tampered = Tamper(scan, target.Id, forged);

        var receipt = engine.Clean(tampered, [Rule()], [target.Id], DeleteMode.Permanent);

        var item = Assert.Single(receipt.Items);
        Assert.Equal(CleanOutcome.SkippedUnsafe, item.Outcome);
        Assert.Contains("вне корней", item.Detail, StringComparison.Ordinal);
        Assert.True(File.Exists(outside), "the file outside the rule root must survive");
    }

    [Fact]
    public void Clean_ItemWhoseRuleIsNotInTheRequest_IsSkippedUnsafe()
    {
        // audit S1: containment is checked against the rules the caller passes (the ones
        // the catalog resolves), not against whatever rule id the plan claims.
        var engine = Engine();
        var scan = engine.Analyze([Rule()]);
        var target = scan.Items.First(i => Path.GetFileName(i.Path) == "old.txt");
        var forged = target with { RuleId = "clean.other.rule" };
        var tampered = Tamper(scan, target.Id, forged);

        var receipt = engine.Clean(tampered, [Rule()], [target.Id], DeleteMode.Permanent);

        var item = Assert.Single(receipt.Items);
        Assert.Equal(CleanOutcome.SkippedUnsafe, item.Outcome);
        Assert.Contains("не входит в запрос", item.Detail, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_dir, "old.txt")));
    }

    private CleanItem MakeCandidate(int index)
    {
        var path = Path.Combine(_dir, $"batch{index}.tmp");
        File.WriteAllText(path, new string('x', 10 + index));
        var info = new FileInfo(path);
        var item = new CleanItem(CleanEngine.ItemId(path), "clean.test.batch", "test", path,
            info.Length, info.LastWriteTimeUtc)
        {
            Identity = SafeDeleter.CaptureIdentity(path, info.Length, info.LastWriteTimeUtc)
        };
        Assert.NotNull(item.Identity);
        return item;
    }

    [Fact]
    public void SafeDeleter_BatchRecycle_VerifiesAndAuditsConfirmedItems()
    {
        var calls = 0;
        var deleter = new SafeDeleter(_auditDir, (items, _, _) =>
        {
            calls++;
            return items.ToDictionary(i => i.Path, _ => DeleteOutcome.DeletedRecycled);
        });
        var verified = Enumerable.Range(0, 7).Select(MakeCandidate).ToList();
        var locked = MakeCandidate(7);
        using (File.Open(locked.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(DeleteOutcome.Locked, SafeDeleter.VerifyForRecycle(locked));
        Assert.All(verified, item => Assert.Equal(DeleteOutcome.Verified, SafeDeleter.VerifyForRecycle(item)));
        var progress = new List<(int, int)>();
        var results = deleter.DeleteBatchRecycled(verified, Guid.NewGuid(),
            (done, total) => progress.Add((done, total)));
        Assert.Equal(1, calls);
        Assert.Equal(7, results.Count);
        Assert.All(results, r => Assert.Equal(DeleteOutcome.DeletedRecycled, r.Outcome));
        Assert.All(verified, f => Assert.True(File.Exists(f.Path))); // the fake never changes files
        Assert.True(File.Exists(locked.Path));
        var audit = File.ReadAllText(deleter.AuditFile);
        Assert.DoesNotContain("batch0.tmp", audit, StringComparison.Ordinal);
        Assert.Contains("\"PathHash\":", audit, StringComparison.Ordinal);
        Assert.Equal(7, audit.Split('\n').Count(l => l.Contains("\"RuleId\":\"clean.test.batch\"")));
        Assert.Equal((7, 7), progress[^1]);
    }

    [Fact]
    public void SafeDeleter_BatchRecycle_PartialFailure_RequiresPositivePerFileReceipt()
    {
        var verified = Enumerable.Range(0, 4).Select(MakeCandidate).ToList();
        var deleter = new SafeDeleter(_auditDir, (items, _, _) => new Dictionary<string, DeleteOutcome>
        {
            [items[0].Path] = DeleteOutcome.DeletedRecycled,
            [items[1].Path] = DeleteOutcome.DeletedRecycled,
            [items[2].Path] = DeleteOutcome.DeletedPermanent, // invalid in recycle mode
            // no receipt for the fourth file
        });
        var batch = deleter.DeleteBatchRecycled(verified, Guid.NewGuid());
        Assert.Equal(2, batch.Count(r => r.Outcome == DeleteOutcome.DeletedRecycled));
        Assert.Equal(2, batch.Count(r => r.Outcome == DeleteOutcome.Failed));
        Assert.Equal(21, batch.Sum(r => r.Bytes));
        Assert.All(batch, r => Assert.True(File.Exists(r.Path)));
    }

    [Fact]
    public void Clean_BrowserStartedAfterScan_SkipsWholeRule()
    {
        // audit M-7: SkipIfRunning was only honored in Analyze. A browser started
        // AFTER the scan must not have its cache deleted underneath it.
        var scanEngine = new CleanEngine(new SafeDeleter(_auditDir)) { IsProcessRunning = _ => false }; // nothing running at scan time
        var rule = Rule();
        rule.SkipIfRunning = ["chrome.exe"];
        var scan = scanEngine.Analyze([rule]);
        Assert.NotEmpty(scan.Items);

        var cleanEngine = new CleanEngine(new SafeDeleter(_engine_audit() + "-m7")) { IsProcessRunning = _ => true };
        var receipt = cleanEngine.Clean(scan, [rule], scan.Items.Select(i => i.Id), DeleteMode.Permanent);

        Assert.NotEmpty(receipt.Items);
        Assert.All(receipt.Items, i => Assert.Equal(CleanOutcome.SkippedRunning, i.Outcome));
        Assert.Equal(0, receipt.FreedBytes);
        Assert.All(scan.Items, i => Assert.True(File.Exists(i.Path), $"{i.Path} must survive"));
    }

    [Fact]
    public void Clean_BrowserStartedBetweenRecycleChunks_StopsSubsequentChunksAsSkippedRunning()
    {
        var chunkDir = Path.Combine(_dir, "chunks");
        Directory.CreateDirectory(chunkDir);
        for (var i = 0; i < 210; i++)
        {
            var p = Path.Combine(chunkDir, $"f{i:D3}.tmp");
            File.WriteAllText(p, "data");
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-2));
        }

        var rule = new CleanRule
        {
            Id = "clean.browser.test",
            Title = "Browser Test",
            Risk = "low",
            Paths = [new CleanPath { Path = "${TMPDIR}/" + Path.GetRelativePath(PathResolver.Resolve("${TMPDIR}"), chunkDir).Replace('\\', '/'), MinAgeDays = 1 }],
            SkipIfRunning = ["chrome.exe"],
        };

        var running = false;
        var batchCalls = 0;
        var deleter = new SafeDeleter(_auditDir, (files, _, _) =>
        {
            batchCalls++;
            var dict = files.ToDictionary(f => f.Path, _ => DeleteOutcome.DeletedRecycled);
            // Simulate browser launching while the first 200-item chunk runs.
            running = true;
            return dict;
        });
        var engine = new CleanEngine(deleter) { IsProcessRunning = _ => running };
        var scan = engine.Analyze([rule]);
        Assert.Equal(210, scan.Items.Count);

        var receipt = engine.Clean(scan, [rule], scan.Items.Select(i => i.Id), DeleteMode.Recycle);

        Assert.Equal(1, batchCalls);
        Assert.Equal(200, receipt.Items.Count(i => i.Outcome == CleanOutcome.DeletedRecycled));
        Assert.Equal(10, receipt.Items.Count(i => i.Outcome == CleanOutcome.SkippedRunning));
    }

    // ---------------- catalog loader ----------------

    [Fact]
    public void RealCleaningCatalog_LoadsStrictly()
    {
        var path = FindUp("cleaning.json");
        Assert.True(File.Exists(path), $"catalog missing: {path}");
        var doc = CleanRuleStore.Load(path);
        Assert.Equal(1, doc.SchemaVersion);
        Assert.Equal("cleaning", doc.Category);
        Assert.True(doc.Entries.Count >= 40, $"expected >= 40 rules, got {doc.Entries.Count}");
        Assert.All(doc.Entries, r =>
        {
            Assert.False(string.IsNullOrWhiteSpace(r.Id));
            Assert.NotEmpty(r.Paths);
            Assert.All(r.Paths, p =>
            {
                Assert.Contains("${", p.Path);
                Assert.True(p.MinAgeDays >= 0);
            });
            Assert.False(r.DefaultSelected);
        });
        Assert.Equal(doc.Entries.Count, doc.Entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void RealCleaningCatalog_AnalyzesWithoutThrowing()
    {
        // Read-only smoke over the real catalog: resolves real user paths, must not throw
        // and must never plan anything outside the policy.
        // Live host caches (e.g. Gradle transforms) may transiently fail CaptureIdentity
        // (hardlinks, locks, or files changing mid-scan); those are safely excluded from the
        // plan, whereas any policy/resolver rejection is a real defect and fails the test.
        var doc = CleanRuleStore.Load(FindUp("cleaning.json"));
        var scan = Engine().Analyze(doc.Entries);
        var policyOrResolverRejections = scan.RejectedPaths
            .Where(p => !p.EndsWith(" (file identity unavailable)", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(policyOrResolverRejections);
        var transientCount = scan.RejectedPaths.Count - policyOrResolverRejections.Count;
        _out.WriteLine($"cleaning catalog: {scan.Items.Count} files, {scan.TotalBytes / 1024.0 / 1024.0:F1} MB, missing paths: {scan.MissingPaths.Count}, transient identity skips: {transientCount}");
    }

    [Fact]
    public void TelegramRule_TargetsOnlyConfirmedCaches_AndExcludesWebViewAndProfileState()
    {
        var doc = CleanRuleStore.Load(FindUp("cleaning.json"));
        var telegram = Assert.Single(doc.Entries, e => e.Id == "clean.app.telegram");

        Assert.DoesNotContain(telegram.Paths, p => p.Path.EndsWith("/tdata/user_data", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(telegram.Paths, p => p.Path == "${APPDATA}/Telegram Desktop/tdata/user_data/cache");
        Assert.Contains(telegram.Paths, p => p.Path == "${APPDATA}/Telegram Desktop/tdata/user_data/media_cache");
        Assert.Contains(telegram.Paths, p => p.Path == "${APPDATA}/Telegram Desktop/tdata/emoji");

        var fakeRoaming = Path.Combine(_dir, "roaming");
        var tdata = Path.Combine(fakeRoaming, "Telegram Desktop", "tdata");
        var cacheFile = Path.Combine(tdata, "user_data", "cache", "c1.bin");
        var mediaFile = Path.Combine(tdata, "user_data", "media_cache", "m1.bin");
        var emojiFile = Path.Combine(tdata, "emoji", "e1.bin");
        var webviewFile = Path.Combine(tdata, "user_data", "webview", "state.db");
        var accountFile = Path.Combine(tdata, "D877F783D5D3EF8C", "map0");
        foreach (var path in new[] { cacheFile, mediaFile, emojiFile, webviewFile, accountFile })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "payload");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-5));
        }

        // Evaluate the exact subpaths from the Telegram rule inside our %TEMP% fixture root.
        var tempRoot = PathResolver.Resolve("${TMPDIR}");
        var relativeRule = new CleanRule
        {
            Id = telegram.Id,
            Title = telegram.Title,
            Risk = telegram.Risk,
            Paths = telegram.Paths
                .Where(p => p.Path.StartsWith("${APPDATA}/", StringComparison.Ordinal))
                .Select(p => new CleanPath
                {
                    Path = "${TMPDIR}/" + Path.GetRelativePath(
                        tempRoot,
                        Path.Combine(fakeRoaming, p.Path["${APPDATA}/".Length..])).Replace('\\', '/'),
                    MinAgeDays = p.MinAgeDays,
                })
                .ToList(),
        };

        var scan = new CleanEngine(new SafeDeleter(_auditDir)).Analyze([relativeRule]);
        Assert.Empty(scan.RejectedPaths);
        var planned = scan.Items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(cacheFile, planned);
        Assert.Contains(mediaFile, planned);
        Assert.Contains(emojiFile, planned);
        Assert.DoesNotContain(webviewFile, planned);
        Assert.DoesNotContain(accountFile, planned);
    }

    private string _engine_audit() => Path.Combine(_auditDir, "deletion-audit.jsonl");

    private static string FindUp(string file)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "catalog", file);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        return Path.Combine(AppContext.BaseDirectory, file);
    }
}
