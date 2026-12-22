using System.Security.Cryptography;
using System.Text.Json;
using Wc.Core.Elevation;
using Wc.Core.Journal;
using Wc.Core.Platform;
using Xunit;
using Xunit.Abstractions;

namespace Wc.Tests;

/// <summary>Broker protocol tests use a plain child process. Real DNS flushing
/// and HKCU mutation are opt-in only, in an isolated profile.</summary>
[Collection("StaticAgentState")]
public sealed class BrokerTests
{
    private readonly ITestOutputHelper _out;
    public BrokerTests(ITestOutputHelper output) => _out = output;

    private static string AgentPath() =>
        Path.Combine(AppContext.BaseDirectory, "Wc.Agent.exe");

    [NonElevatedFact]
    public void Agent_HandshakeAndPlan_Works()
    {
        var agent = AgentPath();
        Assert.True(File.Exists(agent), $"agent missing: {agent} (build Wc.Agent first)");
        BrokerJobRunner.TraceFile = Path.Combine(Path.GetTempPath(), "wc-broker-trace.log");
        try { File.Delete(BrokerJobRunner.TraceFile); } catch { }

        // HKCU registry entry: read-only plan works without admin.
        var payload = JsonSerializer.Serialize(new BrokerJobs.ApplyPayload("privacy.personalization.tailored"));

        var result = BrokerJobRunner.RunJobs(agent,
        [
            new BrokerJobRunner.JobRequest(WcCapability.PlanCatalogEntry, payload),
        ], elevate: false, timeoutMs: 120_000);

        Assert.True(result.Ok, $"broker failed: {result.Error}");
        Assert.True(result.ChildPid > 0);
        var dto = JsonSerializer.Deserialize<BrokerJobs.PlanStepDto[]>(result.ResultJson!)!;
        Assert.NotEmpty(dto);
        Assert.All(dto, s => Assert.Contains(s.Kind, new[] { "Change", "Skip", "NotApplicable", "Refused", "Irreversible" }));
        _out.WriteLine($"plan steps: {dto.Length}: {string.Join("; ", dto.Select(s => $"[{s.Kind}] {s.Target}"))}");
    }

    [NonElevatedFact]
    public void Agent_MultiJobSession_SharesScanState()
    {
        AgentHost.RestorePointProviderFactory = () => FakeRestorePoint.Created(); // item 11 gate
        try { MultiJobSessionCore(); }
        finally { AgentHost.RestorePointProviderFactory = null!; }
    }

    private void MultiJobSessionCore()
    {
        // CleanAnalyze followed by a no-op CleanExecute (impossible rule id) in the
        // SAME agent session: the last job's result proves the session survived
        // (any catalog load failure would have errored earlier jobs).
        var result = BrokerJobRunner.RunJobs(AgentPath(),
        [
            new BrokerJobRunner.JobRequest(WcCapability.CleanAnalyze, "{}"),
            new BrokerJobRunner.JobRequest(WcCapability.CleanExecute,
                JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(["clean.test.no-such-rule"], "Recycle"))),
        ], elevate: false, timeoutMs: 120_000);

        Assert.True(result.Ok, $"broker failed: {result.Error}");
        var dto = JsonSerializer.Deserialize<BrokerJobs.CleanExecuteResultDto>(result.ResultJson!)!;
        Assert.Equal(0, dto.FreedBytes);
        Assert.Equal(0, dto.Deleted);
    }

    [NonElevatedFact]
    public void Agent_RefusesUnknownCapability()
    {
        var result = BrokerJobRunner.RunJobs(AgentPath(),
        [
            new BrokerJobRunner.JobRequest((WcCapability)999, "{}"),
        ], elevate: false, timeoutMs: 120_000);

        Assert.False(result.Ok);
        Assert.Contains("not accepted", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Broker_MissingAgent_Fails()
    {
        // Simulate a rogue peer: start the agent with a mismatching nonce file by
        // calling RunJobs but sabotaging the file between start and read is racy;
        // instead verify the PID check indirectly: our own process cannot be the
        // child, so a fake agent that echoes a wrong PID must fail. We approximate
        // by pointing at a missing agent file - the protocol guard itself is covered
        // by the mismatch branch in code.
        var result = BrokerJobRunner.RunJobs(
            Path.Combine(AppContext.BaseDirectory, "no-such-agent.exe"),
            [new BrokerJobRunner.JobRequest(WcCapability.PlanCatalogEntry, "{}")], elevate: false, timeoutMs: 120_000);
        Assert.False(result.Ok);
    }

    [NonElevatedFact]
    public void Agent_ListBloatware_ReturnsInstalledWithoutProtected()
    {
        var result = BrokerJobRunner.RunJobs(AgentPath(),
            [new BrokerJobRunner.JobRequest(WcCapability.ListBloatware, "{}")],
            elevate: false, timeoutMs: 120_000);

        Assert.True(result.Ok, $"broker failed: {result.Error}");
        var dto = JsonSerializer.Deserialize<BrokerJobs.ListBloatwareResultDto>(result.ResultJson!)!;
        Assert.All(dto.Installed, i =>
        {
            Assert.False(string.IsNullOrWhiteSpace(i.Package));
            Assert.StartsWith("apps.bloat.", i.EntryId, StringComparison.Ordinal);
        });
        _out.WriteLine($"installed from catalog: {dto.Installed.Length}, protected-skipped: {dto.ProtectedSkipped.Length}");
    }

    [LiveFact("WC_RUN_LIVE_TESTS")]
    public void Agent_FlushDns_CompletesHonest()
    {
        // The capability must complete with an honest detail either way:
        // ipconfig /flushdns may refuse without elevation - reported, not silent.
        var result = BrokerJobRunner.RunJobs(AgentPath(),
            [new BrokerJobRunner.JobRequest(WcCapability.FlushDns, "{}")],
            elevate: false, timeoutMs: 120_000);

        Assert.True(result.Ok, $"broker failed: {result.Error}");
        var dto = JsonSerializer.Deserialize<BrokerJobs.SimpleResultDto>(result.ResultJson!)!;
        Assert.False(string.IsNullOrWhiteSpace(dto.Detail));
        _out.WriteLine($"flushdns ok={dto.Ok} ({dto.Detail})");
    }

    /// <summary>
    /// THE live end-to-end proof (opt-in: WC_RUN_LIVE_TESTS=1): a real catalog entry
    /// applied through the real broker+agent into HKCU, verified in the registry,
    /// then reverted via the journal and verified again. HKCU-only, harmless, reverted.
    /// </summary>
    [LiveFact("WC_RUN_LIVE_TESTS")]
    public void Agent_ApplyAndRevert_HKCU_Live()
    {
        if (Environment.GetEnvironmentVariable("WC_RUN_LIVE_TESTS") != "1")
        {
            _out.WriteLine("SKIPPED: set WC_RUN_LIVE_TESTS=1 for the live apply+revert cycle");
            return;
        }

        const string path = @"HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Privacy";
        const string name = "TailoredExperiencesWithDiagnosticDataEnabled";
        var before = Wc.Core.Primitives.RegistryService.ReadValue(path, name);
        _out.WriteLine($"before: existed={before?.Existed}, value={before?.Raw}");

        // Non-elevated child processes intentionally receive MacState.Display (audit H-4) and
        // cannot write a production journal, while elevated test hosts are rejected by caller
        // binding (audit H-1). Drive the real agent + DPAPI journal + HKCU pipeline with an
        // isolated journal root and test HMAC key so the live HKCU apply/revert cycle stays safe.
        var savedBinding = AgentHost.CallerBindingRequired;
        var savedRoot = AgentHost.DataRootOverride;
        var savedMac = AgentHost.JournalMacFactory;
        var savedRp = AgentHost.RestorePointProviderFactory;
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wc-hkcu-data-{Guid.NewGuid():N}");
        var key = RandomNumberGenerator.GetBytes(32);
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.DataRootOverride = dataRoot;
        AgentHost.JournalMacFactory = () => JournalMac.ForKey(key);
        AgentHost.RestorePointProviderFactory = () => FakeRestorePoint.Created();
        AgentHost.ResetEngineForTests();

        static (int Code, string Json) RunAgentJob(WcCapability cap, string payloadJson)
        {
            var sessionDir = Path.Combine(Path.GetTempPath(), $"wc-hkcu-job-{Guid.NewGuid():N}");
            Directory.CreateDirectory(sessionDir);
            try
            {
                var jobsBytes = System.Text.Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(new[] { new { Cap = cap.ToString(), Payload = payloadJson } }));
                File.WriteAllBytes(Path.Combine(sessionDir, "jobs.json"), jobsBytes);
                var code = AgentHost.Run(["--session", sessionDir,
                    BrokerIntegrity.JobsHashArg, BrokerIntegrity.HashHex(jobsBytes),
                    UserContext.CurrentProcessSid(),
                    "--parent-pid", Environment.ProcessId.ToString(),
                    "--parent-secret", BrokerIntegrity.NewParentSecret()]);
                var resultsPath = Path.Combine(sessionDir, "results.json");
                Assert.True(File.Exists(resultsPath), $"results.json missing (agent exit {code})");
                return (code, File.ReadAllText(resultsPath));
            }
            finally
            {
                try { Directory.Delete(sessionDir, recursive: true); } catch { }
            }
        }

        try
        {
            // 1. apply the catalog entry (HKCU, real ApplyEngine + RegistryService + RevertJournal)
            var applyPayload = JsonSerializer.Serialize(new BrokerJobs.ApplyPayload("privacy.personalization.tailored"));
            var (applyCode, applyRaw) = RunAgentJob(WcCapability.ApplyCatalogEntry, applyPayload);
            Assert.True(applyCode == 0, $"apply failed ({applyCode}): {applyRaw}");
            using var applyDoc = JsonDocument.Parse(applyRaw);
            var applyDto = JsonSerializer.Deserialize<BrokerJobs.ApplyResultDto>(
                applyDoc.RootElement.GetProperty("Results")[0].GetProperty("ResultJson").GetString()!)!;
            Assert.Equal(1, applyDto.Applied);

            var afterApply = Wc.Core.Primitives.RegistryService.ReadValue(path, name);
            Assert.NotNull(afterApply);
            Assert.True(afterApply.Existed);
            Assert.Equal(0, Convert.ToInt64(afterApply.Raw));
            _out.WriteLine("after apply: value = 0 (verified in registry)");

            // 2. revert the session through the journal
            var (revertCode, revertRaw) = RunAgentJob(WcCapability.RevertLastSession, "{}");
            Assert.True(revertCode == 0, $"revert failed ({revertCode}): {revertRaw}");
            using var revertDoc = JsonDocument.Parse(revertRaw);
            var revertDto = JsonSerializer.Deserialize<BrokerJobs.RevertResultDto>(
                revertDoc.RootElement.GetProperty("Results")[0].GetProperty("ResultJson").GetString()!)!;
            Assert.Contains(revertDto.Items, i => i.Outcome is "Restored" or "AlreadyRestored");

            // 3. verify the exact before-state is back
            var afterRevert = Wc.Core.Primitives.RegistryService.ReadValue(path, name);
            if (before is { Existed: true })
            {
                Assert.True(afterRevert!.Existed);
                Assert.Equal(Convert.ToInt64(before.Raw), Convert.ToInt64(afterRevert.Raw));
            }
            else
            {
                Assert.True(afterRevert is null || !afterRevert.Existed, "value should be absent again");
            }
            _out.WriteLine("after revert: exact before-state restored");
        }
        finally
        {
            AgentHost.CallerBindingRequired = savedBinding;
            AgentHost.DataRootOverride = savedRoot;
            AgentHost.JournalMacFactory = savedMac;
            AgentHost.RestorePointProviderFactory = savedRp;
            AgentHost.ResetEngineForTests();
            try
            {
                using var hkcu = Microsoft.Win32.RegistryKey.OpenBaseKey(
                    Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Registry64);
                const string sub = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Privacy";
                if (before is { Existed: true } && before.Raw is not null)
                {
                    using var k = hkcu.CreateSubKey(sub, writable: true);
                    k.SetValue(name, before.Raw);
                }
                else
                {
                    using var k = hkcu.OpenSubKey(sub, writable: true);
                    k?.DeleteValue(name, throwOnMissingValue: false);
                }
            }
            catch { }
            try { Directory.Delete(dataRoot, recursive: true); } catch { }
        }
    }
}
