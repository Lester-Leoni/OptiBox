using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Primitives;
using Wc.Core.Startup;
using Xunit;

namespace Wc.Tests;

/// <summary>Regression tests for the audit fixes (broker integrity, path safety,
/// TOCTOU-safe deletion, batch journal, Pending revert, scan cap).</summary>
public sealed class AuditFixesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-audit-" + Guid.NewGuid().ToString("N"));
    private readonly string _sandbox = $@"HKCU:\SOFTWARE\OptiBoxTests_{Guid.NewGuid():N}";

    public AuditFixesTests()
    {
        Directory.CreateDirectory(_dir);
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        root.CreateSubKey(_sandbox[6..], writable: true).Dispose();
    }

    public void Dispose()
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            root.DeleteSubKeyTree(_sandbox[6..], throwOnMissingSubKey: false);
        }
        catch { }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string AgentPath() => Path.Combine(AppContext.BaseDirectory, "Wc.Agent.exe");

    // ---------------- broker integrity ----------------

    [NonElevatedFact]
    public void Agent_TamperedJobsFile_RefusesWholeBatch()
    {
        // The parent hashed one job list; an attacker swapped jobs.json afterwards.
        var session = Path.Combine(_dir, "session");
        Directory.CreateDirectory(session);
        var original = Encoding.UTF8.GetBytes("""[{"Cap":"PlanCatalogEntry","Payload":"{\"EntryId\":\"privacy.personalization.tailored\"}"}]""");
        var tampered = Encoding.UTF8.GetBytes("""[{"Cap":"FlushDns","Payload":"{}"}]""");
        File.WriteAllBytes(Path.Combine(session, "jobs.json"), tampered);

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = AgentPath(),
            Arguments = BrokerJobRunner.BuildArguments(session, BrokerIntegrity.HashHex(original)),
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        Assert.True(proc.WaitForExit(60_000));
        Assert.Equal(4, proc.ExitCode);
        Assert.False(File.Exists(Path.Combine(session, "results.json")), "nothing may run after a hash mismatch");
    }

    [Fact]
    public void Agent_WithoutHashArgument_Refuses()
    {
        var session = Path.Combine(_dir, "session2");
        Directory.CreateDirectory(session);
        File.WriteAllText(Path.Combine(session, "jobs.json"), """[{"Cap":"FlushDns","Payload":"{}"}]""");
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = AgentPath(),
            Arguments = $"--session \"{session}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        Assert.True(proc.WaitForExit(60_000));
        Assert.Equal(2, proc.ExitCode);
    }

    [NonElevatedFact]
    public void Agent_SetStartupEntry_RefusesArbitraryRegistryPath()
    {
        // Before the fix any path was accepted - an elevated "write anywhere" primitive.
        var payload = JsonSerializer.Serialize(new BrokerJobs.SetStartupPayload($@"{_sandbox}\Anything", "Value", Enable: false));
        var result = BrokerJobRunner.RunJobs(AgentPath(),
            [new BrokerJobRunner.JobRequest(WcCapability.SetStartupEntry, payload)], elevate: false, timeoutMs: 120_000);
        Assert.False(result.Ok);
        Assert.Contains("StartupApproved", result.Error, StringComparison.Ordinal);
        Assert.False(RegistryService.ReadValue($@"{_sandbox}\Anything", "Value")?.Existed ?? false);
    }

    [Theory]
    [InlineData(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "x")]
    [InlineData(@"HKLM:\SYSTEM\CurrentControlSet\Services\WinDefend", "Start")]
    [InlineData(@"HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "")]
    [InlineData(@"HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "OptiBox_no_such_entry_\u0001")]
    public void StartupToggleGuard_RejectsForeignTargets(string path, string name)
    {
        Assert.False(StartupService.IsAllowedToggleTarget(path, name, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [LiveFact("WC_RUN_LIVE_TESTS")]
    public void StartupToggleGuard_AllowsRun32TargetForExistingWow64Entry()
    {
        // audit S3: a 32-bit autostart lives in Wow6432Node\...\Run and is approved in
        // StartupApproved\Run32. The old code wrote Wow6432Node\...\StartupApproved\Run -
        // a key Windows does not read, so "disabled" was a silent no-op (and HKCU 32-bit
        // entries were not even enumerated).
        const string run32 = @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Run";
        const string approved32 = @"HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
        var name = "OptiBoxTest32_" + Guid.NewGuid().ToString("N")[..8];
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        var existedBefore = root.OpenSubKey(run32) is not null;
        using (var run = root.CreateSubKey(run32, writable: true)) run.SetValue(name, @"C:\x.exe");
        try
        {
            Assert.True(StartupService.IsAllowedToggleTarget(approved32, name, out var reason), reason);
            Assert.False(StartupService.IsAllowedToggleTarget(approved32, name + "_missing", out _));
            var entry = Assert.Single(StartupService.Enumerate(), e => e.Name == name);
            Assert.Equal("HKCU-Wow64", entry.Source);
            Assert.Equal(approved32, entry.ApprovedPath);
            Assert.True(entry.Enabled); // no approved bytes yet = enabled
        }
        finally
        {
            using (var run = root.OpenSubKey(run32, writable: true))
                run?.DeleteValue(name, throwOnMissingValue: false);
            if (!existedBefore) root.DeleteSubKey(run32, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void EmbeddedCatalogs_LoadAndMatchRepoFiles()
    {
        var privacy = CatalogStore.LoadEmbedded(EmbeddedCatalog.Privacy);
        var apps = CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps);
        var cleaning = CleanRuleStore.LoadEmbedded();
        Assert.NotEmpty(privacy.Entries);
        Assert.NotEmpty(apps.Entries);
        Assert.NotEmpty(cleaning.Entries);
        Assert.DoesNotContain(privacy.Entries.SelectMany(e => e.Payload), o => o.Name == "MaxTelemetryAllowed");
    }

    // ---------------- path policy ----------------

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Temp\..\..\..\..\Windows\System32")]
    [InlineData(@"C:\Users\x\AppData\Local\Temp\.\foo")]
    [InlineData(@"C:\Users\x\AppData\Local\Temp\*")]
    [InlineData(@"C:\Users\x\AppData\Local\Temp\file.txt:stream")]
    public void Policy_RejectsTraversalWildcardsAndStreams(string path)
    {
        Assert.False(DeletionPathPolicy.IsAllowed(path, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData(@"C:\Foo\bar.txt", @"C:\Foo", true)]
    [InlineData(@"C:\Foo", @"C:\Foo\", true)]
    [InlineData(@"C:\FooBar\bar.txt", @"C:\Foo", false)]
    [InlineData(@"C:\foo\x", @"C:\FOO", true)]
    public void PathPrefix_MatchesOnSegmentBoundary(string path, string prefix, bool expected)
    {
        Assert.Equal(expected, PathPrefix.IsUnder(path, prefix));
    }

    // ---------------- scan cap ----------------

    [Fact]
    public void FileScanner_CapReached_ReportsTruncated()
    {
        for (var i = 0; i < 5; i++) File.WriteAllText(Path.Combine(_dir, $"f{i}.tmp"), "x");
        var (files, truncated) = FileScanner.Scan(_dir, 0, null, maxFiles: 3);
        Assert.Equal(3, files.Count);
        Assert.True(truncated);

        var (all, notTruncated) = FileScanner.Scan(_dir, 0, null, maxFiles: 100);
        Assert.Equal(5, all.Count);
        Assert.False(notTruncated);
    }

    [Fact]
    public void Analyze_OverlappingRules_NoDuplicateItems_NoMarkerItems()
    {
        File.WriteAllText(Path.Combine(_dir, "a.tmp"), "abc");
        var rules = new[]
        {
            new CleanRule { Id = "clean.test.one", Title = "one", Paths = [new CleanPath { Path = _dir, MinAgeDays = 0 }] },
            new CleanRule { Id = "clean.test.two", Title = "two", Paths = [new CleanPath { Path = _dir, MinAgeDays = 0 }] },
        };
        var scan = new CleanEngine(new SafeDeleter(Path.Combine(_dir, "..", Path.GetFileName(_dir) + "-audit"))).Analyze(rules);
        var item = Assert.Single(scan.Items);
        Assert.Equal(3, item.Bytes);
        Assert.False(scan.Truncated);
        Assert.DoesNotContain(scan.Items, i => i.Bytes == 0 && Directory.Exists(i.Path));
    }

    // ---------------- TOCTOU-safe deletion ----------------

    private static void MakeJunction(string link, string target)
    {
        using var mk = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        mk.WaitForExit();
        Assert.True(Directory.Exists(link), "junction fixture failed");
    }

    [Theory]
    [InlineData(DeleteMode.Permanent)]
    [InlineData(DeleteMode.Recycle)]
    public void Clean_ParentSwappedForJunctionAfterScan_DoesNotDeleteTarget(DeleteMode mode)
    {
        // Scan sees root\cache\victim.dat. Then an attacker renames "cache" away and puts
        // a junction "cache" -> protected folder containing a file with the SAME name,
        // size and timestamp (so the size/mtime re-measure passes). The deleter must
        // notice that the path now resolves elsewhere and refuse.
        var root = Path.Combine(_dir, "root");
        var cache = Path.Combine(root, "cache");
        var protectedDir = Path.Combine(_dir, "protected");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(protectedDir);
        var stamp = DateTime.UtcNow.AddDays(-10);
        File.WriteAllText(Path.Combine(cache, "victim.dat"), "same-size!");
        File.SetLastWriteTimeUtc(Path.Combine(cache, "victim.dat"), stamp);
        var protectedFile = Path.Combine(protectedDir, "victim.dat");
        File.WriteAllText(protectedFile, "same-size!");
        File.SetLastWriteTimeUtc(protectedFile, stamp);

        var engine = new CleanEngine(new SafeDeleter(Path.Combine(_dir, "audit")));
        var swapRule = new CleanRule { Id = "clean.test.swap", Title = "swap", Paths = [new CleanPath { Path = root, MinAgeDays = 1 }] };
        var scan = engine.Analyze([swapRule]);
        Assert.Single(scan.Items);

        Directory.Move(cache, cache + "-moved");
        MakeJunction(cache, protectedDir);

        var receipt = engine.Clean(scan, [swapRule], scan.Items.Select(i => i.Id), mode);
        var r = Assert.Single(receipt.Items);
        Assert.Equal(CleanOutcome.SkippedUnsafe, r.Outcome);
        Assert.True(File.Exists(protectedFile), "the file behind the junction must survive");
    }

    [Fact]
    public void PinnedHandle_BlocksRenamingParentFolder()
    {
        // The recycle path relies on this NTFS rule: while a handle to a file is open,
        // no ancestor folder can be renamed (so it cannot be swapped for a junction).
        var sub = Path.Combine(_dir, "pin");
        Directory.CreateDirectory(sub);
        var file = Path.Combine(sub, "x.tmp");
        File.WriteAllText(file, "x");
        using (var h = SafeDeleter.OpenPinned(file, forDelete: false, out var err))
        {
            Assert.False(h.IsInvalid, $"open failed: {err}");
            Assert.ThrowsAny<IOException>(() => Directory.Move(sub, sub + "-renamed"));
        }
        Directory.Move(sub, sub + "-renamed"); // works once the handle is closed
    }

    [Fact]
    public void Clean_PermanentMode_DeletesThroughHandle_AndAudits()
    {
        var target = Path.Combine(_dir, "perm");
        Directory.CreateDirectory(target);
        var f = Path.Combine(target, "junk.tmp");
        File.WriteAllText(f, "0123456789");
        File.SetAttributes(f, FileAttributes.ReadOnly); // read-only temp files are common
        var audit = Path.Combine(_dir, "audit-perm");
        var engine = new CleanEngine(new SafeDeleter(audit));
        var permRule = new CleanRule { Id = "clean.test.perm", Title = "perm", Paths = [new CleanPath { Path = target, MinAgeDays = 0 }] };
        var scan = engine.Analyze([permRule]);
        var receipt = engine.Clean(scan, [permRule], scan.Items.Select(i => i.Id), DeleteMode.Permanent);
        Assert.Equal(CleanOutcome.DeletedPermanent, Assert.Single(receipt.Items).Outcome);
        Assert.Equal(10, receipt.FreedBytes);
        Assert.False(File.Exists(f));
        var auditText = File.ReadAllText(Path.Combine(audit, "deletion-audit.jsonl"));
        Assert.DoesNotContain("junk.tmp", auditText, StringComparison.Ordinal);
        Assert.Contains("\"PathHash\":", auditText, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecuteBatch_RefusedServiceOp_DoesNotStopRegistryEntries()
    {
        // partial-apply honesty (§7 item 7): a refused step is reported per entry and the
        // rest of the batch still applies - here a protected service is refused (H-2)
        // while the registry entry after it applies normally.
        var engine = new ApplyEngine(Path.Combine(_dir, "data4"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp(), journalMac: IsolatedJournalSigner.New());
        var svcEntry = new CatalogEntry
        {
            Id = "privacy.test.svc",
            Category = "privacy",
            Title = "svc",
            Risk = "low",
            Verification = new CatalogVerification { Evidence = "test", VerifiedAt = "2026-11-22", References = [] },
            Payload = [new CatalogOp { Op = "service", Name = "WinDefend", Startup = "Disabled" }],
        };

        var batch = engine.ExecuteBatch([svcEntry, Entry("privacy.test.after", "After")]);

        Assert.Equal(1, batch.Entries[0].Refused);
        Assert.Equal(1, batch.Entries[1].Applied);
        Assert.True(RegistryService.ReadValue($@"{_sandbox}\After", "Flag")!.Existed);
    }

    // ---------------- batch apply + journal ----------------

    private CatalogEntry Entry(string id, string sub) => new()
    {
        Id = id,
        Category = "privacy",
        Title = id,
        Risk = "low",
        Verification = new CatalogVerification { Evidence = "test", VerifiedAt = "2026-11-21", References = [] },
        Payload = [new CatalogOp { Op = "registry", Path = $@"{_sandbox}\{sub}", Name = "Flag", Type = "dword", Value = "1" }],
    };

    [Fact]
    public void ExecuteBatch_OneSession_RevertUndoesWholeBatch()
    {
        var engine = new ApplyEngine(Path.Combine(_dir, "data"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp(), journalMac: IsolatedJournalSigner.New());
        var batch = engine.ExecuteBatch([Entry("privacy.test.a", "A"), Entry("privacy.test.b", "B")]);

        Assert.Equal(2, batch.Entries.Count);
        Assert.All(batch.Entries, e => Assert.Equal(batch.SessionId, e.SessionId));
        Assert.Single(engine.Journal.ListSessions());

        var newest = engine.Journal.ListSessions()[0].SessionId;
        var reverts = engine.RevertSession(newest);
        Assert.Equal(2, reverts.Count);
        Assert.All(reverts, r => Assert.Equal(RevertOutcome.Restored, r.Outcome));
        Assert.True(RegistryService.ReadValue($@"{_sandbox}\A", "Flag") is null or { Existed: false }, "A: value absent or shell gone");
        Assert.True(RegistryService.ReadValue($@"{_sandbox}\B", "Flag") is null or { Existed: false }, "B: value absent or shell gone");
    }

    [Fact]
    public void ExecuteBatch_UnexpectedError_IsReportedAndRestContinues()
    {
        var engine = new ApplyEngine(Path.Combine(_dir, "data2"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp(), journalMac: IsolatedJournalSigner.New());
        var broken = Entry("privacy.test.broken", "X");
        broken.Payload[0].Value = "not-a-number"; // FormatException inside the primitive
        var batch = engine.ExecuteBatch([broken, Entry("privacy.test.ok", "OK")]);

        Assert.Equal(1, batch.Entries[0].Failed);
        Assert.Equal(1, batch.Entries[1].Applied);
    }

    [Fact]
    public void Revert_PendingEntryFromCrashedRun_IsRestored()
    {
        // Simulates a crash between the registry write and journal Complete: the entry
        // stays Pending, but carries the intended after-state recorded up front.
        var dataRoot = Path.Combine(_dir, "data3");
        var path = $@"{_sandbox}\Crash";
        var journal = new RevertJournal(WcPathsJournal(dataRoot), mac: IsolatedJournalSigner.New(), indexPath: Path.Combine(dataRoot, "journal.index"));
        var session = journal.StartSession();
        var before = new RegistryOpData(path, "Flag", false, (int)RegistryValueKind.None, null);
        var after = new RegistryOpData(path, "Flag", true, (int)RegistryValueKind.DWord, "1");
        journal.RecordPending("registry", $@"{path}\Flag", JsonSerializer.Serialize(before), "set dword 1", JsonSerializer.Serialize(after));
        using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
        using (var key = root.CreateSubKey(path[6..], writable: true))
            key.SetValue("Flag", 1, RegistryValueKind.DWord); // the mutation that did happen

        var reverts = new ApplyEngine(dataRoot, journalMac: IsolatedJournalSigner.New()).RevertSession(session);
        Assert.Equal(RevertOutcome.Restored, Assert.Single(reverts).Outcome);
        Assert.False(RegistryService.ReadValue(path, "Flag")!.Existed);
    }

    [Fact]
    public void Revert_PendingEntryThatNeverMutated_IsAlreadyRestored()
    {
        var dataRoot = Path.Combine(_dir, "data4");
        var path = $@"{_sandbox}\NoMutation";
        var journal = new RevertJournal(WcPathsJournal(dataRoot), mac: IsolatedJournalSigner.New(), indexPath: Path.Combine(dataRoot, "journal.index"));
        var session = journal.StartSession();
        var before = new RegistryOpData(path, "Flag", false, (int)RegistryValueKind.None, null);
        var after = new RegistryOpData(path, "Flag", true, (int)RegistryValueKind.DWord, "1");
        journal.RecordPending("registry", $@"{path}\Flag", JsonSerializer.Serialize(before), "set dword 1", JsonSerializer.Serialize(after));

        var reverts = new ApplyEngine(dataRoot, journalMac: IsolatedJournalSigner.New()).RevertSession(session);
        Assert.Equal(RevertOutcome.AlreadyRestored, Assert.Single(reverts).Outcome);
    }

    private static string WcPathsJournal(string root) => Wc.Core.WcPaths.JournalDir(root);

    // ---------------- browser caches: '*' profiles + skipIfRunning ----------------

    private string MakeBrowserTree()
    {
        // <dir>\UserData\{Default,Profile 1}\Cache\Cache_Data\f + a junction "Evil" -> outside
        var ud = Path.Combine(_dir, "UserData");
        foreach (var prof in new[] { "Default", "Profile 1" })
        {
            var c = Path.Combine(ud, prof, "Cache", "Cache_Data");
            Directory.CreateDirectory(c);
            File.WriteAllText(Path.Combine(c, "data_1"), "12345");
        }
        Directory.CreateDirectory(Path.Combine(ud, "Crashpad")); // profile-level folder without a cache
        var outside = Path.Combine(_dir, "outside", "Cache", "Cache_Data");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.me"), "x");
        MakeJunction(Path.Combine(ud, "Evil"), Path.Combine(_dir, "outside"));
        return ud;
    }

    [Fact]
    public void Expand_WildcardSegment_ListsProfiles_SkipsJunctions()
    {
        var ud = MakeBrowserTree();
        var expanded = PathResolver.Expand(ud + @"\*\Cache\Cache_Data");
        Assert.Contains(Path.Combine(ud, "Default", "Cache", "Cache_Data"), expanded);
        Assert.Contains(Path.Combine(ud, "Profile 1", "Cache", "Cache_Data"), expanded);
        Assert.DoesNotContain(expanded, p => p.Contains(@"\Evil\", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@"C:\Users\x\Profile*\Cache")]
    [InlineData(@"C:\*\Cache")]
    public void Expand_RejectsPartialOrRootWildcards(string template)
    {
        Assert.ThrowsAny<ArgumentException>(() => PathResolver.Expand(template));
    }

    [Fact]
    public void Analyze_BrowserRule_ScansAllProfiles_NotTheJunction()
    {
        var ud = MakeBrowserTree();
        var rule = new CleanRule { Id = "clean.test.browser", Title = "browser", Paths = [new CleanPath { Path = ud + @"\*\Cache\Cache_Data", MinAgeDays = 0 }], SkipIfRunning = ["wc-test-browser.exe"] };
        var engine = new CleanEngine(new SafeDeleter(Path.Combine(_dir, "audit-b"))) { IsProcessRunning = _ => false };
        var scan = engine.Analyze([rule]);
        Assert.Equal(2, scan.Items.Count);
        Assert.DoesNotContain(scan.Items, i => i.Path.Contains("keep.me", StringComparison.Ordinal));
        Assert.Empty(scan.MissingPaths); // "Crashpad" without a cache is normal, not "missing"
    }

    [Fact]
    public void Analyze_BrowserRunning_RuleSkippedWithReason()
    {
        var ud = MakeBrowserTree();
        var rule = new CleanRule { Id = "clean.test.browser", Title = "browser", Paths = [new CleanPath { Path = ud + @"\*\Cache\Cache_Data", MinAgeDays = 0 }], SkipIfRunning = ["chrome.exe"] };
        var engine = new CleanEngine(new SafeDeleter(Path.Combine(_dir, "audit-c"))) { IsProcessRunning = img => img == "chrome.exe" };
        var scan = engine.Analyze([rule]);
        Assert.Empty(scan.Items);
        var skipped = Assert.Single(scan.SkippedRules);
        Assert.Contains("chrome.exe", skipped.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Catalog_BrowserRules_ArePresentAndGuarded()
    {
        var rules = CleanRuleStore.LoadEmbedded().Entries.Where(r => r.Group == "Браузеры").ToList();
        Assert.Contains(rules, r => r.Id == "clean.browser.chrome");
        Assert.Contains(rules, r => r.Id == "clean.browser.firefox");
        Assert.All(rules, r => Assert.NotEmpty(r.SkipIfRunning));
        // only disposable caches - never profile data
        Assert.All(rules.SelectMany(r => r.Paths), p =>
            Assert.DoesNotMatch(@"(?i)cookies|history|login data|local storage|indexeddb|service worker|sessions", p.Path));
    }
}
