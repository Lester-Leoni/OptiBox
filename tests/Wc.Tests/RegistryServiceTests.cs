using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Primitives;
using Xunit;

namespace Wc.Tests;

/// <summary>Registry primitive tests run in an HKCU sandbox - no system keys touched.</summary>
public sealed class RegistryServiceTests : IDisposable
{
    private const string SandboxRoot = @"HKCU:\SOFTWARE\OptiBoxTests";

    private readonly ChangeSet _cs = new();
    private readonly RegistryService _svc = new();

    public string Sandbox { get; } = $@"{SandboxRoot}_{Guid.NewGuid():N}";

    public RegistryServiceTests()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        root.CreateSubKey(Sandbox[6..], writable: true).Dispose();
    }

    public void Dispose()
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            root.DeleteSubKeyTree(Sandbox[6..], throwOnMissingSubKey: false);
        }
        catch { /* best effort cleanup */ }
    }

    private string PathFor(string leaf) => $@"{Sandbox}\{leaf}";

    [Fact]
    public void Set_AbsentValue_ChangesAndVerifies()
    {
        var change = _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");

        Assert.Equal(ChangeKind.Change, change.Kind);
        var live = RegistryService.ReadValue(PathFor("a"), "Flag");
        Assert.NotNull(live);
        Assert.True(live.Existed);
        Assert.Equal(1, live.Raw);
    }

    [Fact]
    public void Set_SameValueAgain_Skips()
    {
        _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
        var second = _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");

        Assert.Equal(ChangeKind.Skip, second.Kind);
    }

    [Fact]
    public void Set_ChangedValue_ChangesAgain()
    {
        _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
        var second = _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "0");

        Assert.Equal(ChangeKind.Change, second.Kind);
        Assert.Equal(0, RegistryService.ReadValue(PathFor("a"), "Flag")!.Raw);
    }

    [Fact]
    public void Remove_Value_ChangesThenSkips()
    {
        _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
        var removed = _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "", remove: true);
        var removedAgain = _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "", remove: true);

        Assert.Equal(ChangeKind.Change, removed.Kind);
        Assert.Equal(ChangeKind.Skip, removedAgain.Kind);
        Assert.True(RegistryService.ReadValue(PathFor("a"), "Flag") is null or { Existed: false }, "value absent or key shell gone");
    }

    [Fact]
    public void Remove_MissingKey_IsNotApplicable()
    {
        var change = _svc.Write(_cs, PathFor("missing"), "Flag", RegistryValueKind.DWord, "", remove: true);
        Assert.Equal(ChangeKind.NotApplicable, change.Kind);
    }

    [Fact]
    public void Revert_RestoresExactBeforeState_Absent()
    {
        _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
        var results = _cs.RevertAll();

        Assert.Equal(RevertOutcome.Restored, results.Single().Outcome);
        Assert.True(RegistryService.ReadValue(PathFor("a"), "Flag") is null or { Existed: false }, "value absent or key shell gone");
    }

    [Fact]
    public void Revert_RestoresExactBeforeState_Present()
    {
        // Baseline: the value exists ("0"). Then an apply+revert cycle must
        // restore exactly that present before-state.
        _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "0");

        var cs1 = new ChangeSet();
        _svc.Write(cs1, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
        Assert.Equal(RevertOutcome.Restored, cs1.RevertAll().Single().Outcome);

        var live = RegistryService.ReadValue(PathFor("a"), "Flag")!;
        Assert.True(live.Existed);
        Assert.Equal(0, live.Raw);
    }

    [Fact]
    public void Revert_AfterExternalChange_ReportsConflictAndPreservesNewValue()
    {
        _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
        // foreign writer changes the value after us
        _svc.Write(new ChangeSet(), PathFor("a"), "Flag", RegistryValueKind.DWord, "777");

        var results = _cs.RevertAll();

        Assert.Equal(RevertOutcome.Conflict, results.Single().Outcome);
        Assert.Equal(777, RegistryService.ReadValue(PathFor("a"), "Flag")!.Raw); // newer value preserved
    }

    [Fact]
    public void Revert_AfterExternalRestoration_ReportsAlreadyRestored()
    {
        _svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
        // foreign writer restores exactly our before-state
        _svc.Write(new ChangeSet(), PathFor("a"), "Flag", RegistryValueKind.DWord, "", remove: true);

        var results = _cs.RevertAll();
        Assert.Equal(RevertOutcome.AlreadyRestored, results.Single().Outcome);
    }

    [Fact]
    public void ExpandString_IsComparedRaw_NotExpanded()
    {
        _svc.Write(_cs, PathFor("a"), "Cmd", RegistryValueKind.ExpandString, "%TESTVAR%\\bin");
        var second = _svc.Write(_cs, PathFor("a"), "Cmd", RegistryValueKind.ExpandString, "%TESTVAR%\\bin");

        Assert.Equal(ChangeKind.Skip, second.Kind);
    }

    [Fact]
    public void String_CaseIsSignificant()
    {
        _svc.Write(_cs, PathFor("a"), "S", RegistryValueKind.String, "Value");
        var second = _svc.Write(_cs, PathFor("a"), "S", RegistryValueKind.String, "value");
        Assert.Equal(ChangeKind.Change, second.Kind);
    }

    [Fact]
    public void MultiString_RoundTrips()
    {
        _svc.Write(_cs, PathFor("a"), "M", RegistryValueKind.MultiString, "one\ntwo");
        var live = RegistryService.ReadValue(PathFor("a"), "M")!;
        Assert.True(live.Existed);
        Assert.Equal(new[] { "one", "two" }, live.Raw);
    }

    [Fact]
    public void JournalFirst_BeforeStateIsOnDiskBeforeMutation()
    {
        var journalDir = Path.Combine(Path.GetTempPath(), $"wc-journal-{Guid.NewGuid():N}");
        try
        {
            var journal = new Wc.Core.Journal.RevertJournal(journalDir);
            var sessionId = journal.StartSession();
            var svc = new RegistryService(journal);

            svc.Write(_cs, PathFor("a"), "Flag", RegistryValueKind.DWord, "1");
            // By now a Completed entry with the absent-before state must be on disk.
            Assert.True(journal.TryLoadSession(sessionId, out var entries));
            var entry = Assert.Single(entries);
            Assert.Equal("Applied", entry.Status);
            Assert.Contains("\"Existed\":false", entry.BeforeJson);
            Assert.Contains("\"Existed\":true", entry.AfterJson);
        }
        finally
        {
            try { Directory.Delete(journalDir, recursive: true); } catch { /* cleanup */ }
        }
    }
}
