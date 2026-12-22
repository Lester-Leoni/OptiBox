using System.Text;
using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Xunit;

namespace Wc.Tests;

/// <summary>P1-6: the way out of a broken journal integrity state. The repair never deletes
/// and never forges a signature - it quarantines what cannot be trusted and starts a new
/// epoch with a fresh key.</summary>
[Collection("StaticAgentState")] // AgentHost statics are process-wide: never run beside other agent tests
public sealed class JournalRepairTests : IDisposable
{
    private readonly string _root;
    private readonly string _journalDir;
    private readonly string _keyPath;
    private readonly string _indexPath;

    public JournalRepairTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "wc-repair-" + Guid.NewGuid().ToString("N"));
        _journalDir = Path.Combine(_root, "Journal");
        Directory.CreateDirectory(_journalDir);
        _keyPath = Path.Combine(_root, "procdata", "journal.key");
        _indexPath = Path.Combine(_root, "procdata", "journal.index");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>A session signed by SOME machine key: its signature cannot be checked once
    /// that key is gone - exactly the case the repair is for.</summary>
    private void Session(string id) =>
        File.WriteAllBytes(Path.Combine(_journalDir, $"session-{id}.wcj"),
            JournalMac.BuildEnvelope(new byte[JournalMac.MacLength], "[]"u8.ToArray()));

    /// <summary>Pre-H-4 session: unsigned, migrated once by the provider itself.</summary>
    private void LegacySession(string id) =>
        File.WriteAllText(Path.Combine(_journalDir, $"session-{id}.wcj"), "[]", new UTF8Encoding(false));

    [Fact]
    public void Probe_AKeyAnyUserCanRead_IsNeverUsable()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
        File.WriteAllBytes(_keyPath, new byte[32]);

        var probe = JournalKeyInfo.Probe(_keyPath);

        Assert.True(probe.Exists);
        Assert.False(probe.Usable); // planted / user-readable key is not a trusted key
        Assert.True(probe.Tampered);
    }

    [Fact]
    public void Inspect_EmptyJournalAndNoKey_NeedsNoRepair()
    {
        var integrity = JournalRepair.Inspect(_keyPath, _journalDir);

        Assert.Equal("empty", integrity.State);
        Assert.False(integrity.NeedsRepair);
        Assert.Equal(0, integrity.Sessions);
    }

    [Fact]
    public void Repair_QuarantinesUntrustedMachineDirectoryAsAWhole()
    {
        var store = Path.GetDirectoryName(_keyPath)!;
        Directory.CreateDirectory(store);
        File.WriteAllBytes(_keyPath, [1, 2, 3]);
        File.WriteAllText(_indexPath, "index fixture");
        Session("a");

        var outcome = JournalRepair.RepairCore(_keyPath, _journalDir, _indexPath, DateTime.UtcNow, machineStore: true);

        Assert.True(outcome.Repaired);
        Assert.False(Directory.Exists(store));
        var quarantine = Assert.Single(Directory.GetDirectories(_root, "procdata.quarantine-*"));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(quarantine, "journal.key")));
        Assert.Equal("index fixture", File.ReadAllText(Path.Combine(quarantine, "journal.index")));
        Assert.True(File.Exists(Path.Combine(outcome.QuarantineFolder!, "session-a.wcj")));
        Assert.Contains(quarantine, File.ReadAllText(Path.Combine(outcome.QuarantineFolder!, JournalRepair.ReadmeName)));
    }

    [Fact]
    public void Inspect_KeyMetadataAlone_DoesNotVerifySessions_AndTamperedKeyNeedsRepair()
    {
        Session("a");

        var healthy = JournalRepair.Inspect(new JournalKeyInfo(true, true, false), _journalDir);
        Assert.Equal("sessions-unverified", healthy.State); // a key descriptor cannot prove a session decrypts
        Assert.False(healthy.NeedsRepair);
        Assert.Equal(1, healthy.Sessions);

        var tampered = JournalRepair.Inspect(new JournalKeyInfo(true, false, true), _journalDir);
        Assert.Equal("key-tampered", tampered.State);
        Assert.True(tampered.NeedsRepair);
        Assert.Contains("карантин", tampered.Detail);

        var unreadable = JournalRepair.Inspect(new JournalKeyInfo(true, false, false), _journalDir);
        Assert.Equal("key-unreadable", unreadable.State);
        Assert.True(unreadable.NeedsRepair);
    }

    [Fact]
    public void Inspect_SessionsWithoutKey_NeedsRepair()
    {
        Session("a");
        Session("b");

        var integrity = JournalRepair.Inspect(_keyPath, _journalDir);

        Assert.Equal("sessions-without-key", integrity.State);
        Assert.True(integrity.NeedsRepair);
        Assert.Equal(2, integrity.Sessions);
    }

    [Fact]
    public void Inspect_LegacyUnsignedSessions_NeedsRepair_AndQuarantinesThem()
    {
        // Hardening: unsigned files without a key cannot be trusted (a local process
        // could plant them before the first elevated run), so repair quarantines them.
        LegacySession("a");

        var integrity = JournalRepair.Inspect(_keyPath, _journalDir);

        Assert.Equal("legacy-unsigned", integrity.State);
        Assert.True(integrity.NeedsRepair);

        var outcome = JournalRepair.Repair(_keyPath, _journalDir, _indexPath, DateTime.UtcNow);
        Assert.True(outcome.Repaired);
        Assert.False(File.Exists(Path.Combine(_journalDir, "session-a.wcj")));
    }

    [Fact]
    public void Repair_WithoutKey_MovesSessionsAndKeepsEverythingElse()
    {
        Session("a");
        Session("b");
        File.WriteAllText(Path.Combine(_journalDir, "notes.txt"), "не сессия");

        var outcome = JournalRepair.Repair(_keyPath, _journalDir, _indexPath, DateTime.UtcNow);

        Assert.True(outcome.Repaired);
        Assert.NotNull(outcome.QuarantineFolder);
        Assert.Equal(2, outcome.MovedSessions);
        Assert.Empty(Directory.GetFiles(_journalDir, "session-*.wcj"));
        Assert.True(File.Exists(Path.Combine(_journalDir, "notes.txt"))); // unrelated file untouched
        var folder = outcome.QuarantineFolder!;
        Assert.Equal(2, Directory.GetFiles(folder, "session-*.wcj").Length);
        var readme = File.ReadAllText(Path.Combine(folder, JournalRepair.ReadmeName), Encoding.UTF8);
        Assert.Contains("карантин", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("откат", readme, StringComparison.OrdinalIgnoreCase);
        Assert.False(JournalRepair.Inspect(_keyPath, _journalDir).NeedsRepair);
    }

    [Fact]
    public void Repair_TamperedKey_QuarantinesKeyIndexAndSessions()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
        File.WriteAllBytes(_keyPath, new byte[32]);
        File.WriteAllText(_indexPath, "{\"Id\":\"x\"}");
        Session("a");

        var outcome = JournalRepair.Repair(_keyPath, _journalDir, _indexPath, DateTime.UtcNow);

        Assert.True(outcome.Repaired);
        Assert.False(File.Exists(_keyPath));   // the untrusted key is gone from its place
        Assert.False(File.Exists(_indexPath));
        var folder = outcome.QuarantineFolder!;
        Assert.True(File.Exists(Path.Combine(folder, "journal.key.untrusted")));
        Assert.True(File.Exists(Path.Combine(folder, "journal.index.untrusted")));
        Assert.Single(Directory.GetFiles(folder, "session-*.wcj"));
        Assert.Equal("empty", JournalRepair.Inspect(_keyPath, _journalDir).State);
        Assert.Single(JournalRepair.Inspect(_keyPath, _journalDir).QuarantineFolders);
    }

    [Fact]
    public void Repair_IsANoOp_WhenThereIsNothingToQuarantine()
    {
        var outcome = JournalRepair.Repair(_keyPath, _journalDir, _indexPath, DateTime.UtcNow);

        Assert.False(outcome.Repaired);
        Assert.Null(outcome.QuarantineFolder);
        Assert.Contains("починка не требуется", outcome.Detail);
        Assert.Empty(Directory.GetDirectories(_journalDir, JournalRepair.QuarantinePrefix + "*"));
    }

    [Fact]
    public void Repair_TwiceInARow_CreatesTwoDistinctQuarantineFolders()
    {
        Session("a");
        var first = JournalRepair.Repair(_keyPath, _journalDir, _indexPath, new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        Session("b");
        var second = JournalRepair.Repair(_keyPath, _journalDir, _indexPath, new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));

        Assert.True(first.Repaired);
        Assert.True(second.Repaired);
        Assert.NotEqual(first.QuarantineFolder, second.QuarantineFolder);
    }

    [Fact]
    public void AgentHost_JournalIntegrity_ReportsTampered_AndRepairStartsAFreshEpoch()
    {
        Session("a");
        Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
        File.WriteAllBytes(_keyPath, new byte[32]); // planted, user-readable

        var oldRoot = AgentHost.DataRootOverride;
        var oldKey = AgentHost.JournalKeyPathOverride;
        var oldIndex = AgentHost.JournalIndexPathOverride;
        var oldFactory = AgentHost.JournalMacFactory;
        try
        {
            AgentHost.DataRootOverride = _root;
            AgentHost.JournalKeyPathOverride = _keyPath;
            AgentHost.JournalIndexPathOverride = _indexPath;
            AgentHost.JournalMacFactory = static () => JournalMac.ForKey(new byte[32], justCreated: true);
            AgentHost.ResetEngineForTests();

            var status = RunJobs("JournalIntegrity");
            var statusDto = JsonSerializer.Deserialize<BrokerJobs.JournalIntegrityDto>(status)!;
            Assert.Equal("key-tampered", statusDto.State);
            Assert.True(statusDto.NeedsRepair);

            var repair = RunJobs("RepairJournal");
            var repairDto = JsonSerializer.Deserialize<BrokerJobs.RepairJournalResultDto>(repair)!;
            Assert.True(repairDto.Repaired);
            Assert.Equal(1, repairDto.MovedSessions);
            Assert.Equal("key-tampered", repairDto.Before.State);
            Assert.Equal("empty", repairDto.After.State);   // the key file is gone, the next run creates a fresh one
            Assert.Equal("Ready", repairDto.KeyState);      // and the injected provider is trusted
            Assert.NotNull(repairDto.QuarantineFolder);
            Assert.False(File.Exists(_keyPath));
            Assert.Empty(Directory.GetFiles(_journalDir, "session-*.wcj"));

            var again = JsonSerializer.Deserialize<BrokerJobs.JournalIntegrityDto>(RunJobs("JournalIntegrity"))!;
            Assert.False(again.NeedsRepair);
        }
        finally
        {
            AgentHost.DataRootOverride = oldRoot;
            AgentHost.JournalKeyPathOverride = oldKey;
            AgentHost.JournalIndexPathOverride = oldIndex;
            AgentHost.JournalMacFactory = oldFactory;
            AgentHost.CallerBindingRequired = static () => Wc.Core.Platform.NativeProcess.IsElevated();
            AgentHost.ResetEngineForTests();
        }
    }

    /// <summary>Runs one in-process agent session with the given capabilities.</summary>
    private static string RunJobs(params string[] caps)
    {
        var sessionDir = Path.Combine(Path.GetTempPath(), "wc-repair-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sessionDir);
        var json = JsonSerializer.Serialize(caps.Select(c => new { Cap = c, Payload = "{}" }).ToArray());
        var bytes = Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(Path.Combine(sessionDir, "jobs.json"), bytes);
        var sec = BrokerIntegrity.NewParentSecret();
        var oldBinding = AgentHost.CallerBindingRequired;
        AgentHost.CallerBindingRequired = static () => false;
        try
        {
            var code = AgentHost.Run(["--session", sessionDir, BrokerIntegrity.JobsHashArg,
                BrokerIntegrity.HashHex(bytes), Wc.Core.Platform.UserContext.CurrentProcessSid(),
                "--parent-pid", "4242", "--parent-secret", sec]);
            Assert.Equal(0, code);
        }
        finally
        {
            AgentHost.CallerBindingRequired = oldBinding;
        }
        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(sessionDir, "results.json")));
        var first = doc.RootElement.GetProperty("Results")[0];
        var ok = first.GetProperty("Ok").GetBoolean();
        var error = first.GetProperty("Error").GetString();
        var payload = first.GetProperty("ResultJson").GetString();
        try { Directory.Delete(sessionDir, recursive: true); } catch { }
        Assert.True(ok, error);
        return payload!;
    }
}
