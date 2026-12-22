using System.Security.Cryptography;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Changes;
using Wc.Core.Journal;
using Wc.Core.Platform;
using Wc.Core.Safety;
using Xunit;

namespace Wc.Tests;

// Fixtures that deliberately open the same temporary journal multiple times need one
// process-local signing epoch. Never acquire a machine key or enroll fixture sessions.
internal static class IsolatedJournalSigner
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    internal static JournalMac New() => JournalMac.ForKey(Key);
}

public sealed class JournalRecoveryBoundariesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wc-recovery-fixtures-" + Guid.NewGuid().ToString("N"));
    private string Dir => Path.Combine(_root, "Journal");
    private string Index => Path.Combine(_root, "journal.index");
    private RevertJournal Open() => new(Dir, IsolatedJournalSigner.New(), Index);
    private string SessionFile(Guid id) => Path.Combine(Dir, $"session-{id:N}.wcj");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CatalogEntry Entry() => new() { Id = "synthetic", Title = "synthetic", Payload = [] };
    private static List<ApplyEngine.PlannedStep> WouldChange(CatalogEntry _) =>
        [new("fixture", "fixture", ChangeKind.Change, "non-mutating synthetic plan")];
    private static void Add(RevertJournal journal) =>
        journal.RecordPending("fixture", "test", "{}", "synthetic", "{}");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void KeylessOrDisabledMutationStopsBeforeProtectionAndSession(int mode)
    {
        var restore = FakeRestorePoint.Created();
        var backup = FakeBackup.NothingToBackUp();
        var mac = mode switch { 0 => JournalMac.DegradedKeyless(), 1 => JournalMac.Unsigned(), _ => IsolatedJournalSigner.New() };
        var engine = new ApplyEngine(_root, journalEnabled: mode != 2, restorePoint: restore, backups: backup, journalMac: mac);
        Assert.Throws<SafetyGateException>(() => engine.ExecuteBatchCore([Entry()], WouldChange));
        Assert.Equal(0, restore.CreateCalls);
        Assert.Null(backup.LastKeys);
        Assert.Empty(engine.Journal.ListSessions());
    }

    [Fact]
    public void KeylessJournalCannotCreateAnUnsignedSession()
    {
        var journal = new RevertJournal(Dir, JournalMac.DegradedKeyless(), Index);
        Assert.Throws<InvalidOperationException>(() => journal.StartSession());
        Assert.Empty(Directory.GetFiles(Dir, "*.wcj"));
        Assert.False(File.Exists(Index));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticRollbackDoesNotJumpGapBetweenCandidateAndNewerEmpty(bool corrupt)
    {
        var journal = Open();
        var oldest = journal.StartSession(); Add(journal);
        Thread.Sleep(25);
        var middle = journal.StartSession(); Add(journal);
        Thread.Sleep(25);
        journal.StartSession(); // valid, newest, but changes nothing
        if (corrupt)
        {
            File.WriteAllBytes(SessionFile(middle), [1, 2, 3]);
            File.SetLastWriteTimeUtc(SessionFile(middle), DateTime.UtcNow.AddDays(-4));
        }
        else File.Delete(SessionFile(middle));
        Assert.Throws<InvalidOperationException>(() => journal.SelectLatestForRevert());
        Assert.True(journal.TryLoadSession(oldest, out _)); // explicit known id remains available
    }

    [Fact]
    public void OlderGapDoesNotBlockNewerNonemptySessionAndEmptyIsSkipped()
    {
        var journal = Open();
        var old = journal.StartSession(); Add(journal);
        Thread.Sleep(25);
        var candidate = journal.StartSession(); Add(journal);
        Thread.Sleep(25);
        journal.StartSession();
        File.Delete(SessionFile(old));
        Assert.Equal(candidate, journal.SelectLatestForRevert());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrMalformedIndexRefusesAutomaticRollbackButNotExplicitRead(bool corrupt)
    {
        var journal = Open();
        var candidate = journal.StartSession(); Add(journal);
        if (corrupt) File.WriteAllText(Index, "not a valid trusted index");
        else File.Delete(Index);
        Assert.Throws<InvalidOperationException>(() => journal.SelectLatestForRevert());
        Assert.True(journal.TryLoadSession(candidate, out _));
    }

    private sealed class Step(Func<RevertOutcome> run) : IRevertStep
    {
        public string Description => "synthetic state read-back";
        public RevertOutcome Revert() => run();
    }

    [Fact]
    public void ConflictAndFailedUndoRetryLiveStateAndDoNotRepeatRestoredStep()
    {
        var engine = new ApplyEngine(_root, true, FakeRestorePoint.Created(), FakeBackup.NothingToBackUp(), IsolatedJournalSigner.New());
        var journal = engine.Journal;
        var session = journal.StartSession();
        var id = journal.RecordPending("fixture", "target", "{}", "test", "{}");
        journal.Complete(id, "{}", "Applied");
        var responses = new Queue<RevertOutcome>([RevertOutcome.Conflict, RevertOutcome.Failed, RevertOutcome.Restored]);
        IRevertStep Factory(JournalEntry _) => new Step(() => responses.Dequeue());
        foreach (var (expected, status) in new[] {
                     (RevertOutcome.Conflict, "Conflict"), (RevertOutcome.Failed, "RevertFailed"), (RevertOutcome.Restored, "Reverted") })
        {
            Assert.Equal(expected, Assert.Single(engine.RevertSessionCore(session, Factory)).Outcome);
            Assert.True(journal.TryLoadSession(session, out var entries));
            Assert.Equal(status, Assert.Single(entries).Status);
        }
        Assert.Empty(responses);
        Assert.Empty(engine.RevertSessionCore(session, Factory));
    }

    [Fact]
    public void MissingAfterStateAndIrreversibleHistoryAreNeverImplicitSuccess()
    {
        var engine = new ApplyEngine(_root, true, FakeRestorePoint.Created(), FakeBackup.NothingToBackUp(), IsolatedJournalSigner.New());
        var journal = engine.Journal;
        var session = journal.StartSession();
        journal.RecordPending("fixture", "unknown", "{}", "test");
        var id = journal.RecordPending("appx", "historical-appx", "{}", "test");
        journal.Complete(id, "{}", "Reverted"); // an old writer incorrectly labeled this irreversible step
        int factories = 0;
        IRevertStep Factory(JournalEntry _) { factories++; return new Step(() => RevertOutcome.Restored); }
        for (var i = 0; i < 2; i++)
        {
            var output = engine.RevertSessionCore(session, Factory);
            Assert.Equal(RevertOutcome.IrreversibleByDesign, output.Single(r => r.Target == "historical-appx").Outcome);
            Assert.Equal(RevertOutcome.Failed, output.Single(r => r.Target == "unknown").Outcome);
        }
        Assert.Equal(0, factories);
        Assert.True(journal.TryLoadSession(session, out var entries));
        Assert.Equal("Irreversible", entries.Single(e => e.Target == "historical-appx").Status);
        Assert.Equal("RevertFailed", entries.Single(e => e.Target == "unknown").Status);
    }

    [Fact]
    public void HealthyKeyDoesNotBlessSessionWhoseSignedCiphertextIsUndecryptable()
    {
        var journal = Open(); journal.StartSession();
        var mac = IsolatedJournalSigner.New();
        byte[] bad = [1, 2, 3, 4];
        var path = SessionFile(Guid.NewGuid());
        File.WriteAllBytes(path, JournalMac.BuildEnvelope(mac.Sign(bad)!, bad));
        var key = new JournalKeyInfo(true, true, false);
        var mixed = JournalRepair.Inspect(key, Dir, mac);
        Assert.Equal("sessions-unverified", mixed.State);
        Assert.Equal(2, mixed.Sessions);
        Assert.False(mixed.NeedsRepair);
        File.Delete(path);
        Assert.Equal("ok", JournalRepair.Inspect(key, Dir, mac).State);
    }

    [Theory]
    [InlineData(0, "Exists")]
    [InlineData(2, "Missing")]
    [InlineData(3, "Missing")]
    [InlineData(5, "Unknown")]
    [InlineData(258, "Unknown")]
    public void OnlyExplicitRegistryNotFoundCodesCountAsMissing(int win32, string expected) =>
        Assert.Equal(expected, RegistryBackupService.ClassifyOpenStatus(win32).ToString());

    [Fact]
    public void BackupGateRejectsPartialEmptyAndUnqueryableRegistryExports()
    {
        var service = new RegistryBackupService(Path.Combine(_root, "backup"),
            path => path.EndsWith("Missing") ? RegistryBackupService.KeyPresence.Missing :
                path.EndsWith("Unknown") ? RegistryBackupService.KeyPresence.Unknown : RegistryBackupService.KeyPresence.Exists,
            (key, file) => { File.WriteAllText(file, key.EndsWith("Empty") ? "" : "synthetic fixture"); return true; });
        const string prefix = @"HKLM:\Fixture\";
        var partial = service.Export([prefix + "Present", prefix + "Empty", prefix + "Unknown", prefix + "Missing"], "partial");
        Assert.Equal(2, partial.ExistingKeys); Assert.Equal(1, partial.Exported); Assert.Equal(1, partial.UnknownKeys);
        Assert.False(partial.Complete);
        Assert.Throws<SafetyGateException>(() => ApplyEngine.RequireCompleteBackup(partial));
        var unknown = service.Export([prefix + "Unknown"], "unknown");
        Assert.Throws<SafetyGateException>(() => ApplyEngine.RequireCompleteBackup(unknown));
        var absent = service.Export([prefix + "Missing"], "missing");
        Assert.True(absent.Complete); Assert.Null(absent.Folder); ApplyEngine.RequireCompleteBackup(absent);
        var good = service.Export([prefix + "Present"], "good");
        Assert.True(good.Complete); ApplyEngine.RequireCompleteBackup(good);
    }

    [Fact]
    public void ExitedChildWithOpenOutputPipeHonorsTheSharedProbeDeadline()
    {
        var pipe = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(); deadline.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ProcessProbe.AwaitCompletion(pipe.Task, Task.FromResult(""), Task.CompletedTask, deadline.Token));
        pipe.SetResult("fixture");
        Assert.Equal("fixture", ProcessProbe.AwaitCompletion(pipe.Task, Task.FromResult(""), Task.CompletedTask, CancellationToken.None));
    }
}
