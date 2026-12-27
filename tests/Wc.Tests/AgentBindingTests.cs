using System.Text.Json;
using Wc.Core.Elevation;
using Xunit;

namespace Wc.Tests;

/// <summary>Audit H-1/M-1: the elevated agent must refuse callers that are not the
/// OptiBox UI. These tests drive AgentHost.Run in-process with the caller-binding
/// gate forced on/off (the real gate is on for elevated runs, off for dev/test runs).</summary>
[Collection("StaticAgentState")]
public sealed class AgentBindingTests : IDisposable
{
    private readonly string _traceDir = Path.Combine(Path.GetTempPath(), $"wc-bind-{Guid.NewGuid():N}");
    private readonly Func<bool> _bindingDefault;

    public AgentBindingTests()
    {
        Directory.CreateDirectory(_traceDir);
        AgentHost.TraceFilePath = Path.Combine(_traceDir, "trace.log");
        AgentHost.ResetEngineForTests();
        _bindingDefault = AgentHost.CallerBindingRequired;
    }

    public void Dispose()
    {
        AgentHost.TraceFilePath = null;
        AgentHost.CallerBindingRequired = _bindingDefault;
        AgentHost.ResetEngineForTests();
        try { Directory.Delete(_traceDir, recursive: true); } catch { /* cleanup */ }
    }

    /// <summary>A read-only job: fast, side-effect free, valid capability.</summary>
    private static string PlanJobJson() => JsonSerializer.Serialize(
        new[] { new { Cap = "PlanCatalogEntry",
            Payload = JsonSerializer.Serialize(new BrokerJobs.ApplyPayload("privacy.personalization.tailored")) } });

    private static (int Code, string SessionDir) RunWithJobs(string jobsJson, params string[] extraArgs)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wc-bind-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var bytes = System.Text.Encoding.UTF8.GetBytes(jobsJson);
        File.WriteAllBytes(Path.Combine(dir, "jobs.json"), bytes);
        var code = AgentHost.Run(["--session", dir, BrokerIntegrity.JobsHashArg, BrokerIntegrity.HashHex(bytes),
            Wc.Core.Platform.UserContext.CurrentProcessSid(), .. extraArgs]);
        return (code, dir);
    }

    [Fact]
    public void Run_WithoutParentTicket_ReturnsArgumentError()
    {
        var (code, dir) = RunWithJobs(PlanJobJson()); // no --parent-pid/--parent-secret
        try { Assert.Equal(2, code); }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void Run_BindingRequired_WrongParentPid_ReturnsCallerRejected()
    {
        AgentHost.CallerBindingRequired = () => true;
        var (code, dir) = RunWithJobs(PlanJobJson(), "--parent-pid", "99999999",
            "--parent-secret", BrokerIntegrity.NewParentSecret());
        try
        {
            Assert.Equal(5, code);
            // nothing was executed: no results file at all
            Assert.False(File.Exists(Path.Combine(dir, "results.json")));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void Run_BindingNotRequired_ExecutesAndEchoesSecret()
    {
        AgentHost.CallerBindingRequired = () => false; // dev/test run: no elevation, no binding
        var (code, dir) = RunWithJobs(PlanJobJson(), "--parent-pid", "12345",
            "--parent-secret", BrokerIntegrity.NewParentSecret());
        try
        {
            Assert.Equal(0, code);
            var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
            Assert.NotEqual(0, file.RootElement.GetProperty("Results").GetArrayLength());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void Run_ResultsEchoTheParentSecret_EvenOnJobFailure()
    {
        AgentHost.CallerBindingRequired = () => false;
        var secret = BrokerIntegrity.NewParentSecret();
        var failingJob = JsonSerializer.Serialize(
            new[] { new { Cap = "PlanCatalogEntry", Payload = "{\"EntryId\":\"privacy.no-such-entry\"}" } });
        var (code, dir) = RunWithJobs(failingJob, "--parent-pid", "12345", "--parent-secret", secret);
        try
        {
            Assert.Equal(1, code); // the job failed - but the session still echoes the ticket
            var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
            Assert.Equal(secret, file.RootElement.GetProperty("ParentSecret").GetString());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void Run_TamperedJobsJson_RefusesWholeBatch_NothingExecuted()
    {
        // the audit's missing end-to-end tamper test: the hash on the command line is
        // fixed at UAC time; swapping jobs.json after that must kill the whole batch
        // BEFORE any capability runs.
        AgentHost.CallerBindingRequired = () => false;
        var dir = Path.Combine(Path.GetTempPath(), $"wc-bind-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var original = System.Text.Encoding.UTF8.GetBytes(PlanJobJson());
            var tampered = System.Text.Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new[] { new { Cap = "FlushDns", Payload = "{}" } }));
            File.WriteAllBytes(Path.Combine(dir, "jobs.json"), tampered); // swapped on disk

            // the ticket still carries the hash of the ORIGINAL bytes
            var code = AgentHost.Run(["--session", dir, BrokerIntegrity.JobsHashArg,
                BrokerIntegrity.HashHex(original), Wc.Core.Platform.UserContext.CurrentProcessSid(),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret()]);

            Assert.Equal(4, code); // integrity check failed
            Assert.False(File.Exists(Path.Combine(dir, "results.json"))); // nothing was executed
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MaintenanceGate_RefusedRestorePoint_StopsBatchBeforeDeletion()
    {
        // audit A2: the maintenance package previously logged the restore-point refusal
        // AFTER the permanent deletion had already run. Now the RP job is a gate - the
        // refusal stops the whole batch and no later job executes.
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.RestorePointProviderFactory = () => FakeRestorePoint.Refused(); // no fresh point
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), $"wc-bind-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
                {
                    new { Cap = "CreateRestorePoint", Payload = "{}" },
                    new { Cap = "CleanAnalyze", Payload = "{}" },
                    new { Cap = "CleanExecute", Payload = JsonSerializer.Serialize(
                        new BrokerJobs.CleanExecutePayload(["clean.system.user-temp"], "Permanent")) },
                    new { Cap = "FlushDns", Payload = "{}" },
                }));
                File.WriteAllBytes(Path.Combine(dir, "jobs.json"), bytes);
                var code = AgentHost.Run(["--session", dir, BrokerIntegrity.JobsHashArg,
                    BrokerIntegrity.HashHex(bytes), Wc.Core.Platform.UserContext.CurrentProcessSid(),
                    "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret()]);

                Assert.Equal(1, code);
                var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
                var results = file.RootElement.GetProperty("Results");
                Assert.Equal(1, results.GetArrayLength()); // jobs after the gate never ran
                Assert.False(results[0].GetProperty("Ok").GetBoolean());
                Assert.Contains("НЕ выполнены", results[0].GetProperty("Error").GetString(), StringComparison.Ordinal);
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { } }
        }
        finally
        {
            AgentHost.RestorePointProviderFactory = null!;
        }
    }

    [Fact]
    public void MaintenanceGate_FreshPointExists_LetsTheBatchRun()
    {
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.RestorePointProviderFactory = () => FakeRestorePoint.Refused(DateTime.UtcNow.AddHours(-2));
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), $"wc-bind-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                // Deterministic read-only follow-up job (not live ipconfig /flushdns, whose
                // exit code depends on privileges and must honestly fail the batch if non-zero).
                var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
                {
                    new { Cap = "CreateRestorePoint", Payload = "{}" },
                    new { Cap = "CleanAnalyze", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(["clean.test.no-such-rule"])) },
                }));
                File.WriteAllBytes(Path.Combine(dir, "jobs.json"), bytes);
                var code = AgentHost.Run(["--session", dir, BrokerIntegrity.JobsHashArg,
                    BrokerIntegrity.HashHex(bytes), Wc.Core.Platform.UserContext.CurrentProcessSid(),
                    "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret()]);

                Assert.Equal(0, code);
                var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
                Assert.Equal(2, file.RootElement.GetProperty("Results").GetArrayLength());
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { } }
        }
        finally
        {
            AgentHost.RestorePointProviderFactory = null!;
        }
    }

    [Theory]
    [InlineData(false, 0, "Цель удаления не подтверждена")]
    [InlineData(true, 1, "наличие свежей точки восстановления не подтверждено")]
    public void DebloatGate_ValidatesSelectionBeforeRequestingRestorePoint(
        bool boundSelection, int expectedProviderCalls, string expectedError)
    {
        AgentHost.CallerBindingRequired = () => false;
        var previousRoot = AgentHost.DataRootOverride;
        AgentHost.DataRootOverride = _traceDir;
        int providerCalls = 0;
        AgentHost.RestorePointProviderFactory = () =>
        {
            providerCalls++;
            return FakeRestorePoint.Error();
        };
        try
        {
            const string package = "Microsoft.Never.Existed";
            var payload = new BrokerJobs.RemoveBloatwarePayload([], [package],
                ExpectedFullNames: boundSelection ? [package + "_1.0.0.0_x64__abcde12345678"] : null,
                ExpectedSid: boundSelection ? Wc.Core.Platform.UserContext.CurrentProcessSid() : null);
            var jobs = JsonSerializer.Serialize(new[]
            {
                new { Cap = "RemoveBloatware", Payload = JsonSerializer.Serialize(payload) },
            });
            var (code, session) = RunWithJobs(jobs,
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            try
            {
                Assert.Equal(1, code);
                using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(session, "results.json")));
                var result = file.RootElement.GetProperty("Results")[0];
                Assert.False(result.GetProperty("Ok").GetBoolean());
                Assert.Contains(expectedError, result.GetProperty("Error").GetString(), StringComparison.Ordinal);
                Assert.Equal(expectedProviderCalls, providerCalls);
            }
            finally { Directory.Delete(session, recursive: true); }
        }
        finally
        {
            AgentHost.RestorePointProviderFactory = null!;
            AgentHost.DataRootOverride = previousRoot;
        }
    }

    [Fact]
    public void CleanExecute_BindsToTheSeenScanSession()
    {
        // audit A4: the UI must execute exactly the plan it has seen. The preview scan
        // persists (keyed by session id) in the program data folder; execution with that
        // id succeeds even in a later agent process, an unknown id is refused honestly.
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.RestorePointProviderFactory = () => FakeRestorePoint.Created(); // item 11 gate
        // S1: the plan is signed with the journal key; a test run injects a fixed key
        var savedMac = AgentHost.JournalMacFactory;
        AgentHost.JournalMacFactory = () => Wc.Core.Journal.JournalMac.ForKey(TestKey());
        var scansDir = Path.Combine(Path.GetTempPath(), $"wc-scans-{Guid.NewGuid():N}");
        AgentHost.CleanScansDirOverride = scansDir;
        try
        {
            var ruleIds = new[] { "clean.test.no-such-rule" }; // read-only: matches nothing

            // 1. preview run returns the scan session id
            var (code1, dir1) = RunWithJobs(JsonSerializer.Serialize(new[]
            {
                new { Cap = "CleanAnalyze", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds)) },
            }), "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(0, code1);
            var file1 = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir1, "results.json")));
            var resultJson = JsonDocument.Parse(
                file1.RootElement.GetProperty("Results")[0].GetProperty("ResultJson").GetString()!);
            var scanId = resultJson.RootElement.GetProperty("SessionId").GetGuid();
            Assert.True(resultJson.RootElement.TryGetProperty("RejectedPaths", out _),
                "A5: RejectedPaths must travel in the DTO (possibly empty)");
            Assert.NotEqual(Guid.Empty, scanId);
            Assert.True(File.Exists(Path.Combine(scansDir, $"{scanId:N}.scan.json")));

            // 2. execution bound to THAT scan: succeeds and consumes the plan
            var jobs2 = JsonSerializer.Serialize(new[]
            {
                new { Cap = "CleanAnalyze", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds)) },
                new { Cap = "CleanExecute", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(
                    ruleIds, "Permanent", scanId)) },
            });
            var (code2, dir2) = RunWithJobs(jobs2, "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(0, code2);
            Assert.False(File.Exists(Path.Combine(scansDir, $"{scanId:N}.scan.json")),
                "the plan is one-shot: consumed after execution");

            // 3. execution bound to an UNKNOWN scan: honest refusal
            var jobs3 = JsonSerializer.Serialize(new[]
            {
                new { Cap = "CleanAnalyze", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds)) },
                new { Cap = "CleanExecute", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(
                    ruleIds, "Permanent", Guid.NewGuid())) },
            });
            var (code3, dir3) = RunWithJobs(jobs3, "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(1, code3);
            var file3 = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir3, "results.json")));
            Assert.Contains("план очистки не найден", file3.RootElement.GetProperty("Results")[1]
                .GetProperty("Error").GetString(), StringComparison.Ordinal);

            try { Directory.Delete(dir1, true); } catch { }
            try { Directory.Delete(dir2, true); } catch { }
            try { Directory.Delete(dir3, true); } catch { }
        }
        finally
        {
            AgentHost.CleanScansDirOverride = null;
            AgentHost.RestorePointProviderFactory = null!;
            AgentHost.JournalMacFactory = savedMac;
            try { Directory.Delete(scansDir, true); } catch { }
        }
    }

    private static byte[] TestKey() => Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    /// <summary>Raw results for a failing agent run: the assert message must say WHY.</summary>
    private static string ResultsError(string dir)
    {
        var path = Path.Combine(dir, "results.json");
        return File.Exists(path) ? File.ReadAllText(path) : "no results.json";
    }

    [Fact]
    public void CleanExecute_RejectsUnsignedOrForeignSignedScan()
    {
        // audit S1: the persisted plan sits in the user's profile and steers an ELEVATED
        // deletion - only a plan signed with the journal key may be executed. An unsigned
        // file, a file signed with another key, and a modified payload are all refused
        // BEFORE anything is deleted, with an honest reason (not "not found").
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.RestorePointProviderFactory = () => FakeRestorePoint.Created();
        var savedMac = AgentHost.JournalMacFactory;
        AgentHost.JournalMacFactory = () => Wc.Core.Journal.JournalMac.ForKey(TestKey());
        var scansDir = Path.Combine(Path.GetTempPath(), $"wc-scans-{Guid.NewGuid():N}");
        AgentHost.CleanScansDirOverride = scansDir;
        var ruleIds = new[] { "clean.test.no-such-rule" };
        string Analyze() => JsonSerializer.Serialize(new[]
        {
            new { Cap = "CleanAnalyze", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds)) },
        });
        string Execute(Guid id) => JsonSerializer.Serialize(new[]
        {
            new { Cap = "CleanAnalyze", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanAnalyzePayload(ruleIds)) },
            new { Cap = "CleanExecute", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(
                ruleIds, "Permanent", id)) },
        });
        string Error(string dir) => JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")))
            .RootElement.GetProperty("Results")[1].GetProperty("Error").GetString()!;

        try
        {
            var (code0, dir0) = RunWithJobs(Analyze(),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.True(code0 == 0, ResultsError(dir0));
            var scanId = JsonDocument.Parse(JsonDocument.Parse(
                    File.ReadAllText(Path.Combine(dir0, "results.json")))
                .RootElement.GetProperty("Results")[0].GetProperty("ResultJson").GetString()!)
                .RootElement.GetProperty("SessionId").GetGuid();
            var planFile = Path.Combine(scansDir, $"{scanId:N}.scan.json");
            Assert.True(File.Exists(planFile));
            var saved = File.ReadAllBytes(planFile);
            Assert.True(saved.AsSpan().StartsWith("WCS1"u8), "P2-1b: the persisted plan is AES-GCM encrypted");

            // a) unencrypted/corrupted plan
            File.WriteAllBytes(planFile, "{\"SessionId\":\"00000000-0000-0000-0000-000000000000\"}"u8.ToArray());
            var (codeA, dirA) = RunWithJobs(Execute(scanId),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(1, codeA);
            Assert.Contains("повреждён или не зашифрован", Error(dirA), StringComparison.Ordinal);

            // b) well-formed WCS1 envelope encrypted with a DIFFERENT key (or tampered byte)
            var tampered = (byte[])saved.Clone();
            tampered[^1] ^= 0xFF;
            File.WriteAllBytes(planFile, tampered);
            var (codeB, dirB) = RunWithJobs(Execute(scanId),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(1, codeB);
            Assert.Contains("подпись или шифр плана очистки не совпадает", Error(dirB), StringComparison.Ordinal);

            foreach (var d in new[] { dir0, dirA, dirB }) { try { Directory.Delete(d, true); } catch { } }
        }
        finally
        {
            AgentHost.CleanScansDirOverride = null;
            AgentHost.RestorePointProviderFactory = null!;
            AgentHost.JournalMacFactory = savedMac;
            try { Directory.Delete(scansDir, true); } catch { }
        }
    }

    [LiveFact("WC_RUN_LIVE_TESTS")]
    public void SetStartupEntry_IsJournaled_NoOpLeavesNoSession_RevertRestores()
    {
        // audit S2: startup toggles used to bypass the journal and the ChangeSet entirely,
        // so the UI's "every change is journaled and revertible" was false for the startup
        // page. They are now journaled (one session per agent batch), a toggle that changes
        // nothing leaves no session behind, and "revert last" restores the prior bytes.
        AgentHost.CallerBindingRequired = () => false;
        // built from the service constant with an explicit separator char: the value must
        // be byte-identical to what the guard compares, so no literal escaping sits in between
        var approved = "HKCU:" + (char)92 + Wc.Core.Startup.StartupService.ApprovedSubKey;
        var runPath = Wc.Core.Startup.StartupService.RunSubKey;
        var name = "OptiBoxTest_" + Guid.NewGuid().ToString("N")[..8];
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wc-agentdata-{Guid.NewGuid():N}");
        var savedRoot = AgentHost.DataRootOverride;
        var savedMac = AgentHost.JournalMacFactory;
        var key = TestKey();
        AgentHost.DataRootOverride = dataRoot;
        AgentHost.JournalMacFactory = () => Wc.Core.Journal.JournalMac.ForKey(key);
        Microsoft.Win32.RegistryKey? run = null;
        try
        {
            run = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.CurrentUser,
                Microsoft.Win32.RegistryView.Registry64).CreateSubKey(runPath, writable: true);
            run.SetValue(name, "\"C:\\Windows\\notepad.exe\" /test");
            var journal = () => new Wc.Core.Apply.ApplyEngine(dataRoot,
                journalMac: Wc.Core.Journal.JournalMac.ForKey(key)).Journal;
            string Toggle(bool enable) => JsonSerializer.Serialize(new[]
            {
                new { Cap = "SetStartupEntry", Payload = JsonSerializer.Serialize(
                    new BrokerJobs.SetStartupPayload(approved, name, enable)) },
            });
            Assert.True(Wc.Core.Startup.StartupService.IsAllowedToggleTarget(approved, name, out var guard), guard);
            Assert.Empty(journal().ListSessions());

            // 1. a real change lands in the journal
            var (code1, dir1) = RunWithJobs(Toggle(false),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.True(code1 == 0, ResultsError(dir1));
            var sessions = journal().ListSessions();
            Assert.Equal(1, Assert.Single(sessions).EntryCount);
            var live = Wc.Core.Primitives.RegistryService.ReadValue(approved, name);
            Assert.True(live is { Existed: true });
            Assert.NotEqual(0, ((byte[])live!.Raw!)[0] & 0x01); // bit0 set = disabled

            // 2. the identical toggle changes nothing and creates no empty session
            var (code2, dir2) = RunWithJobs(Toggle(false),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(0, code2);
            Assert.Single(journal().ListSessions());

            // 3. revert last session restores the prior state (the value did not exist)
            var (code3, dir3) = RunWithJobs(JsonSerializer.Serialize(new[] { new { Cap = "RevertLastSession", Payload = "{}" } }),
                "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(0, code3);
            Assert.False(Wc.Core.Primitives.RegistryService.ReadValue(approved, name)?.Existed ?? false);

            foreach (var d in new[] { dir1, dir2, dir3 }) { try { Directory.Delete(d, true); } catch { } }
        }
        finally
        {
            AgentHost.DataRootOverride = savedRoot;
            AgentHost.JournalMacFactory = savedMac;
            try { run?.DeleteValue(name, throwOnMissingValue: false); run?.Dispose(); } catch { }
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.CurrentUser,
                    Microsoft.Win32.RegistryView.Registry64);
                using var original = root.OpenSubKey(Wc.Core.Startup.StartupService.ApprovedSubKey, writable: true);
                original?.DeleteValue(name, throwOnMissingValue: false);
            }
            catch { }
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }

    [Fact]
    public void CleanExecute_StandalonePermanent_IsGatedByRestorePoint()
    {
        // item 11: a standalone Permanent clean (no RP job in the package) is gated the
        // same way as maintenance - a refused restore point stops it before deletion
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.RestorePointProviderFactory = () => FakeRestorePoint.Refused();
        try
        {
            var (code, dir) = RunWithJobs(JsonSerializer.Serialize(new[]
            {
                new { Cap = "CleanAnalyze", Payload = "{}" },
                new { Cap = "CleanExecute", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(
                    ["clean.test.no-such-rule"], "Permanent")) },
            }), "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(1, code);
            var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
            Assert.Contains("пакет остановлен", file.RootElement.GetProperty("Results")[1]
                .GetProperty("Error").GetString(), StringComparison.Ordinal);
            try { Directory.Delete(dir, true); } catch { }
        }
        finally { AgentHost.RestorePointProviderFactory = null!; }
    }

    [Fact]
    public void Agent_BatchDeadline_Expires_TasksReportedAsTimeout()
    {
        // item 5: the parent cannot kill an elevated child, so the agent self-terminates:
        // unstarted jobs are reported as timeout-interrupted while the parent still waits
        AgentHost.CallerBindingRequired = () => false;
        var saved = AgentHost.BatchDeadline;
        AgentHost.BatchDeadline = TimeSpan.Zero;
        try
        {
            var (code, dir) = RunWithJobs(JsonSerializer.Serialize(new[]
            {
                new { Cap = "PlanCatalogEntry", Payload = JsonSerializer.Serialize(new BrokerJobs.ApplyPayload("privacy.personalization.tailored")) },
                new { Cap = "FlushDns", Payload = "{}" },
            }), "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(1, code);
            var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
            var results = file.RootElement.GetProperty("Results");
            Assert.Equal(2, results.GetArrayLength());
            Assert.All(results.EnumerateArray(), r =>
            {
                Assert.False(r.GetProperty("Ok").GetBoolean());
                Assert.Contains("прервана по таймауту", r.GetProperty("Error").GetString(), StringComparison.Ordinal);
            });
        }
        finally { AgentHost.BatchDeadline = saved; }
    }

    [Fact]
    public void BatchDeadline_GrowsWithRestorePointHelpers()
    {
        // audit 29.11 §4: a legal "create + delete point" batch must not be cut off by the
        // base deadline - every restore-point helper adds its own 240 s budget.
        var baseDeadline = TimeSpan.FromMinutes(9);
        Assert.Equal(baseDeadline, AgentHost.ComputeBatchDeadline(baseDeadline, new (string, string?)[] { ("FlushDns", "{}") }));
        Assert.Equal(baseDeadline + TimeSpan.FromSeconds(AgentHost.HelperBudgetSeconds),
            AgentHost.ComputeBatchDeadline(baseDeadline, new (string, string?)[] { ("CreateRestorePoint", "{}") }));
        Assert.Equal(baseDeadline + TimeSpan.FromSeconds(3 * AgentHost.HelperBudgetSeconds),
            AgentHost.ComputeBatchDeadline(baseDeadline, new (string, string?)[]
            {
                ("CreateRestorePoint", "{}"),
                ("DeleteRestorePoint", "{}"),
                ("CleanExecute", JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload([], "Permanent"))),
            }));
        // AUD-04: a permanent clean with a known plan size gets a realistic per-file budget
        // (100 files/s floor, capped at 1 hour) on top of the helper budget.
        Assert.Equal(baseDeadline + TimeSpan.FromSeconds(AgentHost.HelperBudgetSeconds) + TimeSpan.FromSeconds(100),
            AgentHost.ComputeBatchDeadline(baseDeadline, new (string, string?)[]
            {
                ("CleanExecute", JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(
                    [], "Permanent", ExpectedItemCount: 10_000))),
            }));

        // AUD-04: each additional AppX package adds up to 10 minutes (remove + deprovision).
        Assert.Equal(baseDeadline + TimeSpan.FromSeconds(AgentHost.HelperBudgetSeconds) + TimeSpan.FromMinutes(40),
            AgentHost.ComputeBatchDeadline(baseDeadline, new (string, string?)[]
            {
                ("RemoveBloatware", JsonSerializer.Serialize(new BrokerJobs.RemoveBloatwarePayload(
                    [], ["A", "B", "C", "D", "E"], false))),
            }));

        // the recycle-mode clean is not helper-bound: no growth
        Assert.Equal(baseDeadline, AgentHost.ComputeBatchDeadline(baseDeadline, new (string, string?)[]
        {
            ("CleanExecute", JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload([], "Recycle"))),
        }));

        // driver updates + 2 helpers exceed the old fixed 30-min parent wait: parent timeout must stay ahead
        var longJobs = new[]
        {
            new BrokerJobRunner.JobRequest(WcCapability.InstallDriverUpdates, "[]"),
            new BrokerJobRunner.JobRequest(WcCapability.CreateRestorePoint, "{}"),
            new BrokerJobRunner.JobRequest(WcCapability.RemoveBloatware, "{}"),
        };
        var agentDeadline = AgentHost.ComputeBatchDeadline(baseDeadline,
            longJobs.Select(j => (j.Capability.ToString(), (string?)j.PayloadJson)));
        Assert.True(agentDeadline > TimeSpan.FromMinutes(30));
        var parentTimeoutMs = BrokerJobRunner.ComputeParentTimeoutMs(longJobs, baseDeadline);
        Assert.True(parentTimeoutMs > agentDeadline.TotalMilliseconds);
    }

    [Fact]
    public void SameImageFile_MatchesOnlyIdenticalBytes()
    {
        // item 6: parent binding compares file hashes, not just paths
        var a = Path.Combine(Path.GetTempPath(), $"wc-img-a-{Guid.NewGuid():N}.bin");
        var b = Path.Combine(Path.GetTempPath(), $"wc-img-b-{Guid.NewGuid():N}.bin");
        var c = Path.Combine(Path.GetTempPath(), $"wc-img-c-{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllBytes(a, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(b, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(c, new byte[] { 9, 9, 9 });
            Assert.True(AgentHost.SameImageFile(a, b), "identical bytes must match");
            Assert.False(AgentHost.SameImageFile(b, c), "different bytes must not match");
        }
        finally
        {
            File.Delete(a); File.Delete(b); File.Delete(c);
        }
    }

    [Fact]
    public void TamperedJournal_RefusesDestructiveJobs_AtBatchEntry()
    {
        // round-4 item 1: Tampered is checked ONCE at batch entry - RemoveBloatware and
        // CleanExecute (Permanent) are refused BEFORE any mutation, not only catalog applies
        AgentHost.CallerBindingRequired = () => false;
        AgentHost.JournalMacFactory = Wc.Core.Journal.JournalMac.Tampered;
        try
        {
            var (code, dir) = RunWithJobs(JsonSerializer.Serialize(new[]
            {
                new { Cap = "RemoveBloatware", Payload = JsonSerializer.Serialize(new BrokerJobs.RemoveBloatwarePayload([], ["Microsoft.Never.Existed"], false)) },
                new { Cap = "CleanExecute", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(["clean.test.no-such-rule"], "Permanent")) },
            }), "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            Assert.Equal(1, code);
            var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
            var results = file.RootElement.GetProperty("Results");
            Assert.All(results.EnumerateArray(), r =>
            {
                Assert.False(r.GetProperty("Ok").GetBoolean());
                Assert.Contains("ключ целостности журнала подменён", r.GetProperty("Error").GetString(), StringComparison.Ordinal);
            });
            try { Directory.Delete(dir, true); } catch { }
        }
        finally
        {
            AgentHost.RestorePointProviderFactory = null!;
            AgentHost.JournalMacFactory = null;
        }
    }

    [Fact]
    public void MaintenanceBatch_GatePassesOnce_SelfGatesAreSkipped()
    {
        // tail-5: the maintenance package [CreateRestorePoint, CleanAnalyze,
        // CleanExecute(P)] must create the restore point ONCE - the CleanExecute
        // self-gate is skipped because the batch gate already passed
        AgentHost.CallerBindingRequired = () => false;
        var fake = new FakeRestorePoint(); // Created outcome by default
        AgentHost.RestorePointProviderFactory = () => fake;
        try
        {
            var (code, dir) = RunWithJobs(JsonSerializer.Serialize(new[]
            {
                new { Cap = "CreateRestorePoint", Payload = "{}" },
                new { Cap = "CleanAnalyze", Payload = "{}" },
                new { Cap = "CleanExecute", Payload = JsonSerializer.Serialize(new BrokerJobs.CleanExecutePayload(
                    ["clean.test.no-such-rule"], "Permanent")) },
            }), "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());

            Assert.Equal(0, code);
            Assert.Equal(1, fake.CreateCalls); // ONE point creation, not two
            var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
            Assert.Equal(3, file.RootElement.GetProperty("Results").GetArrayLength());
            try { Directory.Delete(dir, true); } catch { }
        }
        finally { AgentHost.RestorePointProviderFactory = null!; }
    }

    [Fact]
    public void BuildArguments_CarriesParentTicket()
    {
        var args = BrokerJobRunner.BuildArguments(@"C:\s", new string('A', 64), parentPid: 4242, parentSecret: "DEADBEEFDEADBEEF");
        Assert.Contains($"{BrokerIntegrity.ParentPidArg} 4242", args, StringComparison.Ordinal);
        Assert.Contains($"{BrokerIntegrity.ParentSecretArg} DEADBEEFDEADBEEF", args, StringComparison.Ordinal);
    }

    [NonElevatedFact]
    public void RunJobs_OverRealAgent_SucceedsWithEchoVerification()
    {
        // the parent-side echo check runs on EVERY RunJobs call: this happy path proves
        // a legit session passes it (a tampered results.json cannot echo the secret)
        var result = BrokerJobRunner.RunJobs(
            Path.Combine(AppContext.BaseDirectory, "Wc.Agent.exe"),
            [new BrokerJobRunner.JobRequest(WcCapability.ListBloatware, "{}")],
            elevate: false, timeoutMs: 120_000);
        Assert.True(result.Ok, $"broker failed: {result.Error}");
    }

    [LiveFact("WC_RUN_LIVE_TESTS")]
    public void RevertSession_RevertsTheChosenOlderSession_NotTheNewest()
    {
        // P0-3: the journal page can revert ONE selected session. Two independent changes
        // are made, then only the OLDER session is reverted - the newer change must stay.
        AgentHost.CallerBindingRequired = () => false;
        var approved = "HKCU:" + (char)92 + Wc.Core.Startup.StartupService.ApprovedSubKey;
        var runPath = Wc.Core.Startup.StartupService.RunSubKey;
        var nameA = "OptiBoxP0A_" + Guid.NewGuid().ToString("N")[..6];
        var nameB = "OptiBoxP0B_" + Guid.NewGuid().ToString("N")[..6];
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wc-agentdata-{Guid.NewGuid():N}");
        var savedRoot = AgentHost.DataRootOverride;
        var savedMac = AgentHost.JournalMacFactory;
        var key = TestKey();
        var dirs = new List<string>();
        Microsoft.Win32.RegistryKey? run = null;
        try
        {
            run = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.CurrentUser,
                Microsoft.Win32.RegistryView.Registry64).CreateSubKey(runPath, writable: true);
            run.SetValue(nameA, "\"C:\\Windows\\notepad.exe\"");
            run.SetValue(nameB, "\"C:\\Windows\\notepad.exe\"");
            AgentHost.DataRootOverride = dataRoot;
            AgentHost.JournalMacFactory = () => Wc.Core.Journal.JournalMac.ForKey(key);
            var journal = () => new Wc.Core.Apply.ApplyEngine(dataRoot,
                journalMac: Wc.Core.Journal.JournalMac.ForKey(key)).Journal;
            Assert.True(Wc.Core.Startup.StartupService.IsAllowedToggleTarget(approved, nameA, out var gA), gA);
            Assert.True(Wc.Core.Startup.StartupService.IsAllowedToggleTarget(approved, nameB, out var gB), gB);
            Assert.Empty(journal().ListSessions());

            string Disable(string name) => JsonSerializer.Serialize(new[]
            {
                new { Cap = "SetStartupEntry", Payload = JsonSerializer.Serialize(
                    new BrokerJobs.SetStartupPayload(approved, name, false)) },
            });

            var (c1, d1) = RunWithJobs(Disable(nameA), "--parent-pid", "12345",
                "--parent-secret", BrokerIntegrity.NewParentSecret());
            dirs.Add(d1);
            Assert.True(c1 == 0, ResultsError(d1));
            var oldest = Assert.Single(journal().ListSessions()).SessionId;

            var (c2, d2) = RunWithJobs(Disable(nameB), "--parent-pid", "12345",
                "--parent-secret", BrokerIntegrity.NewParentSecret());
            dirs.Add(d2);
            Assert.True(c2 == 0, ResultsError(d2));
            var sessions = journal().ListSessions();
            Assert.Equal(2, sessions.Count);
            var newest = sessions.Single(s => s.SessionId != oldest).SessionId;
            Assert.True(Wc.Core.Primitives.RegistryService.ReadValue(approved, nameB) is { Existed: true });

            var (c3, d3) = RunWithJobs(JsonSerializer.Serialize(new[]
            {
                new { Cap = "RevertSession", Payload = JsonSerializer.Serialize(
                    new BrokerJobs.RevertSessionPayload(oldest)) },
            }), "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            dirs.Add(d3);
            Assert.True(c3 == 0, ResultsError(d3));

            // the chosen (older) change is gone, the newer one is untouched
            Assert.False(Wc.Core.Primitives.RegistryService.ReadValue(approved, nameA)?.Existed ?? false);
            Assert.True(Wc.Core.Primitives.RegistryService.ReadValue(approved, nameB) is { Existed: true });
            // and the newest session is still the newer one - we did not touch it
            Assert.Equal(newest, journal().ListSessions()[0].SessionId);
        }
        finally
        {
            AgentHost.DataRootOverride = savedRoot;
            AgentHost.JournalMacFactory = savedMac;
            try { run?.DeleteValue(nameA, throwOnMissingValue: false); run?.DeleteValue(nameB, throwOnMissingValue: false); run?.Dispose(); } catch { }
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.CurrentUser,
                    Microsoft.Win32.RegistryView.Registry64);
                using var original = root.OpenSubKey(Wc.Core.Startup.StartupService.ApprovedSubKey, writable: true);
                original?.DeleteValue(nameA, throwOnMissingValue: false);
                original?.DeleteValue(nameB, throwOnMissingValue: false);
            }
            catch { }
            foreach (var d in dirs) { try { Directory.Delete(d, true); } catch { } }
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }

    [Fact]
    public void RevertSession_UnknownId_IsRefused_AndChangesNothing()
    {
        AgentHost.CallerBindingRequired = () => false;
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wc-agentdata-{Guid.NewGuid():N}");
        var savedRoot = AgentHost.DataRootOverride;
        var savedMac = AgentHost.JournalMacFactory;
        try
        {
            AgentHost.DataRootOverride = dataRoot;
            AgentHost.JournalMacFactory = () => Wc.Core.Journal.JournalMac.ForKey(TestKey());
            var (code, dir) = RunWithJobs(JsonSerializer.Serialize(new[]
            {
                new { Cap = "RevertSession", Payload = JsonSerializer.Serialize(
                    new BrokerJobs.RevertSessionPayload(Guid.NewGuid())) },
            }), "--parent-pid", "12345", "--parent-secret", BrokerIntegrity.NewParentSecret());
            try
            {
                Assert.Equal(1, code);
                var results = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "results.json")));
                Assert.Contains("не найдена", results.RootElement.GetProperty("Results")[0]
                    .GetProperty("Error").GetString(), StringComparison.Ordinal);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
        finally
        {
            AgentHost.DataRootOverride = savedRoot;
            AgentHost.JournalMacFactory = savedMac;
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }
}
