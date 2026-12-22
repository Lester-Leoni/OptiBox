using System.Text.Json;
using Wc.Core.Clean;
using Wc.Core.Elevation;
using Wc.Core.Safety;
using Xunit;

namespace Wc.Tests;

/// <summary>P1-5: the progress/cancel protocol between the UI and the elevated agent -
/// progress.json is published atomically, cancel.flag stops a batch at safe boundaries and
/// never leaves a half-applied entry behind.</summary>
[Collection("StaticAgentState")] // AgentHost statics are process-wide: never run beside other agent tests
public sealed class ProgressTests : IDisposable
{
    private readonly string _dir;
    private readonly string _auditDir;

    public ProgressTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "wc-progress-" + Guid.NewGuid().ToString("N"));
        _auditDir = Path.Combine(_dir, "audit");
        Directory.CreateDirectory(_auditDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void ProgressFile_RoundTrips_AndTheCancelFlagFlips()
    {
        var dir = Path.Combine(_dir, "session");
        Assert.Null(ProgressFile.Read(dir)); // nothing written yet
        Assert.False(ProgressFile.CancelRequested(dir));

        ProgressFile.Write(dir, new ProgressState(4, 1, "CleanExecute", "удаление файлов", 50, 200, false, DateTime.UtcNow));
        var state = ProgressFile.Read(dir);
        Assert.NotNull(state);
        Assert.Equal(4, state!.Total);
        Assert.Equal(1, state.Done);
        Assert.Equal("удаление файлов", state.Phase);
        Assert.Equal((1 + 50.0 / 200) * 100 / 4, state.Percent, 0); // 31 %
        Assert.InRange(state.Percent, 30, 32);

        Assert.True(ProgressFile.RequestCancel(dir));
        Assert.True(ProgressFile.CancelRequested(dir));
        ProgressFile.ClearCancel(dir);
        Assert.False(ProgressFile.CancelRequested(dir));

        // half a document must never be observable: the write is a replace-move
        ProgressFile.Write(dir, new ProgressState(4, 4, "", "готово", 0, 0, false, DateTime.UtcNow));
        Assert.Equal(100, ProgressFile.Read(dir)!.Percent);
    }

    [Fact]
    public void AgentHost_PublishesProgress_AndCancelFlagStopsTheRestOfTheBatch()
    {
        var sessionDir = Path.Combine(_dir, "agent");
        Directory.CreateDirectory(sessionDir);
        var fake = new FakeRestorePoint();
        fake.Seed((7, 3));
        AgentHost.RestorePointProviderFactory = () => fake;
        var oldRoot = AgentHost.DataRootOverride;
        var oldMac = AgentHost.JournalMacFactory;
        var oldBinding = AgentHost.CallerBindingRequired;
        var jobs = new[] { (Cap: "RestorePoints", Payload: "{}"), (Cap: "RestorePoints", Payload: "{}"),
            (Cap: "RestorePoints", Payload: "{}") };
        var started = 0;
        AgentHost.JobStartedObserver = _ =>
        {
            // the test is the user's ОТМЕНА button: pressed while the SECOND job runs
            started++;
            if (started == 2) ProgressFile.RequestCancel(sessionDir);
        };
        try
        {
            AgentHost.CallerBindingRequired = static () => false;
            var json = JsonSerializer.Serialize(jobs.Select(j => new { Cap = j.Cap, Payload = j.Payload }).ToArray());
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            File.WriteAllBytes(Path.Combine(sessionDir, "jobs.json"), bytes);
            var code = AgentHost.Run(["--session", sessionDir, BrokerIntegrity.JobsHashArg,
                BrokerIntegrity.HashHex(bytes), Wc.Core.Platform.UserContext.CurrentProcessSid(),
                "--parent-pid", "999", "--parent-secret", BrokerIntegrity.NewParentSecret()]);

            Assert.Equal(1, code); // some job did not run - the agent says so in the results

            var progress = ProgressFile.Read(sessionDir);
            Assert.NotNull(progress);
            Assert.Equal(3, progress!.Total);
            Assert.Equal(2, progress.Done);   // two jobs finished, the third never started
            Assert.True(progress.Cancelled);

            var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(sessionDir, "results.json")));
            Assert.True(doc.RootElement.GetProperty("Cancelled").GetBoolean());
            var results = doc.RootElement.GetProperty("Results");
            Assert.Equal(3, results.GetArrayLength());
            Assert.True(results[0].GetProperty("Ok").GetBoolean());
            Assert.True(results[1].GetProperty("Ok").GetBoolean());
            Assert.False(results[2].GetProperty("Ok").GetBoolean());
            Assert.Contains("отменено", results[2].GetProperty("Error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AgentHost.JobStartedObserver = null;
            AgentHost.RestorePointProviderFactory = static () => new RestorePointService();
            AgentHost.DataRootOverride = oldRoot;
            AgentHost.JournalMacFactory = oldMac;
            AgentHost.CallerBindingRequired = oldBinding;
            AgentHost.ResetEngineForTests();
        }
    }

    [Fact]
    public void CleanEngine_CancelBeforeTheFirstFile_LeavesEveryFileInPlace()
    {
        var file = Path.Combine(_dir, "old.txt");
        File.WriteAllText(file, "0123456789");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-5));
        var rule = new CleanRule
        {
            Id = "clean.test.cancel", Category = "cleaning", Title = "cancel",
            Paths = [new CleanPath { Path = _dir, MinAgeDays = 1 }],
        };
        var engine = new CleanEngine(new SafeDeleter(_auditDir));
        var scan = engine.Analyze([rule]);
        var ids = scan.Items.Select(i => i.Id).ToList();

        var receipt = engine.Clean(scan, [rule], ids, DeleteMode.Permanent, cancelled: () => true);

        Assert.True(File.Exists(file));
        Assert.All(receipt.Items, i => Assert.Equal(CleanOutcome.SkippedCancelled, i.Outcome));
        Assert.Equal(0, receipt.FreedBytes);
    }

    [Fact]
    public void RecycleBatch_CancelStopsBeforeTheFirstChunk()
    {
        var files = new List<CleanItem>();
        for (var i = 0; i < 3; i++)
        {
            var path = Path.Combine(_dir, $"chunk-{i}.tmp");
            File.WriteAllText(path, "abc");
            files.Add(new CleanItem(CleanEngine.ItemId(path), "clean.test.chunk", "test", path, 3, File.GetLastWriteTimeUtc(path)));
        }
        var calls = 0;
        var deleter = new SafeDeleter(_auditDir, (_, _, _) =>
        {
            calls++;
            return new Dictionary<string, DeleteOutcome>();
        });
        var results = deleter.DeleteBatchRecycled(files, Guid.NewGuid(), cancelled: () => true);
        Assert.Equal(0, calls);

        Assert.Empty(results); // no chunk was attempted
        Assert.All(files, f => Assert.True(File.Exists(f.Path)));
    }
}
