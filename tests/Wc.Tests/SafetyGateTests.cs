using Microsoft.Win32;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Safety;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit H-3: the restore point and the .reg backup are GATES. A batch whose
/// gates refuse must stop before any mutation: nothing applied, no journal session left.
/// The fresh-point exception: when Windows refuses a new point but a recent one exists,
/// the run proceeds with an honest note.</summary>
[Collection("StaticAgentState")]
public sealed class SafetyGateTests : IDisposable
{
    private const string SandboxRoot = @"HKCU:\SOFTWARE\OptiBoxTests";

    private readonly string _root;
    private readonly string _sandbox;
    private readonly string _subKey;

    public SafetyGateTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"wc-gate-{Guid.NewGuid():N}");
        _sandbox = $@"{SandboxRoot}_{Guid.NewGuid():N}";
        _subKey = $@"{_sandbox}\Sub";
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
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private CatalogEntry RegistryEntry() => new()
    {
        Id = "privacy.test.gate",
        Category = "privacy",
        Title = "gate test entry",
        Risk = "low",
        Verification = new CatalogVerification { Evidence = "test", VerifiedAt = "2026-11-22", References = [] },
        Payload = [new CatalogOp { Op = "registry", Path = _subKey, Name = "Flag", Type = "dword", Value = "1" }],
    };

    private ApplyEngine Engine(FakeRestorePoint rp, FakeBackup backup) =>
        new(_root, journalEnabled: true, restorePoint: rp, backups: backup, journalMac: IsolatedJournalSigner.New());

    private string JournalDir => Wc.Core.WcPaths.JournalDir(_root);

    private bool SandboxFlagExists()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var sub = root.OpenSubKey(_subKey[6..]);
        return sub?.GetValue("Flag") is not null;
    }

    [Fact]
    public void RefusedRestorePoint_NoFreshPoint_AbortsBeforeMutation()
    {
        var engine = Engine(FakeRestorePoint.Refused(newest: null), FakeBackup.NothingToBackUp());

        var ex = Assert.Throws<SafetyGateException>(() => engine.ExecuteBatch([RegistryEntry()]));
        Assert.Contains("НЕ применены", ex.Message, StringComparison.Ordinal);
        Assert.False(SandboxFlagExists());
        Assert.Empty(Directory.GetFiles(JournalDir, "session-*.wcj")); // no empty sessions left behind
    }

    [Fact]
    public void RefusedRestorePoint_FreshPointExists_ProceedsWithHonestNote()
    {
        var engine = Engine(FakeRestorePoint.Refused(DateTime.UtcNow.AddHours(-2)), FakeBackup.NothingToBackUp());

        var batch = engine.ExecuteBatch([RegistryEntry()]);
        Assert.Contains("свежая точка", batch.RestorePointNote, StringComparison.Ordinal);
        Assert.True(SandboxFlagExists());
    }

    [Fact]
    public void RefusedRestorePoint_StalePointOnly_Aborts()
    {
        // 2 days old: outside the 24 h protection window - refuse
        var engine = Engine(FakeRestorePoint.Refused(DateTime.UtcNow.AddDays(-2)), FakeBackup.NothingToBackUp());
        Assert.Throws<SafetyGateException>(() => engine.ExecuteBatch([RegistryEntry()]));
        Assert.False(SandboxFlagExists());
    }

    [Fact]
    public void RestorePointError_AbortsBeforeMutation()
    {
        var engine = Engine(FakeRestorePoint.Error(), FakeBackup.NothingToBackUp());

        Assert.Throws<SafetyGateException>(() => engine.ExecuteBatch([RegistryEntry()]));
        Assert.False(SandboxFlagExists());
        Assert.Empty(Directory.GetFiles(JournalDir, "session-*.wcj"));
    }

    [Fact]
    public void FailedBackup_WithExistingKeys_AbortsBeforeMutation()
    {
        // the key exists (so a backup IS required) but reg.exe export "fails".
        // The live value differs from the target: an already-matching value is a no-op
        // batch that never reaches the gates at all (audit S4).
        using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
        using (var sub = root.CreateSubKey(_subKey[6..], writable: true))
            sub.SetValue("Flag", 0, RegistryValueKind.DWord);

        var engine = Engine(FakeRestorePoint.Created(), FakeBackup.Failed());
        var ex = Assert.Throws<SafetyGateException>(() => engine.ExecuteBatch([RegistryEntry()]));
        Assert.Contains("бэкап", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(JournalDir, "session-*.wcj"));
    }

    [Fact]
    public void NothingToBackUp_Proceeds()
    {
        // the batch only CREATES the key: an empty backup result is not a failure
        var engine = Engine(FakeRestorePoint.Created(), FakeBackup.NothingToBackUp());
        var batch = engine.ExecuteBatch([RegistryEntry()]);
        Assert.Equal(1, batch.Entries[0].Applied);
        Assert.Null(batch.BackupFolder);
        Assert.True(SandboxFlagExists());
    }

    [Fact]
    public void RestorePointIsCreated_BeforeAnyMutation()
    {
        var rp = FakeRestorePoint.Created();
        var engine = Engine(rp, FakeBackup.NothingToBackUp());
        engine.ExecuteBatch([RegistryEntry()]);
        Assert.Equal(1, rp.CreateCalls);
    }
}
