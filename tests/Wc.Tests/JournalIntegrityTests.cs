using System.Security.Cryptography;
using Wc.Core.Catalog;
using Wc.Core.Journal;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit H-4: the revert journal must resist same-user tampering. A forged
/// "before" state would be replayed by the ELEVATED agent with admin rights, so every
/// session file is HMAC-signed under a machine key and strictly verified on the
/// execution paths (revert, status updates).</summary>
public sealed class JournalIntegrityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wc-jmac-{Guid.NewGuid():N}");
    private readonly byte[] _keyA = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _keyB = RandomNumberGenerator.GetBytes(32);

    public JournalIntegrityTests() => Directory.CreateDirectory(_dir);

    private string PathOf(Guid sessionId) => Path.Combine(_dir, $"session-{sessionId:N}.wcj");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* cleanup */ }
    }

    [Fact]
    public void SignedSession_RoundTripsAcrossInstances()
    {
        var first = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        var sessionId = first.StartSession();
        var id = first.RecordPending("registry", "HKCU:\\X", @"{""Existed"":false}", "intent");

        // a NEW journal instance (as the elevated agent on a later run) must verify and load
        var second = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        Assert.True(second.TryLoadSession(sessionId, out var entries, out var reason));
        Assert.Null(reason);
        var entry = Assert.Single(entries);
        Assert.Equal("Pending", entry.Status);
        Assert.Equal(id, entry.Id.ToString());

        // and the on-disk bytes are a signed envelope, not a bare DPAPI blob
        Assert.True(JournalMac.IsSignedFile(File.ReadAllBytes(PathOf(sessionId))));
    }

    [Fact]
    public void TamperedCiphertext_IsRefusedForExecution_AndHiddenFromList()
    {
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        var sessionId = journal.StartSession();
        journal.RecordPending("registry", "HKCU:\\X", @"{""Existed"":false}", "intent");

        // flip one byte of the DPAPI ciphertext (keep magic + MAC intact)
        var bytes = File.ReadAllBytes(PathOf(sessionId));
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(PathOf(sessionId), bytes);

        Assert.False(new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index")).TryLoadSession(sessionId, out _, out var reason));
        Assert.Contains("signature", reason, StringComparison.OrdinalIgnoreCase);

        // forgery is never shown in listings either
        Assert.Empty(new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index")).ListSessions());
    }

    [Fact]
    public void BlobReplay_FromAnotherSession_IsRefused()
    {
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        var s1 = journal.StartSession();
        journal.RecordPending("registry", "HKCU:\\old", "{}", "old session");
        var s2 = journal.StartSession();

        // copy session 1's signed blob over session 2's file (same length, valid MAC)
        File.WriteAllBytes(PathOf(s2), File.ReadAllBytes(PathOf(s1)));

        Assert.False(journal.TryLoadSession(s2, out _, out var reason));
        Assert.Contains("session id mismatch", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WrongKey_IsRefused()
    {
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        var sessionId = journal.StartSession();

        Assert.False(new RevertJournal(_dir, JournalMac.ForKey(_keyB), IndexPath("t.index")).TryLoadSession(sessionId, out _, out var reason));
        Assert.Contains("signature", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnsignedFile_RefusedInStrictMode_AcceptedWhenLenient()
    {
        // produce a legacy (unsigned) session file
        var legacyDir = Path.Combine(Path.GetTempPath(), $"wc-jlegacy-{Guid.NewGuid():N}");
        try
        {
            var legacy = new RevertJournal(legacyDir, JournalMac.Unsigned());
            var legacyId = legacy.StartSession();
            var legacyBytes = File.ReadAllBytes(Path.Combine(legacyDir, $"session-{legacyId:N}.wcj"));
            Assert.False(JournalMac.IsSignedFile(legacyBytes));

            // lenient mode (no key): display keeps working
            Assert.True(new RevertJournal(legacyDir, JournalMac.Unsigned()).TryLoadSession(legacyId, out _, out _));

            // strict mode without migration: unsigned file must never reach execution
            var strictDir = Path.Combine(_dir, "strict");
            Directory.CreateDirectory(strictDir);
            var strictId = Guid.NewGuid();
            File.WriteAllBytes(Path.Combine(strictDir, $"session-{strictId:N}.wcj"), legacyBytes);
            Assert.False(new RevertJournal(strictDir, JournalMac.ForKey(_keyA), IndexPath("s.index"))
                .TryLoadSession(strictId, out _, out var reason));
            Assert.Contains("unsigned", reason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(legacyDir, recursive: true); } catch { /* cleanup */ }
        }
    }

    [Fact]
    public void UnsignedSessions_AreNeverAutoSigned_EvenAtKeyCreation()
    {
        // Hardening: an unprivileged process could pre-plant an unsigned DPAPI-CurrentUser
        // session before the first elevated run; key creation must NEVER bless it.
        var legacy = new RevertJournal(_dir, JournalMac.Unsigned());
        var legacyId = legacy.StartSession();
        legacy.RecordPending("service", "svc", "{}", "pre-upgrade session");
        Assert.False(JournalMac.IsSignedFile(File.ReadAllBytes(PathOf(legacyId))));

        var strict = new RevertJournal(_dir, JournalMac.ForKey(_keyA, justCreated: true), IndexPath("t.index"));
        Assert.False(strict.TryLoadSession(legacyId, out _, out var reason));
        Assert.Contains("unsigned", reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(JournalMac.IsSignedFile(File.ReadAllBytes(PathOf(legacyId))));
    }

    [Fact]
    public void SetStatus_OnTamperedSession_RefusesInsteadOfRewriting()
    {
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        var sessionId = journal.StartSession();
        var entryId = Guid.Parse(journal.RecordPending("task", "task X", "{}", "intent"));
        journal.Complete(entryId.ToString(), "{}", "Applied");

        var bytes = File.ReadAllBytes(PathOf(sessionId));
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(PathOf(sessionId), bytes);

        Assert.Throws<InvalidOperationException>(() => journal.SetStatus(sessionId, entryId, "Reverted"));
    }

    [Fact]
    public void ListSessionsDetailed_ReportsUnreadableFile_NewerThanReadable()
    {
        // audit M-10: a corrupted newest session must be visible to the revert logic,
        // never silently skipped - otherwise "revert last" quietly targets an older one
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        var older = journal.StartSession();
        journal.RecordPending("registry", "HKCU:\\old", "{}", "older");
        Thread.Sleep(30);
        var newer = journal.StartSession();
        journal.RecordPending("registry", "HKCU:\\new", "{}", "newer");

        // tamper the NEWEST session file (flip a ciphertext byte -> signature mismatch)
        var bytes = File.ReadAllBytes(PathOf(newer));
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(PathOf(newer), bytes);

        var listing = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index")).ListSessionsDetailed();
        var readable = Assert.Single(listing.Sessions);
        Assert.Equal(older, readable.SessionId);
        Assert.Equal(1, listing.UnreadableFiles);
        Assert.NotNull(listing.NewestUnreadableUtc);
        Assert.True(listing.NewestUnreadableUtc > readable.StartedUtc,
            "the unreadable file must be newer than the newest readable session");
    }

    [Fact]
    public void UnsignedSession_PrePlantedBeforeFirstRun_IsRefusedAndNeverSigned()
    {
        var forged = new RevertJournal(_dir, JournalMac.Unsigned());
        var forgedId = forged.StartSession();
        forged.RecordPending("registry", "HKLM:\\forged", @"{""Existed"":false}", "forged before-state");

        var created = new RevertJournal(_dir, JournalMac.ForKey(_keyA, justCreated: true), IndexPath("t.index"));
        Assert.False(created.TryLoadSession(forgedId, out _, out var reason));
        Assert.Contains("unsigned", reason, StringComparison.Ordinal);
        Assert.False(JournalMac.IsSignedFile(File.ReadAllBytes(PathOf(forgedId))),
            "a pre-planted unsigned file must never get a signature");

        Assert.False(new RevertJournal(_dir, JournalMac.ForKey(_keyA, justCreated: false), IndexPath("t.index"))
            .TryLoadSession(forgedId, out _, out reason));
        Assert.False(JournalMac.IsSignedFile(File.ReadAllBytes(PathOf(forgedId))));
    }

    // ---------------- Н-2а/Н-2б: machine key lifecycle ----------------

    private string KeyPath(string name) => Path.Combine(_dir, name);

    private static void WriteKeyFile(string path, int length, Action<System.Security.AccessControl.FileSecurity>? customize = null)
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);
        System.IO.File.WriteAllBytes(path, bytes);
        if (customize is not null)
        {
            var fs = new System.Security.AccessControl.FileSecurity();
            fs.SetAccessRuleProtection(true, false);
            customize(fs);
            new FileInfo(path).SetAccessControl(fs);
        }
    }

    [Fact]
    public void KeyFile_ForeignDacl_IsRejectedAsTampered()
    {
        // Н-2а: a key readable by non-admin principals is compromised - never accepted,
        // never healed-and-kept (healing would hide that the bytes may have been read)
        var path = KeyPath("foreign.key");
        var everyone = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.WorldSid, null);
        WriteKeyFile(path, 32, fs => fs.AddAccessRule(
            new System.Security.AccessControl.FileSystemAccessRule(everyone,
                System.Security.AccessControl.FileSystemRights.Read,
                System.Security.AccessControl.AccessControlType.Allow)));

        var (key, tampered, exists) = JournalMac.ReadAndHardenKey(path, strictOwner: false);
        Assert.True(exists);
        Assert.Null(key);
        Assert.True(tampered);
    }

    [Fact]
    public void KeyFile_AdminOnlyDacl_IsAccepted_AndReasserted()
    {
        var path = KeyPath("good.key");
        var written = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var system = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var admins = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        File.WriteAllBytes(path, written);
        var fs2 = new System.Security.AccessControl.FileSecurity();
        fs2.SetAccessRuleProtection(true, false);
        fs2.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(system,
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        fs2.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(admins,
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(fs2);

        // the DACL now denies the non-elevated test process - the reader seam simulates
        // the elevated read that production performs
        var (key, tampered, exists) = JournalMac.ReadAndHardenKey(path, strictOwner: false,
            reader: _ => written);
        Assert.True(exists);
        Assert.False(tampered);
        Assert.NotNull(key);
        Assert.Equal(32, key.Length);

        // the DACL was re-asserted: protected, admin-only
        var sec = new FileInfo(path).GetAccessControl();
        Assert.True(sec.AreAccessRulesProtected);
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in
                 sec.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
        {
            Assert.True(
                rule.IdentityReference == system || rule.IdentityReference == admins,
                $"unexpected ACE: {rule.IdentityReference}");
        }
    }

    [Fact]
    public void KeyFile_ShortOrJunkKey_IsTampered()
    {
        var path = KeyPath("short.key");
        WriteKeyFile(path, 8);
        var (key, tampered, exists) = JournalMac.ReadAndHardenKey(path, strictOwner: false,
            reader: _ => System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
        Assert.True(exists);
        Assert.Null(key);
        Assert.True(tampered);
    }

    [NonElevatedFact]
    public void Machine_NonElevated_IsDisplay()
    {
        var mac = JournalMac.Machine();
        Assert.Equal(JournalMac.MacState.Display, mac.State);
        Assert.False(mac.CanSign);
        Assert.False(mac.Strict);
        Assert.Equal("", mac.DegradationNote);
    }

    [Fact]
    public void Keyless_Strict_RefusesUnsigned_AndCannotVerifySigned()
    {
        // Н-2б: a missing/uncreatable key must NOT silently degrade to unsigned acceptance
        var ready = new RevertJournal(_dir, JournalMac.ForKey(_keyA), IndexPath("t.index"));
        var signedId = ready.StartSession();
        ready.RecordPending("registry", "HKCU:\\x", "{}", "signed session");

        Directory.CreateDirectory(Path.Combine(_dir, "keyless"));
        var keyless = new RevertJournal(Path.Combine(_dir, "keyless"), JournalMac.DegradedKeyless(), IndexPath("k.index"));
        var legacyId = Guid.NewGuid();
        var unsignedBlob = File.ReadAllBytes(PathOf(signedId))[(4 + JournalMac.MacLength)..];
        File.WriteAllBytes(Path.Combine(_dir, "keyless", $"session-{legacyId:N}.wcj"), unsignedBlob);

        // a properly SIGNED file (from another machine's key era) cannot be verified either
        var foreignSignedId = Guid.NewGuid();
        File.WriteAllBytes(Path.Combine(_dir, "keyless", $"session-{foreignSignedId:N}.wcj"),
            File.ReadAllBytes(PathOf(signedId)));

        Assert.False(keyless.TryLoadSession(legacyId, out _, out var reason));
        Assert.Contains("unsigned", reason, StringComparison.Ordinal);
        Assert.False(keyless.TryLoadSession(foreignSignedId, out _, out reason));
        Assert.Contains("key unavailable", reason, StringComparison.Ordinal);
        Assert.Contains("ослаблена", keyless.Mac.DegradationNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Degradation_IsVisibleInBatchReport()
    {
        var degraded = new Wc.Core.Apply.ApplyEngine(Path.Combine(_dir, "degraded"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp(),
            journalMac: JournalMac.DegradedKeyless());
        var batch = degraded.ExecuteBatch([EmptyEntry()]);
        Assert.Contains("журнала", batch.JournalNote, StringComparison.Ordinal);

        var healthy = new Wc.Core.Apply.ApplyEngine(Path.Combine(_dir, "healthy"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp(),
            journalMac: JournalMac.ForKey(_keyA));
        var healthyBatch = healthy.ExecuteBatch([EmptyEntry()]);
        Assert.Null(healthyBatch.JournalNote);
    }

    private static CatalogEntry EmptyEntry() => new()
    {
        Id = "privacy.test.note",
        Category = "privacy",
        Title = "note",
        Risk = "low",
        Verification = new CatalogVerification { Evidence = "t", VerifiedAt = "2026-11-22", References = [] },
        Payload = [],
    };

    // ---------------- Н-3: session index / deleted-file detection ----------------

    private string IndexPath(string name) => Path.Combine(_dir, name);

    [Fact]
    public void DeletedNewestSessionFile_IsDetectedByIndex()
    {
        // audit Н-3: M-10 checked unreadable FILES; a DELETED newest session file left
        // no trace and 'revert last' silently targeted an older session. The admin-only
        // index (ProgramData, next to the key) records every started session with its
        // creation time - file mtimes can no longer be rewound to hide the deletion.
        var indexPath = IndexPath("journal.index");
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), indexPath);
        var older = journal.StartSession();
        journal.RecordPending("registry", "HKCU:\\old", "{}", "older");
        Thread.Sleep(30);
        var newer = journal.StartSession();
        journal.RecordPending("registry", "HKCU:\\new", "{}", "newer");

        // attacker deletes the NEWEST session file
        File.Delete(PathOf(newer));

        var missing = journal.MissingSessionFiles();
        var gap = Assert.Single(missing);
        Assert.Equal(newer, gap.SessionId);
        Assert.True(journal.HasNewestGap(out var gapUtc));
        Assert.Equal(gap.StartedUtc, gapUtc);
        Assert.True(gapUtc > journal.ListSessions()[0].StartedUtc);
    }

    [Fact]
    public void Prune_RemovesOnlyItsOwnIndexEntries()
    {
        var indexPath = IndexPath("prune.index");
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), indexPath);
        var a = journal.StartSession();
        Thread.Sleep(20);
        var b = journal.StartSession();
        Thread.Sleep(20);
        var c = journal.StartSession();

        journal.Prune(keep: 2); // prunes the oldest (a)

        Assert.False(File.Exists(PathOf(a)));
        Assert.True(File.Exists(PathOf(b)));
        Assert.True(File.Exists(PathOf(c)));
        Assert.Empty(journal.MissingSessionFiles()); // no false gap after a normal prune
        Assert.False(journal.HasNewestGap(out _));
        var index = File.ReadAllText(indexPath);
        Assert.DoesNotContain(a.ToString("N"), index, StringComparison.Ordinal);
        Assert.Contains(b.ToString("N"), index, StringComparison.Ordinal);
        Assert.Contains(c.ToString("N"), index, StringComparison.Ordinal);
    }

    [Fact]
    public void NoIndexIsWritten_WithoutSigningCapability()
    {
        var indexPath = IndexPath("unsigned.index");
        var journal = new RevertJournal(_dir, JournalMac.Unsigned(), indexPath);
        journal.StartSession();
        Assert.False(File.Exists(indexPath));
        Assert.Empty(journal.MissingSessionFiles());
    }

    // ---------------- round-3 items 1/3: key overwrite ban + index trust ----------------

    [Fact]
    public void ReadAndHardenKey_ExistingButUnreadable_NeverOverwritten()
    {
        // item 1: an IOException on an EXISTING key file must not lead to a silent
        // re-creation (which would invalidate every previously signed session)
        var path = KeyPath("ioerror.key");
        var written = RandomNumberGenerator.GetBytes(32);
        var fs = new System.Security.AccessControl.FileSecurity();
        fs.SetAccessRuleProtection(true, false);
        fs.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        File.WriteAllBytes(path, written);
        new FileInfo(path).SetAccessControl(fs); // admin-only DACL: DaclAcceptable passes,
        // but the non-elevated reader would hit access denied - the seam simulates the I/O error

        var (key, tampered, exists) = JournalMac.ReadAndHardenKey(path, strictOwner: false,
            reader: _ => throw new IOException("simulated transient I/O"));

        Assert.Null(key);
        Assert.False(tampered);       // a transient I/O error is not tampering
        Assert.True(exists);          // but the key EXISTS - callers must not overwrite
        // the admin-only DACL is still in place - proof the key was not overwritten
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(path));
    }

    [Fact]
    public void MachineDecision_ExistingUnreadableKey_IsKeyless_WithNoOverwriteNote()
    {
        var mac = JournalMac.ResolveState(key: null, tampered: false, exists: true);
        Assert.Equal(JournalMac.MacState.Keyless, mac.State);
        Assert.False(mac.KeyJustCreated);
        Assert.Contains("перезапись ЗАПРЕЩЕНА", mac.DegradationNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Index_WithForeignDacl_IsNotTrusted()
    {
        // item 3: a tampered index silently disables gap detection (fail-safe), the
        // session files themselves stay strict
        var indexPath = IndexPath("tampered.index");
        var journal = new RevertJournal(_dir, JournalMac.ForKeyProduction(_keyA), indexPath);
        var sid = journal.StartSession();
        // note: right now the index is admin-only-hardened, so a non-elevated test cannot
        // read it (production agents read it elevated) - that is exactly the design.

        // make the index readable by Everyone -> foreign -> not trusted
        var everyone = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.WorldSid, null);
        var fs = new System.Security.AccessControl.FileSecurity();
        fs.SetAccessRuleProtection(true, false);
        fs.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(everyone,
            System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(indexPath).SetAccessControl(fs);

        Assert.False(JournalMac.DaclAcceptable(new FileInfo(indexPath).GetAccessControl()),
            "precondition: the DACL is foreign");
        Assert.Empty(new RevertJournal(_dir, JournalMac.ForKeyProduction(_keyA), indexPath).MissingSessionFiles());
        Assert.False(new RevertJournal(_dir, JournalMac.ForKeyProduction(_keyA), indexPath).HasNewestGap(out _));
        Assert.Equal(sid, new RevertJournal(_dir, JournalMac.ForKeyProduction(_keyA), indexPath).ListSessions()[0].SessionId);
    }

    [Fact]
    public void AppendIndex_Production_HardensIndexAcl()
    {
        // item 3: in production every index write re-asserts the admin-only DACL
        var indexPath = IndexPath("hardened.index");
        var journal = new RevertJournal(_dir, JournalMac.ForKeyProduction(_keyA), indexPath);
        journal.StartSession();
        var sec = new FileInfo(indexPath).GetAccessControl();
        Assert.True(sec.AreAccessRulesProtected, "index DACL must be protected after write");
        var admins = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in
                 sec.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
        {
            Assert.True(rule.IdentityReference == admins || rule.IdentityReference == system,
                $"unexpected ACE: {rule.IdentityReference}");
        }
    }

    [Fact]
    public void AppendIndex_TestProvider_DoesNotHarden()
    {
        // non-production providers keep plain files so the logic stays verifiable
        var indexPath = IndexPath("plain.index");
        var journal = new RevertJournal(_dir, JournalMac.ForKey(_keyA), indexPath);
        journal.StartSession();
        var sec = new FileInfo(indexPath).GetAccessControl();
        Assert.False(sec.AreAccessRulesProtected);
    }

    [Fact]
    public void TamperedJournal_BlocksApply_BeforeMutations()
    {
        // round-3 item 2: Tampered key = every recorded before-state unverifiable
        var engine = new Wc.Core.Apply.ApplyEngine(Path.Combine(_dir, "tampered-apply"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp(),
            journalMac: JournalMac.Tampered());
        var ex = Assert.Throws<Wc.Core.Safety.SafetyGateException>(
            () => engine.ExecuteBatch([EmptyEntry()]));
        Assert.Contains("скомпрометирован", ex.Message, StringComparison.Ordinal);
        Assert.Contains("НЕ применены", ex.Message, StringComparison.Ordinal);
        // nothing was written: no journal session file
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "tampered-apply", "Journal")));
    }

    [Fact]
    public void KeylessJournal_StillApplies_WithVisibleWarning()
    {
        var engine = new Wc.Core.Apply.ApplyEngine(Path.Combine(_dir, "keyless-apply"),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp(),
            journalMac: JournalMac.DegradedKeyless());
        var batch = engine.ExecuteBatch([EmptyEntry()]);
        Assert.NotNull(batch.JournalNote);
        Assert.Contains("ослаблена", batch.JournalNote, StringComparison.Ordinal);
    }

    // ---------------- tail-2: production provider via MachineCore (VERIFY §3 п.2) ----------------

    [Fact]
    public void MachineCore_Elevated_MissingKey_CreatesProductionProvider()
    {
        // the REAL Machine decision on temp paths: Ready + IsProduction, key hardened
        var keyPath = KeyPath("mc.key");
        var indexPath = IndexPath("mc.index");
        var mac = JournalMac.MachineCore(elevated: true, keyPath, indexPath, harden: false);
        Assert.Equal(JournalMac.MacState.Ready, mac.State);
        Assert.True(mac.IsProduction, "every elevated branch must be production (VERIFY §3 п.2)");
        Assert.True(mac.KeyJustCreated);
        Assert.True(File.Exists(keyPath));

        // per-write index hardening works on THIS provider: a session write re-asserts
        // the admin-only DACL on the index (production IsProduction → HardenAcl runs)
        var journal = new RevertJournal(_dir, mac, indexPath);
        journal.StartSession();
        var sec = new FileInfo(indexPath).GetAccessControl();
        Assert.True(sec.AreAccessRulesProtected, "per-write HardenAcl must protect the index");
        var system = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var admins = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in
                 sec.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
        {
            Assert.True(rule.IdentityReference == admins || rule.IdentityReference == system,
                $"unexpected ACE: {rule.IdentityReference}");
        }

        // read-side DACL verification is active: a foreign index is not trusted
        var everyone = new System.Security.Principal.SecurityIdentifier(
            System.Security.Principal.WellKnownSidType.WorldSid, null);
        var fs = new System.Security.AccessControl.FileSecurity();
        fs.SetAccessRuleProtection(true, false);
        fs.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(everyone,
            System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(indexPath).SetAccessControl(fs);
        Assert.Empty(journal.MissingSessionFiles());
    }

    [Fact]
    public void MachineCore_Elevated_ExistingUnreadableKey_IsKeylessProduction_NoOverwrite()
    {
        var keyPath = KeyPath("unreadable.key");
        var written = RandomNumberGenerator.GetBytes(32);
        var fs = new System.Security.AccessControl.FileSecurity();
        fs.SetAccessRuleProtection(true, false);
        fs.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        File.WriteAllBytes(keyPath, written);
        new FileInfo(keyPath).SetAccessControl(fs);

        var mac = JournalMac.MachineCore(elevated: true, keyPath, IndexPath("mc2.index"),
            reader: _ => throw new IOException("simulated"));
        Assert.Equal(JournalMac.MacState.Keyless, mac.State);
        Assert.True(mac.IsProduction);
        Assert.Contains("перезапись ЗАПРЕЩЕНА", mac.DegradationNote, StringComparison.Ordinal);
        Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllText(keyPath)); // untouched
    }

    [NonElevatedFact]
    public void Machine_NonElevated_IsDisplay_NotProduction()
    {
        var mac = JournalMac.Machine();
        Assert.Equal(JournalMac.MacState.Display, mac.State);
        Assert.False(mac.IsProduction);
    }

    [Fact]
    public void Envelope_MagicNeverCollidesWithDpapiBlobs()
    {
        // a real DPAPI ciphertext must never be mistaken for a signed envelope
        var blob = System.Security.Cryptography.ProtectedData.Protect(
            "probe"u8.ToArray(), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        Assert.False(JournalMac.IsSignedFile(blob));
    }
}
