using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Safety;
using Xunit;

namespace Wc.Tests;

/// <summary>P1-4: the restore-point page. Listing goes through the agent, and deletion is
/// limited to points OptiBox created - Windows Update's and the user's own points are
/// refused by the agent, not just hidden by the UI.</summary>
[Collection("StaticAgentState")] // AgentHost statics are process-wide: never run beside other agent tests
public sealed class RestorePointsTests : IDisposable
{
    private readonly Func<bool> _bindingDefault;
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "wc-rp-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedRoot;
    private readonly Func<JournalMac>? _savedMac;

    public RestorePointsTests()
    {
        AgentHost.ResetEngineForTests();
        _bindingDefault = AgentHost.CallerBindingRequired;
        _savedRoot = AgentHost.DataRootOverride;
        _savedMac = AgentHost.JournalMacFactory;
        AgentHost.CallerBindingRequired = () => false;
        Directory.CreateDirectory(_dataRoot);
        var key = Enumerable.Repeat((byte)11, 32).ToArray();
        AgentHost.DataRootOverride = _dataRoot;
        AgentHost.JournalMacFactory = () => JournalMac.ForKey(key);
    }

    public void Dispose()
    {
        AgentHost.CallerBindingRequired = _bindingDefault;
        AgentHost.RestorePointProviderFactory = static () => new RestorePointService();
        AgentHost.DataRootOverride = _savedRoot;
        AgentHost.JournalMacFactory = _savedMac;
        AgentHost.ResetEngineForTests();
        try { Directory.Delete(_dataRoot, recursive: true); } catch { /* cleanup */ }
    }

    private static (int Code, string Dir) RunJobs(params (string Cap, string Payload)[] jobs)
    {
        var json = JsonSerializer.Serialize(jobs.Select(j => new { Cap = j.Cap, Payload = j.Payload }).ToArray());
        var dir = Path.Combine(Path.GetTempPath(), $"wc-rpjob-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(Path.Combine(dir, "jobs.json"), bytes);
        var code = AgentHost.Run(["--session", dir, BrokerIntegrity.JobsHashArg,
            BrokerIntegrity.HashHex(bytes), Wc.Core.Platform.UserContext.CurrentProcessSid(),
            "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret()]);
        return (code, dir);
    }

    private static BrokerJobs.RestorePointsResultDto JobResult(string dir)
    {
        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
        var first = doc.RootElement.GetProperty("Results")[0];
        Assert.True(first.GetProperty("Ok").GetBoolean(), first.GetProperty("Error").GetString());
        return JsonSerializer.Deserialize<BrokerJobs.RestorePointsResultDto>(
            first.GetProperty("ResultJson").GetString()!)!;
    }

    [Fact]
    public void RestorePoints_ListIsOwnershipMarked_AndAllDeletesAreDisabled()
    {
        var fake = new FakeRestorePoint();
        fake.Seed((101, 2));        // created by OptiBox
        fake.SeedForeign((102, 1)); // Windows Update
        AgentHost.RestorePointProviderFactory = () => fake;

        var (c1, d1) = RunJobs(("RestorePoints", "{}"));
        try
        {
            Assert.Equal(0, c1);
            var list = JobResult(d1);
            Assert.True(list.Ok);
            Assert.Equal(2, list.Points.Length);
            Assert.True(list.Points.Single(p => p.SequenceNumber == 101).Own);
            Assert.False(list.Points.Single(p => p.SequenceNumber == 102).Own);
        }
        finally { try { Directory.Delete(d1, true); } catch { } }

        var (c2, d2) = RunJobs(("DeleteRestorePoint",
            JsonSerializer.Serialize(new BrokerJobs.DeleteRestorePointPayload(102))));
        try
        {
            Assert.Equal(0, c2);
            var refused = JobResult(d2);
            Assert.False(refused.Ok);
            Assert.Contains("отключено", refused.Detail, StringComparison.Ordinal);
            Assert.Empty(fake.DeletedShadows);
            Assert.Equal(2, fake.Points.Count);
        }
        finally { try { Directory.Delete(d2, true); } catch { } }

        var (c3, d3) = RunJobs(("DeleteRestorePoint",
            JsonSerializer.Serialize(new BrokerJobs.DeleteRestorePointPayload(999))));
        try
        {
            Assert.Equal(0, c3);
            var missing = JobResult(d3);
            Assert.False(missing.Ok);
            Assert.Contains("отключено", missing.Detail, StringComparison.Ordinal);
            Assert.Empty(fake.DeletedShadows);
        }
        finally { try { Directory.Delete(d3, true); } catch { } }

        var (c4, d4) = RunJobs(("DeleteRestorePoint",
            JsonSerializer.Serialize(new BrokerJobs.DeleteRestorePointPayload(101))));
        try
        {
            Assert.Equal(0, c4);
            var deleted = JobResult(d4);
            Assert.False(deleted.Ok);
            Assert.Contains("отключено", deleted.Detail, StringComparison.Ordinal);
            Assert.Empty(fake.DeletedShadows);
            Assert.Equal(2, fake.Points.Count);
        }
        finally { try { Directory.Delete(d4, true); } catch { } }
    }

    [Fact]
    public void RestorePoints_EmptyList_IsNotAnError()
    {
        AgentHost.RestorePointProviderFactory = () => new FakeRestorePoint();

        var (code, dir) = RunJobs(("RestorePoints", "{}"));
        try
        {
            Assert.Equal(0, code);
            var list = JobResult(dir);
            Assert.True(list.Ok);
            Assert.Empty(list.Points);
            Assert.Contains("нет", list.Detail, StringComparison.Ordinal);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
