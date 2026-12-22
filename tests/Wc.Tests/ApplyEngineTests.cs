using Microsoft.Win32;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Changes;
using Xunit;

namespace Wc.Tests;

/// <summary>ApplyEngine plan/execute/revert tests on HKCU sandbox paths only.</summary>
public sealed class ApplyEngineTests : IDisposable
{
    private const string SandboxRoot = @"HKCU:\SOFTWARE\OptiBoxTests";

    private readonly string _root;
    private readonly ApplyEngine _engine;
    private readonly string _sandbox;

    public ApplyEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"wc-engine-{Guid.NewGuid():N}");
        _engine = new ApplyEngine(_root, journalEnabled: true, journalMac: IsolatedJournalSigner.New(),
            restorePoint: FakeRestorePoint.Created(), backups: FakeBackup.NothingToBackUp());
        _sandbox = $@"{SandboxRoot}_{Guid.NewGuid():N}";
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        hklm.CreateSubKey(_sandbox[6..], writable: true).Dispose();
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

    private static CatalogEntry RegistryEntry(string path, string value = "1") => new()
    {
        Id = "privacy.test.entry",
        Category = "privacy",
        Title = "test entry",
        Risk = "low",
        DefaultSelected = false,
        RequiresAdmin = false,
        Verification = new CatalogVerification { Evidence = "test", VerifiedAt = "2026-11-21", References = [] },
        Payload =
        [
            new CatalogOp { Op = "registry", Path = $@"{path}\Sub", Name = "Flag", Type = "dword", Value = value },
        ],
    };

    [Fact]
    public void Plan_OnAbsentValue_PredictsChange()
    {
        var plan = _engine.Plan(RegistryEntry(_sandbox));
        var step = Assert.Single(plan);
        Assert.Equal(ChangeKind.Change, step.Kind);
    }

    [Fact]
    public void Plan_Reasons_AreInTheSourceLanguageByDefault()
    {
        // audit 29.11 §3: plan reasons used to be English literals and made the Russian
        // preview/log a mixed-language wall of text. Russian is the source language.
        var plan = _engine.Plan(RegistryEntry(_sandbox));
        var step = Assert.Single(plan);
        Assert.Equal("значение будет создано", step.Reason);
    }

    [Fact]
    public void Plan_Reasons_TranslateWithTheUiLanguage()
    {
        // the same reason through the English table: the agent renders it with --lang en.
        var previous = Wc.Core.Localization.Loc.Language;
        try
        {
            Wc.Core.Localization.Loc.SetLanguage(Wc.Core.Localization.UiLanguage.English);
            var plan = _engine.Plan(RegistryEntry(_sandbox));
            Assert.Equal("the value will be created", Assert.Single(plan).Reason);
        }
        finally
        {
            Wc.Core.Localization.Loc.SetLanguage(previous);
        }
    }

    [Fact]
    public void Plan_AfterApply_PredictsSkip()
    {
        _engine.Execute(RegistryEntry(_sandbox));
        var plan = _engine.Plan(RegistryEntry(_sandbox));
        Assert.Equal(ChangeKind.Skip, Assert.Single(plan).Kind);
    }

    [Fact]
    public void Execute_ThenRevertFromJournal_RestoresBeforeState()
    {
        var report = _engine.Execute(RegistryEntry(_sandbox));

        Assert.Equal(1, report.Applied);
        var live = RegistryServiceRead($@"{_sandbox}\Sub", "Flag");
        Assert.Equal(1, live);

        var reverts = _engine.RevertSession(report.SessionId);
        var item = Assert.Single(reverts);
        Assert.Equal(RevertOutcome.Restored, item.Outcome);
        Assert.True(Wc.Core.Primitives.RegistryService.ReadValue($@"{_sandbox}\Sub", "Flag") is null or { Existed: false }, "value absent or key shell gone");
    }

    [Fact]
    public void Execute_Twice_SecondRunIsAllSkips()
    {
        _engine.Execute(RegistryEntry(_sandbox));
        var second = _engine.Execute(RegistryEntry(_sandbox));
        Assert.Equal(0, second.Applied);
        Assert.Equal(1, second.Skipped);
    }

    [Fact]
    public void Execute_AlreadyInTargetState_SkipsGatesJournalAndRotation()
    {
        // audit S4: an apply where everything already matches the target must not create a
        // restore point (rotation would then delete the user's older points), a .reg backup
        // or an empty journal session that "revert last" would land on.
        _engine.Execute(RegistryEntry(_sandbox)); // first apply is real
        var rp = FakeRestorePoint.Created();
        var engine = new ApplyEngine(_root, journalEnabled: true, journalMac: IsolatedJournalSigner.New(), restorePoint: rp,
            backups: FakeBackup.Failed()); // would STOP the batch if it were consulted
        var second = engine.Execute(RegistryEntry(_sandbox));

        Assert.Equal(Guid.Empty, second.SessionId);
        Assert.Contains("не требуется", second.RestorePointNote, StringComparison.Ordinal);
        Assert.Equal(0, second.Applied);
        Assert.Equal(1, second.Skipped);
        Assert.Equal(0, rp.CreateCalls);
        Assert.Empty(second.ChangeSet.Changes);
        Assert.Single(_engine.Journal.ListSessions()); // exactly the first, real session
    }

    [Fact]
    public void Execute_AllRefused_SkipsGatesJournalAndRotation()
    {
        // audit 29.11 §6: a batch whose every op is REFUSED at plan time (protected
        // service, whitelisted appx) can mutate nothing, so - like the all-skip case
        // (S4) - it must not create a restore point, a backup or a journal session.
        var rp = FakeRestorePoint.Created();
        var engine = new ApplyEngine(_root, journalEnabled: true, journalMac: IsolatedJournalSigner.New(), restorePoint: rp,
            backups: FakeBackup.Failed()); // would STOP the batch if it were consulted
        var entry = new CatalogEntry
        {
            Id = "privacy.test.refused",
            Category = "privacy",
            Title = "t",
            Risk = "low",
            Verification = new CatalogVerification { Evidence = "t", VerifiedAt = "2026-11-22", References = [] },
            Payload = [new CatalogOp { Op = "service", Name = "WinDefend", Startup = "Disabled" }],
        };

        var report = engine.Execute(entry);

        Assert.Equal(Guid.Empty, report.SessionId);
        Assert.Equal(0, rp.CreateCalls);
        Assert.Equal(1, report.Refused);
        Assert.Equal(0, report.Applied);
    }

    private static CatalogEntry AppxEntry(string package) => new()
    {
        Id = "apps.test.entry",
        Category = "apps",
        Title = "test appx",
        Risk = "low",
        DefaultSelected = false,
        RequiresAdmin = true,
        Verification = new CatalogVerification { Evidence = "test", VerifiedAt = "2026-11-21", References = [] },
        Payload = [new CatalogOp { Op = "appx", Package = package }],
    };

    [Fact]
    public void Plan_AppxEntry_IsPlannedNotUnknownOp()
    {
        // audit S10: "appx" was missing from PlanOp, so every apps entry failed the preview
        // and the no-op pre-flight with "Unknown op type: appx".
        var step = Assert.Single(_engine.Plan(AppxEntry("Microsoft.WindowsStore")));
        Assert.Equal("appx", step.OpType);
        Assert.Equal(ChangeKind.Refused, step.Kind); // protected package: refused up front
        Assert.Contains("белом списке", step.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Unknown op type", step.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_NotesHonestRestorePointStatus()
    {
        // H-3: the restore point is mandatory; a verified creation is reported as such.
        var report = _engine.Execute(RegistryEntry(_sandbox));
        Assert.Contains("точка создана", report.RestorePointNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_TargetedBackup_CapturesAffectedKey()
    {
        // The key must exist BEFORE the apply: targeted backups export existing keys only.
        // Its value differs from the target, otherwise the apply is a no-op (audit S4).
        using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
        using (var sub = root.CreateSubKey($@"{_sandbox[6..]}\Sub", writable: true))
            sub.SetValue("Flag", 0, RegistryValueKind.DWord);

        var engine = new ApplyEngine(_root, journalEnabled: true, journalMac: IsolatedJournalSigner.New(), restorePoint: FakeRestorePoint.Created());
        var report = engine.Execute(RegistryEntry(_sandbox));
        Assert.NotNull(report.BackupFolder);
        Assert.True(Directory.GetFiles(report.BackupFolder!, "*.reg").Length >= 1);
    }

    private static int RegistryServiceRead(string path, string name) =>
        (int)Wc.Core.Primitives.RegistryService.ReadValue(path, name)!.Raw!;

    private static bool RegistryServiceReadExists(string path, string name) =>
        Wc.Core.Primitives.RegistryService.ReadValue(path, name)!.Existed;
}
