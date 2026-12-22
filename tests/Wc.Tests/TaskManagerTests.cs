using Wc.Core.Primitives;
using Xunit;
using Xunit.Abstractions;

namespace Wc.Tests;

/// <summary>Task primitive: read-only COM checks always; mutation behind opt-in flags.</summary>
public sealed class TaskManagerTests
{
    private readonly ITestOutputHelper _output;
    public TaskManagerTests(ITestOutputHelper output) => _output = output;

    private static bool IsAdmin()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    [Fact]
    public void ReadStates_Folder_ReturnsTypedStates()
    {
        var tasks = new TaskManager().ReadStates(@"\Microsoft\Windows\Customer Experience Improvement Program\");
        Assert.NotEmpty(tasks);
        Assert.All(tasks, t => Assert.StartsWith(@"\Microsoft\Windows\Customer Experience Improvement Program\", t.Path, StringComparison.OrdinalIgnoreCase));
        _output.WriteLine($"tasks: {tasks.Count} -> {string.Join(", ", tasks.Select(t => $"{t.Path}={(t.Enabled ? "on" : "off")}"))}");
    }

    [Fact]
    public void ReadStates_MissingFolder_ThrowsNotFoundHResult()
    {
        // The dynamic COM binder maps HRESULT 0x80070002 to FileNotFoundException;
        // the contract is the HResult, not the wrapper type.
        var ex = Assert.ThrowsAny<Exception>(
            () => new TaskManager().ReadStates(@"\Microsoft\Windows\OptiBoxDefinitelyNotHere\"));
        Assert.Equal(unchecked((int)0x80070002), ex.HResult);
    }

    [Fact]
    public void SetState_MissingTask_IsNotApplicable()
    {
        var cs = new Wc.Core.Changes.ChangeSet();
        var change = new TaskManager().SetState(cs, @"\Microsoft\Windows\OptiBoxDefinitelyNotHere\NoSuchTask", enable: false);
        Assert.Equal(Wc.Core.Changes.ChangeKind.NotApplicable, change.Kind);
    }

    [LiveFact("WC_RUN_SYSTEM_TESTS")]
    public void SetState_FolderToggle_GoesThroughFullCycleWithRevert()
    {
        // Opt-in mutation on the DiskDiagnostic folder (single task, harmless, symmetric rollback).
        if (Environment.GetEnvironmentVariable("WC_RUN_SYSTEM_TESTS") != "1")
        {
            _output.WriteLine("SKIPPED: set WC_RUN_SYSTEM_TESTS=1 to run live task mutation");
            return;
        }
        if (!IsAdmin())
        {
            _output.WriteLine("SKIPPED: admin rights required");
            return;
        }

        const string path = @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector";
        var manager = new TaskManager();
        var before = manager.ReadStates(path).Single();
        var cs = new Wc.Core.Changes.ChangeSet();

        try
        {
            var change = manager.SetState(cs, path, enable: !before.Enabled);
            Assert.Equal(Wc.Core.Changes.ChangeKind.Change, change.Kind);

            var reverts = cs.RevertAll();
            Assert.Equal(Wc.Core.Changes.RevertOutcome.Restored, Assert.Single(reverts).Outcome);

            var after = manager.ReadStates(path).Single();
            Assert.Equal(before.Enabled, after.Enabled);
        }
        finally
        {
            TaskManager.SetSingle(path, before.Enabled); // hard guarantee of original state
        }
    }
}
