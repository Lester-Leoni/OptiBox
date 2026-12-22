using Wc.Core.Journal;
using Xunit;

namespace Wc.Tests;

public sealed class RevertJournalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wc-journal-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* cleanup */ }
    }

    [Fact]
    public void RecordPending_Complete_RoundTripsEncrypted()
    {
        var journal = new RevertJournal(_dir, indexPath: Path.Combine(_dir, "journal.index"));
        var sessionId = journal.StartSession();

        var id = journal.RecordPending("registry", "HKCU:\\A", @"{""Existed"":false}", "set dword 1");
        journal.Complete(id, @"{""Existed"":true,""Kind"":4,""RawText"":""1""}", "Applied");

        Assert.True(journal.TryLoadSession(sessionId, out var entries));
        var entry = Assert.Single(entries);
        Assert.Equal("Applied", entry.Status);
        Assert.Equal("registry", entry.OpType);
        Assert.False(string.IsNullOrEmpty(entry.BeforeJson));

        // on-disk bytes must NOT contain plaintext (DPAPI)
        var file = Path.Combine(_dir, $"session-{sessionId:N}.wcj");
        var raw = File.ReadAllBytes(file);
        Assert.DoesNotContain("Existed"u8, raw);
    }

    [Fact]
    public void Sessions_AreSeparateFiles()
    {
        var journal = new RevertJournal(_dir, indexPath: Path.Combine(_dir, "journal.index"));
        var s1 = journal.StartSession();
        var s2 = journal.StartSession();
        Assert.NotEqual(s1, s2);
        Assert.Equal(2, journal.ListSessions().Count);
    }

    [Fact]
    public void Prune_KeepsNewest()
    {
        var journal = new RevertJournal(_dir, indexPath: Path.Combine(_dir, "journal.index"));
        for (var i = 0; i < 5; i++)
        {
            journal.StartSession();
            Thread.Sleep(20); // distinct file timestamps
        }
        journal.Prune(keep: 3);
        Assert.Equal(3, journal.ListSessions().Count);
    }

    [Fact]
    public void SetStatus_UpdatesStoredEntry()
    {
        var journal = new RevertJournal(_dir, indexPath: Path.Combine(_dir, "journal.index"));
        var sessionId = journal.StartSession();
        var id = Guid.Parse(journal.RecordPending("service", "svc X", "{}", "test"));

        journal.Complete(id.ToString(), "{}", "Applied");
        journal.SetStatus(sessionId, id, "Conflict");

        Assert.True(journal.TryLoadSession(sessionId, out var entries));
        Assert.Equal("Conflict", Assert.Single(entries).Status);
    }

    [Fact]
    public void RecordPending_WithoutSession_Throws()
    {
        var journal = new RevertJournal(_dir, indexPath: Path.Combine(_dir, "journal.index"));
        Assert.Throws<InvalidOperationException>(() => journal.RecordPending("registry", "x", "{}", "test"));
    }
}
