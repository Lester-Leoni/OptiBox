using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Apply;
using Wc.Core.Catalog;
using Wc.Core.Clean;
using Wc.Core.Primitives;
using Wc.Core.Startup;

namespace Wc.Core.Elevation;

/// <summary>
/// Short-lived elevated helper (OptiBox.exe --agent, or the dev/test shim Wc.Agent.exe)
/// with a file-based session protocol:
///   --session DIR --jobs-sha256 HEX   (command line, fixed at UAC time)
///   DIR\jobs.json    (in)  - verified against the hash BEFORE parsing; closed WcCapability set only
///   DIR\results.json (out) - per-job results; exit code 0 = all ok
/// Catalogs are compiled into the binary - the agent never reads catalog JSON from disk.
/// One UAC prompt covers the whole job batch; the process always exits.
/// Exit codes: 0 ok, 1 some job failed, 2 bad arguments, 3 fatal, 4 integrity check failed.
/// </summary>
public static class AgentHost
{
    /// <summary>Command-line switch that turns OptiBox.exe into the elevated agent.</summary>
    public const string AgentSwitch = "--agent";

    /// <summary>True when the process was started as the agent (checked before any UI init).</summary>
    public static bool IsAgentInvocation(string[] args) => args.Length > 0 && args[0] == AgentSwitch;

    /// <summary>Overridable for tests. Production default: the caller binding (audit H-1) is
    /// enforced exactly when the agent is elevated - which is every real run through UAC.
    /// A non-elevated run (tests, manual dev run) executes with user rights only.</summary>
    public static Func<bool> CallerBindingRequired { get; set; } = static () => Platform.NativeProcess.IsElevated();

    private static Wc.Core.Safety.IRestorePointProvider DefaultRestorePointProvider() =>
        new Wc.Core.Safety.RestorePointService();

    /// <summary>Overridable for tests: the restore-point provider behind the A2 gate.</summary>
    public static Func<Wc.Core.Safety.IRestorePointProvider> RestorePointProviderFactory { get; set; } =
        DefaultRestorePointProvider;

    /// <summary>Overridable for tests: the journal integrity provider behind the Engine
    /// (round-4 item 1 tests inject a Tampered provider).</summary>
    public static Func<Journal.JournalMac>? JournalMacFactory { get; set; }

    /// <summary>Round-3 item 5: the parent cannot kill an elevated child (access denied),
    /// so the agent enforces its OWN batch deadline - strictly under the parent's 10-minute
    /// wait. Jobs that did not start by the deadline are reported "interrupted by timeout"
    /// and results are written while the parent is still listening. Overridable for tests.</summary>
    public static TimeSpan BatchDeadline { get; set; } = TimeSpan.FromMinutes(9);

    /// <summary>Legal worst-case duration of ONE restore-point helper (item 12: a shadow
    /// copy on slow storage - audit 29.11 §4). Batches grow their deadline by this per
    /// helper-bound job, see <see cref="ComputeBatchDeadline"/>.</summary>
    public const int HelperBudgetSeconds = 240;

    /// <summary>Overridable for tests: where persisted cleaning scans live (A4).</summary>
    public static string? CleanScansDirOverride { get; set; }

    /// <summary>P1-5 test seam: called with the capability right before a job runs (after the
    /// cancel check), so a test can drop cancel.flag in the middle of a batch.</summary>
    public static Action<string>? JobStartedObserver { get; set; }

    private static ApplyEngine? _engine;
    private static CleanEngine? _cleanEngine;
    // P1-5: progress/cancel state of the batch in flight (one agent process = one batch).
    private static string? _progressDir;
    private static Action<ProgressState>? _pipeProgressSink;
    private static volatile bool _pipeCancelRequested;
    private static int _progressTotal;
    private static int _progressDone;
    private static string _progressCap = "";
    private static string _progressPhase = "";
    private static int _progressStepDone;
    private static int _progressStepTotal;
    private static bool _batchCancelled;
    private static CleanScan? _lastScan;
    private static bool _gatePassedInBatch;
    private static Guid? _startupSession;

    /// <summary>Runs one agent session; returns the process exit code.
    /// 0 ok, 1 some job failed, 2 bad arguments, 3 fatal, 4 integrity check failed,
    /// 5 caller rejected (not started by the OptiBox UI).</summary>
    public static int Run(string[] args)
    {
        string? sessionDir = null;
        string? pipeName = null;
        string? expectedHash = null;
        string? userSid = null;
        int? parentPid = null;
        string? parentSecret = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--session": sessionDir = args[i + 1]; break;
                case "--pipe": pipeName = args[i + 1]; break;
                case BrokerIntegrity.JobsHashArg: expectedHash = args[i + 1]; break;
                case Platform.UserContext.SidArg: userSid = args[i + 1]; break;
                case "--parent-pid": parentPid = int.TryParse(args[i + 1], out var pid) ? pid : null; break;
                case "--parent-secret": parentSecret = args[i + 1]; break;
            }
        }
        var fileMode = sessionDir is not null && pipeName is null;
        var pipeMode = pipeName is not null && sessionDir is null;
        if ((!fileMode && !pipeMode) || expectedHash is null || expectedHash.Length != 64
            || parentPid is null || parentSecret is null || parentSecret.Length < 16)
            return 2; // missing mandatory arguments
        if (fileMode && (!Directory.Exists(sessionDir!) || Platform.SafeFileOps.IsReparsePoint(sessionDir!)))
            return !Directory.Exists(sessionDir!) ? 2 : 4; // session directory must exist and never be a junction/symlink

        NamedPipeClientStream? pipeClient = null;
        StreamReader? pipeReader = null;
        StreamWriter? pipeWriter = null;
        SemaphoreSlim? pipeWriteGate = null;
        CancellationTokenSource? pipeReadCts = null;
        Task? pipeReadTask = null;
        var ackReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void SendPipeFrame(PipeProtocol.Frame frame)
        {
            if (pipeWriter is null || pipeWriteGate is null) return;
            if (!pipeWriteGate.Wait(2000)) return;
            try
            {
                if (pipeClient is { IsConnected: true })
                    pipeWriter.WriteLine(PipeProtocol.Serialize(frame));
            }
            catch { /* pipe closed */ }
            finally { pipeWriteGate.Release(); }
        }

        try
        {
            // H-1: a hash is not a secret - any local process can craft jobs and start this exe
            // elevated via UAC. The agent therefore verifies its REAL parent (kernel-recorded PID
            // whose image must be this very exe).
            if (CallerBindingRequired() && !CallerIsLegitUi(parentPid.Value))
            {
                Trace($"caller rejected: parent pid {parentPid} is not the OptiBox UI");
                return 5;
            }
            if (fileMode && CallerBindingRequired())
            {
                Trace("legacy --session file mode is refused in production elevated agent");
                return 2;
            }

            Trace("agent started");

            byte[] jobsBytes;
            if (pipeMode)
            {
                pipeClient = new NamedPipeClientStream(".", pipeName!, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipeClient.Connect(15_000);
                if (!PipeNative.GetNamedPipeServerProcessId(pipeClient.SafePipeHandle, out var serverPid)
                    || serverPid != (uint)parentPid.Value)
                {
                    Trace($"pipe server PID mismatch: got {serverPid}, expected {parentPid.Value}");
                    return 5;
                }

                pipeReader = new StreamReader(pipeClient, PipeProtocol.WireEncoding,
                    detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);
                pipeWriter = new StreamWriter(pipeClient, PipeProtocol.WireEncoding,
                    bufferSize: 65536, leaveOpen: true) { AutoFlush = true };
                pipeWriteGate = new SemaphoreSlim(1, 1);

                SendPipeFrame(new PipeProtocol.Frame("hello", ParentSecret: parentSecret));

                using var handshakeCts = new CancellationTokenSource(15_000);
                var jobsLine = pipeReader.ReadLineAsync(handshakeCts.Token).GetAwaiter().GetResult();
                var jobsFrame = PipeProtocol.Deserialize(jobsLine);
                if (jobsFrame is null || !string.Equals(jobsFrame.Type, "jobs", StringComparison.Ordinal)
                    || !ConstantTimeEquals(jobsFrame.ParentSecret, parentSecret)
                    || jobsFrame.JobsJson is null)
                {
                    Trace("invalid or missing jobs frame on pipe");
                    return 4;
                }

                jobsBytes = PipeProtocol.WireEncoding.GetBytes(jobsFrame.JobsJson);
                pipeReadCts = new CancellationTokenSource();
                var ct = pipeReadCts.Token;
                _pipeCancelRequested = false;
                pipeReadTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            var line = await pipeReader.ReadLineAsync(ct).ConfigureAwait(false);
                            if (line is null) break;
                            var frame = PipeProtocol.Deserialize(line);
                            if (frame is null) continue;
                            if (string.Equals(frame.Type, "cancel", StringComparison.Ordinal))
                                _pipeCancelRequested = true;
                            else if (string.Equals(frame.Type, "ack", StringComparison.Ordinal))
                            {
                                ackReceived.TrySetResult(true);
                                break;
                            }
                        }
                    }
                    catch { /* pipe closed / cancelled */ }
                });
                _pipeProgressSink = state => SendPipeFrame(new PipeProtocol.Frame("progress", Progress: state));
            }
            else
            {
                // Read ONCE into memory, verify, then parse the same bytes: a swap of
                // jobs.json after the UAC prompt is detected and nothing is executed.
                var jobsPath = Path.Combine(sessionDir!, "jobs.json");
                if (Platform.SafeFileOps.IsReparsePoint(jobsPath))
                {
                    Trace("jobs.json is a reparse point - refusing the batch");
                    return 4;
                }
                using var fs = Platform.SafeFileOps.OpenLocalRead(jobsPath);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                jobsBytes = ms.ToArray();
            }

            if (!ConstantTimeEquals(BrokerIntegrity.HashHex(jobsBytes), expectedHash, ignoreCase: true))
            {
                Trace("jobs payload hash mismatch - refusing the whole batch");
                return 4;
            }

            var jobs = JsonSerializer.Deserialize<List<JobItem>>(jobsBytes, BrokerJson.Options);
            if (jobs is null || jobs.Count == 0) return 2;

            // Standard user + administrator's password in UAC: work on the CALLER's
            // HKCU and profile, not on the administrator's.
            if (userSid is not null && Platform.UserContext.TryRedirect(userSid, out var who))
                Trace($"user redirection: {who}");
            ScanPlanCrypto.CleanupExpired(ScansDir, DateTime.UtcNow, ScanPlanCrypto.PlanLifetime);

            // A2 + round-3 item 10: ANY destructive job (permanent clean, AppX removal)
            // in ANY position makes a restore-point job a GATE - its refusal stops the
            // batch instead of being logged after the deletion already happened.
            var destructive = jobs.Any(j =>
                (j.Cap == nameof(WcCapability.CleanExecute)
                 && Payload<BrokerJobs.CleanExecutePayload>(j.Payload ?? "{}").Mode == "Permanent")
                || j.Cap == nameof(WcCapability.RemoveBloatware));
            var gateRestorePoint = destructive &&
                jobs.Any(j => j.Cap == nameof(WcCapability.CreateRestorePoint));
            _lastScan = null;
            _gatePassedInBatch = false;
            _startupSession = null;

            // P1-5: from here on the parent can watch progress and ask it to stop.
            _progressDir = pipeMode ? PipeProtocol.PipePrefix + pipeName : sessionDir;
            _progressTotal = jobs.Count;
            _progressDone = 0;
            _progressCap = "";
            _progressPhase = Loc.Tr("запуск");
            _progressStepDone = 0;
            _progressStepTotal = 0;
            _batchCancelled = false;
            ReportProgress();

            var results = new List<ResultItem>();
            var allOk = true;
            var batchStart = DateTime.UtcNow;
            var timedOut = false;
            var batchDeadline = ComputeBatchDeadline(BatchDeadline, jobs.Select(j => (j.Cap, j.Payload)));

            // round-4 item 1: the journal key state is checked ONCE at batch entry. When
            // the key is Tampered, EVERY destructive job in the batch (AppX removal,
            // permanent clean, catalog applies, startup toggles, recycle-bin emptying)
            // is refused BEFORE any mutation - not just the ApplyEngine catalog path.
            var destructiveKnown = false;
            var journalTampered = false;
            bool JournalTampered()
            {
                if (!destructiveKnown)
                {
                    journalTampered = Engine().Journal.Mac.State == Journal.JournalMac.MacState.Tampered;
                    destructiveKnown = true;
                    if (journalTampered)
                        Trace("journal key TAMPERED - destructive jobs are refused at batch entry");
                }
                return journalTampered;
            }
            foreach (var job in jobs)
            {
                if (WcCapabilityPolicy.IsBlockedWhenJournalTampered(job.Cap) && JournalTampered())
                {
                    allOk = false;
                    Trace($"job {job.Cap} refused: journal key tampered");
                    results.Add(new ResultItem(false, null,
                        Loc.Tr(BrokerJobs.JournalBlockedError)));
                    continue;
                }
                if (timedOut || DateTime.UtcNow - batchStart > batchDeadline)
                {
                    // item 5: this job and every remaining one never started
                    var firstTimeout = !timedOut;
                    timedOut = true;
                    allOk = false;
                    Trace($"job {job.Cap} skipped: batch deadline exceeded");
                    results.Add(new ResultItem(false, null, firstTimeout
                        ? Loc.Tr("операция прервана по таймауту агента (лимит пакета); оставшиеся задания не выполнялись")
                        : Loc.Tr("операция прервана по таймауту агента (лимит пакета)")));
                    continue;
                }
                _progressCap = job.Cap;
                _progressPhase = "";
                _progressStepDone = 0;
                _progressStepTotal = 0;
                if (CancelRequestedByUser())
                {
                    // P1-5: the user pressed ОТМЕНА. Nothing of this or the following jobs
                    // runs; each one is reported so the parent gets a full result list.
                    allOk = false;
                    _batchCancelled = true;
                    Trace($"job {job.Cap} skipped: cancel requested by user");
                    results.Add(new ResultItem(false, null,
                        Loc.Tr("отменено пользователем (кнопка ОТМЕНА) — задание не выполнялось")));
                    ReportProgress();
                    continue;
                }
                Trace($"job {job.Cap} start");
                var gateAlreadyPassed = _gatePassedInBatch;
                JobStartedObserver?.Invoke(job.Cap);
                try
                {
                    var result = ExecuteJob(job.Cap, job.Payload ?? "{}",
                        gateRestorePoint && job.Cap == nameof(WcCapability.CreateRestorePoint),
                        gateAlreadyPassed);
                    if (gateRestorePoint && job.Cap == nameof(WcCapability.CreateRestorePoint)
                        && GatePassed(result))
                        _gatePassedInBatch = true; // tail-5: the batch gate has PASSED - self-gates skip
                    results.Add(new ResultItem(true, result, null));
                    Trace($"job {job.Cap} done ({result.Length} chars)");
                    _progressDone++;
                    _progressPhase = "";
                    _progressStepDone = 0;
                    _progressStepTotal = 0;
                    ReportProgress();
                }
                catch (Wc.Core.Safety.SafetyGateException ex)
                {
                    allOk = false;
                    results.Add(new ResultItem(false, null, ex.Message));
                    Trace($"job {job.Cap} GATE: {ex.Message} — remaining jobs are NOT executed");
                    break; // the rest of the batch never runs
                }
                catch (Exception ex)
                {
                    allOk = false;
                    results.Add(new ResultItem(false, null, ex.Message));
                    Trace($"job {job.Cap} error: {ex.Message}");
                }
            }

            _progressPhase = _batchCancelled ? Loc.Tr("отменено") : Loc.Tr("готово");
            ReportProgress();
            var outJson = JsonSerializer.Serialize(
                new ResultFile(allOk, results, allOk ? null : Loc.Tr("одна или несколько задач завершились с ошибкой"),
                    parentSecret, _batchCancelled),
                BrokerJson.Options);
            if (pipeMode)
            {
                SendPipeFrame(new PipeProtocol.Frame("result", ResultJson: outJson));
                ackReceived.Task.Wait(3000);
                Trace("results sent over pipe, exiting");
            }
            else
            {
                var outPath = Path.Combine(sessionDir!, "results.json");
                Platform.SafeFileOps.WriteAllTextNoFollow(outPath, outJson);
                Trace("results written, exiting");
            }
            return allOk ? 0 : 1;
        }
        catch (Exception ex)
        {
            Trace($"agent fatal: {ex.Message}");
            try
            {
                var fail = JsonSerializer.Serialize(new ResultFile(false, [], ex.Message, parentSecret), BrokerJson.Options);
                if (pipeMode)
                {
                    SendPipeFrame(new PipeProtocol.Frame("result", ResultJson: fail));
                    ackReceived.Task.Wait(1500);
                }
                else
                {
                    var errPath = Path.Combine(sessionDir!, "results.json");
                    Platform.SafeFileOps.WriteAllTextNoFollow(errPath, fail);
                }
            }
            catch { /* nothing else to report through */ }
            return 3;
        }
        finally
        {
            _pipeProgressSink = null;
            _pipeCancelRequested = false;
            _progressDir = null;
            try { pipeReadCts?.Cancel(); } catch { }
            try { pipeReadTask?.Wait(500); } catch { }
            pipeReadCts?.Dispose();
            pipeWriter?.Dispose();
            pipeReader?.Dispose();
            pipeWriteGate?.Dispose();
            pipeClient?.Dispose();
        }
    }

    /// <summary>The agent accepts orders only from the OptiBox UI: the kernel-recorded
    /// parent PID must be the PID passed at UAC time and its image must be this very exe -
    /// verified by FILE HASH, not just by path (round-3 item 6: a same-path file with
    /// different bytes is not our binary).</summary>
    private static bool CallerIsLegitUi(int parentPid)
    {
        var realParent = Platform.NativeProcess.GetParentProcessId();
        if (realParent is null || realParent.Value != parentPid)
        {
            Trace($"caller binding: real parent {realParent?.ToString() ?? "?"} != ticket {parentPid}");
            return false;
        }
        var image = Platform.NativeProcess.GetImagePath(parentPid);
        var self = Environment.ProcessPath;
        if (image is null || self is null || !string.Equals(image, self, StringComparison.OrdinalIgnoreCase))
        {
            Trace($"caller binding: parent image {image ?? "?"} != {self ?? "?"}");
            return false;
        }
        if (!SameImageFile(image, self))
        {
            Trace("caller binding: parent image hash differs from our own exe");
            return false;
        }
        return true;
    }

    /// <summary>SHA-256 of both image files must match.</summary>
    internal static bool SameImageFile(string pathA, string pathB)
    {
        var hashA = ComputeFileHash(pathA);
        var hashB = ComputeFileHash(pathB);
        return hashA is not null && hashB is not null
            && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(hashA, hashB);
    }

    internal static bool ConstantTimeEquals(string? a, string? b, bool ignoreCase = false)
    {
        if (a is null || b is null) return false;
        var normA = ignoreCase ? a.ToUpperInvariant() : a;
        var normB = ignoreCase ? b.ToUpperInvariant() : b;
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(normA),
            System.Text.Encoding.UTF8.GetBytes(normB));
    }

    private static byte[]? ComputeFileHash(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return System.Security.Cryptography.SHA256.HashData(fs);
        }
        catch { return null; }
    }

    private sealed record JobItem(string Cap, string? Payload);
    private sealed record ResultItem(bool Ok, string? ResultJson, string? Error);
    /// <summary>ParentSecret echoes the one-time ticket the UI passed on the command line
    /// (audit M-1): the parent refuses results that do not carry it back.</summary>
    private sealed record ResultFile(bool Ok, List<ResultItem> Results, string? Error, string? ParentSecret,
        bool Cancelled = false);

    private static T Payload<T>(string payload) =>
        JsonSerializer.Deserialize<T>(payload, BrokerJson.Options)
        ?? throw new InvalidOperationException($"empty payload for {typeof(T).Name}");

    private static string ExecuteJob(string capability, string payload, bool gateRestorePoint = false,
        bool gateAlreadyPassed = false)
    {
        return capability switch
        {
            nameof(WcCapability.PlanCatalogEntry) => JobPlan(Payload<BrokerJobs.ApplyPayload>(payload)),
            nameof(WcCapability.ApplyCatalogEntry) => JobApply(Payload<BrokerJobs.ApplyPayload>(payload)),
            nameof(WcCapability.ApplyCatalogBatch) => JobApplyBatch(Payload<BrokerJobs.ApplyBatchPayload>(payload)),
            nameof(WcCapability.RevertLastSession) => JobRevertLastSession(),
            nameof(WcCapability.RevertSession) => JobRevertSession(Payload<BrokerJobs.RevertSessionPayload>(payload)),
            nameof(WcCapability.CleanAnalyze) => JobCleanAnalyze(Payload<BrokerJobs.CleanAnalyzePayload>(payload)),
            nameof(WcCapability.CleanExecute) => JobCleanExecute(Payload<BrokerJobs.CleanExecutePayload>(payload), gateAlreadyPassed),
            nameof(WcCapability.ListBloatware) => JobListBloatware(),
            nameof(WcCapability.RemoveBloatware) => JobRemoveBloatware(Payload<BrokerJobs.RemoveBloatwarePayload>(payload), gateAlreadyPassed),
            nameof(WcCapability.CreateRestorePoint) => JobCreateRestorePoint(gateRestorePoint),
            nameof(WcCapability.EmptyRecycleBin) => JobEmptyRecycleBin(),
            nameof(WcCapability.FlushDns) => JobFlushDns(),
            nameof(WcCapability.SetStartupEntry) => JobSetStartupEntry(Payload<BrokerJobs.SetStartupPayload>(payload)),
            nameof(WcCapability.RestorePoints) => JobListRestorePoints(),
            nameof(WcCapability.DeleteRestorePoint) => JobDeleteRestorePoint(Payload<BrokerJobs.DeleteRestorePointPayload>(payload)),
            nameof(WcCapability.JournalIntegrity) => JobJournalIntegrity(),
            nameof(WcCapability.RepairJournal) => JobRepairJournal(),
            nameof(WcCapability.ComponentCleanup) => JobComponentCleanup(),
            nameof(WcCapability.EnableDefenderRealtime) => JobDefenderRealtime(true),
            nameof(WcCapability.DisableDefenderRealtime) => JobDefenderRealtime(false),
            nameof(WcCapability.SetDns) => JobSetDns(Payload<BrokerJobs.SetDnsPayload>(payload)),
            nameof(WcCapability.EditHosts) => JobEditHosts(Payload<BrokerJobs.EditHostsPayload>(payload)),
            nameof(WcCapability.SetStartupTask) => JobSetStartupTask(Payload<BrokerJobs.SetStartupTaskPayload>(payload)),
            nameof(WcCapability.ApplyCustomizations) => JobApplyCustomizations(Payload<BrokerJobs.ApplyCustomizePayload>(payload)),
            nameof(WcCapability.WslUpdate) => JobWslUpdate(),
            nameof(WcCapability.ForceEjectDrive) => JobForceEjectDrive(Payload<BrokerJobs.ForceEjectPayload>(payload)),
            nameof(WcCapability.InstallDriverUpdates) => JsonSerializer.Serialize(
                Wc.Core.Updates.DriverUpdates.Install(Payload<Wc.Core.Updates.DriverSelection[]>(payload),
                    RestorePointProviderFactory(), CancelRequestedByUser, ReportStep)),
            _ => throw new InvalidOperationException($"capability '{capability}' is not accepted by the agent"),
        };
    }

    /// <summary>Test hook: a non-production data root for the journal/backups so agent-level
    /// tests never write into %ProgramData%.</summary>
    public static string? DataRootOverride { get; set; }

    /// <summary>Audit 29.11 §4: the base deadline bounds runaway batches, but a batch may
    /// legally contain several restore-point helpers of up to <see cref="HelperBudgetSeconds"/>
    /// each (create point, list + delete shadow, debloat gate, permanent-clean gate). The
    /// deadline therefore grows by one helper budget per helper-bound job - otherwise a
    /// legal "create + delete point" batch was cut off after its first helper while the
    /// parent was still waiting.</summary>
    internal static TimeSpan ComputeBatchDeadline(TimeSpan baseDeadline,
        IEnumerable<(string Cap, string? Payload)> jobs)
    {
        var driverBudget = TimeSpan.Zero;
        var helpers = jobs.Count(j => j.Cap == nameof(WcCapability.CreateRestorePoint)
            || j.Cap == nameof(WcCapability.DeleteRestorePoint)
            || j.Cap == nameof(WcCapability.RemoveBloatware)
            || j.Cap == nameof(WcCapability.ComponentCleanup)
            || (j.Cap == nameof(WcCapability.CleanExecute)
                && Payload<BrokerJobs.CleanExecutePayload>(j.Payload ?? "{}").Mode == "Permanent"));
        if (jobs.Any(j => j.Cap == nameof(WcCapability.InstallDriverUpdates)))
            driverBudget = TimeSpan.FromMinutes(15);
        return baseDeadline + TimeSpan.FromSeconds(HelperBudgetSeconds * helpers) + driverBudget;
    }

    private static ApplyEngine Engine()
    {
        if (_engine is not null) return _engine;
        _engine = new ApplyEngine(DataRootOverride,
            journalMac: JournalMacFactory?.Invoke(),
            restorePointFactory: () => (RestorePointProviderFactory ?? DefaultRestorePointProvider)());
        // Н-2б: degradation must never be silent
        var note = _engine.Journal.Mac.DegradationNote;
        if (note.Length > 0) Trace($"journal MAC degraded: {note}");
        return _engine;
    }

    /// <summary>Test hook: drops the cached engine so a new one is built with the current
    /// factory overrides (static state would otherwise leak across in-process tests).</summary>
    /// <summary>Drops the cached engine so the NEXT job rebuilds it from the current
    /// provider. Needed after the journal key changes (repair) - the old engine still holds
    /// the old, untrusted Mac.</summary>
    private static void ResetEngine() => _engine = null;

    internal static void ResetEngineForTests()
    {
        _engine = null;
        _startupSession = null;
    }

    /// <summary>Audit S1: persisted scans are signed with the SAME machine key as the
    /// journal - the signed plan is the only thing an elevated deletion will trust.</summary>
    private static Journal.JournalMac ScanMac() => Engine().Journal.Mac;

    private static CleanEngine Clean() => _cleanEngine ??= new CleanEngine();

    private static string JobPlan(BrokerJobs.ApplyPayload p)
    {
        var entry = FindEntry(p.EntryId) ?? throw new InvalidOperationException($"entry not found: {p.EntryId}");
        var steps = Engine().Plan(entry);
        var dto = steps.Select(s => new BrokerJobs.PlanStepDto(s.OpType, s.Target, s.Kind.ToString(), s.Reason)).ToArray();
        return JsonSerializer.Serialize(dto);
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    private static BrokerJobs.ApplyResultDto ToDto(ApplyEngine.EntryReport report) => new(
        report.EntryId, report.Applied, report.Skipped, report.NotApplicable, report.Refused,
        report.Irreversible, report.Failed,
        report.BackupFolder, report.RestorePointNote,
        report.Executed.Select(s => new BrokerJobs.PlanStepDto(s.OpType, s.Target, s.Kind.ToString(), s.Reason, s.IsError)).ToArray(),
        report.SessionId);

    private static string JobDefenderRealtime(bool enabled)
    {
        if (!Platform.NativeProcess.IsElevated())
            return JsonSerializer.Serialize(Status.DefenderSwitchResult.OpenWindowsSecurity);
        return JsonSerializer.Serialize(Status.DefenderControl.Change(enabled, CancelRequestedByUser));
    }

    private static string JobApply(BrokerJobs.ApplyPayload p)
    {
        var entry = FindEntry(p.EntryId) ?? throw new InvalidOperationException($"entry not found: {p.EntryId}");
        // H-3: restore point and .reg backup are gates in ExecuteBatch, never payload flags
        var report = Engine().Execute(entry);
        return JsonSerializer.Serialize(ToDto(report) with
        {
            JournalNote = NullIfEmpty(Engine().Journal.Mac.DegradationNote)
        });
    }

    private static string JobApplyBatch(BrokerJobs.ApplyBatchPayload p)
    {
        if (p.EntryIds is not { Length: > 0 }) throw new InvalidOperationException(Loc.Tr("список записей пуст"));
        var entries = p.EntryIds
            .Distinct(StringComparer.Ordinal)
            .Select(id => FindEntry(id) ?? throw new InvalidOperationException($"entry not found: {id}"))
            .ToList();
        var batch = Engine().ExecuteBatch(entries,
            (done, total) => ReportStep(Loc.Tr("применение записей"), done, total), CancelRequestedByUser);
        var dto = new BrokerJobs.ApplyBatchResultDto(batch.SessionId, batch.RestorePointNote, batch.BackupFolder,
            batch.Entries.Select(ToDto).ToArray(), batch.JournalNote, batch.Entries.Count < entries.Count);
        return JsonSerializer.Serialize(dto);
    }

    private static string JobRevertLastSession()
    {
        var engine = Engine();
        return SerializeRevert(engine.RevertSession(engine.Journal.SelectLatestForRevert()));
    }

    /// <summary>Rollback of ONE explicitly chosen session (audit P0-3). The session file
    /// itself is verified strictly inside RevertSession: a corrupt/forged file is refused
    /// there, so choosing an older session never weakens the integrity check.</summary>
    private static string JobRevertSession(BrokerJobs.RevertSessionPayload p)
    {
        if (p.SessionId == Guid.Empty)
            throw new InvalidOperationException(Loc.Tr("не указана сессия для отката"));
        var listing = Engine().Journal.ListSessionsDetailed();
        var target = listing.Sessions.FirstOrDefault(s => s.SessionId == p.SessionId);
        if (target.SessionId == Guid.Empty)
            throw new InvalidOperationException(
                Loc.Tr("выбранная сессия не найдена в журнале (файл удалён, повреждён или не расшифровывается) — откат не выполнен"));
        if (target.EntryCount == 0)
            throw new InvalidOperationException(Loc.Tr("в выбранной сессии нет изменений — откатывать нечего"));
        return SerializeRevert(Engine().RevertSession(p.SessionId));
    }

    private static string SerializeRevert(IEnumerable<Wc.Core.Changes.ChangeSet.RevertItem> items)
    {
        var dto = new BrokerJobs.RevertResultDto(
            items.Select(i => new BrokerJobs.RevertItemDto(i.Target, i.Outcome.ToString(), i.Detail)).ToArray());
        return JsonSerializer.Serialize(dto);
    }

    private static string JobListBloatware()
    {
        var doc = CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps);
        var entries = CatalogStore.Applicable(doc); // M-14: only entries for this build
        var installed = new AppxService().FindInstalled(entries
            .SelectMany(e => e.Payload).Where(o => o.Op == "appx").Select(o => o.Package!));
        var installedNames = installed.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);

        var items = new List<BrokerJobs.BloatwareItemDto>();
        var protectedSkipped = new List<string>();
        foreach (var e in entries)
        {
            var pkg = e.Payload.FirstOrDefault(o => o.Op == "appx")?.Package;
            if (pkg is null) continue;
            if (!installedNames.TryGetValue(pkg, out var app)) continue;
            if (AppxService.IsProtected(pkg)) { protectedSkipped.Add(pkg); continue; }
            items.Add(new BrokerJobs.BloatwareItemDto(e.Id, pkg, CatalogText.Title(e), app.FullName));
        }
        var dto = new BrokerJobs.ListBloatwareResultDto(items.ToArray(), protectedSkipped.ToArray());
        return JsonSerializer.Serialize(dto);
    }

    // Recheck after the restore-point gate and before every package. An in-flight OS request
    // may finish; its receipt survives cancellation of the remaining selections.
    internal static int RunRemovalUntilCancelled(int count, Func<bool> cancelled, Action<int> remove)
    {
        var started = 0;
        for (; started < count && !cancelled(); started++) remove(started);
        return started;
    }

    private static string JobRemoveBloatware(BrokerJobs.RemoveBloatwarePayload p, bool gateAlreadyPassed = false)
    {
        var cs = new Wc.Core.Changes.ChangeSet();
        var appx = new AppxService();
        var steps = new List<BrokerJobs.PlanStepDto>();
        var changes = new List<Wc.Core.Changes.Change>();
        var removed = 0; var refused = 0; var notApplicable = 0; var failed = 0;

        var packageList = new List<string>();
        if (p.Packages is { Length: > 0 })
        {
            // Direct package mode (the real app manager view): whitelist still enforced server-side.
            packageList.AddRange(p.Packages);
        }
        else
        {
            var doc = CatalogStore.LoadEmbedded(EmbeddedCatalog.Apps);
            var wanted = (p.EntryIds ?? []).ToHashSet(StringComparer.Ordinal);
            foreach (var e in CatalogStore.Applicable(doc).Where(e => wanted.Contains(e.Id)))
                packageList.AddRange(e.Payload.Where(o => o.Op == "appx").Select(o => o.Package!));
        }
        if (packageList.Count == 0) throw new InvalidOperationException(Loc.Tr("список пакетов пуст"));

        bool fromSelection = p.Packages is { Length: > 0 };
        if (fromSelection && !Applications.AppRemoval.Bound(p, Platform.UserContext.CurrentProcessSid(), Platform.UserContext.IsRedirected))
            throw new InvalidOperationException(Loc.Tr("Цель удаления не подтверждена. Обновите список приложений."));
        // A2 + tail-5: the restore point is a GATE here too, unless a restore-point job
        // earlier in this batch already passed it; its status travels in the result DTO.
        if (!gateAlreadyPassed)
        {
            var gate = Wc.Core.Safety.RestorePointGate.Check(RestorePointProviderFactory(),
                $"debloat ({packageList.Count} pkg)", Loc.Tr("удаление приложений НЕ выполнено"));
            Trace($"debloat restore point: {gate.Result}");
        }

        var started = RunRemovalUntilCancelled(packageList.Count, CancelRequestedByUser, index =>
        {
            string pkg = packageList[index];
            try
            {
                var change = appx.Remove(cs, pkg, p.Deprovision, fromSelection ? p.ExpectedFullNames![index] : null);
                changes.Add(change);
                if (change.Kind == Wc.Core.Changes.ChangeKind.Irreversible) removed++;
                else if (change.Kind == Wc.Core.Changes.ChangeKind.Refused) refused++;
                else if (change.Kind == Wc.Core.Changes.ChangeKind.NotApplicable) notApplicable++;
                steps.Add(new BrokerJobs.PlanStepDto("appx", change.Target, change.Kind.ToString(), change.Detail));
            }
            catch (Exception ex)
            {
                failed++;
                steps.Add(new BrokerJobs.PlanStepDto("appx", pkg, "Irreversible", ex.Message, true));
            }
        });
        if (started < packageList.Count)
        {
            _batchCancelled = true;
            foreach (var skipped in packageList.Skip(started))
                steps.Add(new BrokerJobs.PlanStepDto("appx", skipped, "Cancelled",
                    Loc.Tr("Отменено: удаление этого приложения не началось.")));
        }
        // item 22 + audit 29.11 §6: a failed deprovision counts in the outcome, decided by
        // the structured Change flag - not by matching a localized substring of the detail
        // (the S13 lesson: substring matching breaks silently when wording changes)
        var deprovisionFailed = changes.Count(c => c.DeprovisionFailed);
        var dto = new BrokerJobs.RemoveBloatwareResultDto(removed, refused, notApplicable, failed,
            steps.ToArray(), gateAlreadyPassed ? Loc.Tr("точка восстановления создана ранее в этом пакете") : null,
            deprovisionFailed);
        return JsonSerializer.Serialize(dto);
    }

    /// <summary>Audit S13: read the structured "created..." outcome instead of matching a
    /// substring that "fresh (existing)" would also hit (it must NOT count as a created
    /// gate - a later destructing job has to re-check the fresh point itself).</summary>
    private static bool GatePassed(string resultJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            var outcome = doc.RootElement.GetProperty("Result").GetString() ?? "";
            return string.Equals(outcome, "created (verified)", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string JobCreateRestorePoint(bool gate)
    {
        if (!gate)
        {
            // Manual requests do not change system policy or remove older copies.
            var rp = Wc.Core.Safety.RestorePointGate.CreateManual(RestorePointProviderFactory(),
                "OptiBox: manual restore point");
            return JsonSerializer.Serialize(new BrokerJobs.RestorePointResultDto(rp.Result.ToString(), rp.Detail));
        }

        // A2: destructive batch follows - the point is a gate and its refusal stops it
        var outcome = Wc.Core.Safety.RestorePointGate.Check(RestorePointProviderFactory(),
            "maintenance", Loc.Tr("удаления НЕ выполнены"));
        return JsonSerializer.Serialize(new BrokerJobs.RestorePointResultDto(outcome.Result, outcome.Note));
    }

    /// <summary>P1-4: the UI's restore-point list. Read-only; System Restore can also be
    /// off entirely, which is an honest "0 points" answer, not an error.</summary>
    private static string JobListRestorePoints()
    {
        var points = DescribePoints(RestorePointProviderFactory());
        var detail = points.Length == 0
            ? Loc.Tr("точек восстановления нет (защита системы выключена или точки ещё не создавались)")
            : Loc.Tr($"точек восстановления: {points.Length}");
        return JsonSerializer.Serialize(new BrokerJobs.RestorePointsResultDto("list", true, detail, points));
    }

    // Listing is read-only. No caller (including older UIs) may infer which VSS copy
    // belongs to a restore point. Refuse before consulting or mutating any provider.
    private static string JobDeleteRestorePoint(BrokerJobs.DeleteRestorePointPayload _) =>
        JsonSerializer.Serialize(new BrokerJobs.RestorePointsResultDto("delete", false,
            Loc.Tr("Удаление точек восстановления отключено: принадлежность копии не подтверждена."), []));

    // ---------------- P1-6: journal integrity + repair ----------------

    /// <summary>P1-6 test seams: where the machine key and the session index live. Production
    /// = ProgramData (see <see cref="Journal.JournalMac"/>); tests point them at a temp folder.</summary>
    public static string? JournalKeyPathOverride { get; set; }
    public static string? JournalIndexPathOverride { get; set; }

    private static string JournalKeyPath => JournalKeyPathOverride ?? Journal.JournalMac.MachineKeyPath;
    private static string JournalIndexPath => JournalIndexPathOverride ?? Journal.JournalMac.SessionIndexPath;
    private static string JournalDir => WcPaths.JournalDir(DataRootOverride);

    private static string JobJournalIntegrity()
    {
        var integrity = Journal.JournalRepair.Inspect(JournalKeyPath, JournalDir);
        Trace($"journal integrity: {integrity.State}, sessions {integrity.Sessions}, need repair {integrity.NeedsRepair}");
        return JsonSerializer.Serialize(ToIntegrityDto(integrity));
    }

    private static BrokerJobs.JournalIntegrityDto ToIntegrityDto(Journal.JournalIntegrity i) =>
        new(i.State, i.NeedsRepair, i.Detail, i.Sessions, i.QuarantineFolders);

    /// <summary>P1-6: quarantine an untrusted key/index/sessions, then build a FRESH integrity
    /// provider so the new epoch is signed by a new key. Nothing is deleted and no signature
    /// is ever forged - the old, untrusted sessions simply stop being usable.</summary>
    private static string JobRepairJournal()
    {
        var before = Journal.JournalRepair.Inspect(JournalKeyPath, JournalDir);
        var outcome = Journal.JournalRepair.Repair(JournalKeyPath, JournalDir, JournalIndexPath, DateTime.UtcNow);
        var after = outcome.Integrity;
        var keyState = "";
        var detail = outcome.Detail;

        if (outcome.Repaired)
        {
            // the cached engine still holds the OLD provider - drop it, so the next job (and
            // this probe) sees the fresh key
            ResetEngine();
            _startupSession = null;
            Journal.JournalMac mac;
            try
            {
                mac = JournalMacFactory?.Invoke() ?? Journal.JournalMac.Machine();
                keyState = mac.State.ToString();
                if (!mac.CanSign)
                    detail += Loc.Tr(" Новый ключ создать не удалось (") + mac.DegradationNote + ").";
            }
            catch (Exception ex)
            {
                mac = null!;
                keyState = "error";
                detail += Loc.Tr(" Новый ключ создать не удалось: ") + ex.Message + ".";
            }
            after = Journal.JournalRepair.Inspect(JournalKeyPath, JournalDir);
            Trace($"journal repaired: {detail} new key state {keyState}, after {after.State}");
        }

        var repaired = outcome.Repaired && keyState == nameof(Journal.JournalMac.MacState.Ready) && !after.NeedsRepair;
        return JsonSerializer.Serialize(new BrokerJobs.RepairJournalResultDto(repaired, detail,
            ToIntegrityDto(before), ToIntegrityDto(after), keyState, outcome.QuarantineFolder, outcome.MovedSessions));
    }

    private static BrokerJobs.RestorePointDto[] DescribePoints(Wc.Core.Safety.IRestorePointProvider provider) =>
        provider.ListPoints()
            .OrderByDescending(x => x.CreatedUtc)
            .Select(x => new BrokerJobs.RestorePointDto(x.SequenceNumber, x.CreatedUtc,
                Wc.Core.Safety.RestorePointOwnership.IsOwn(x.Description), x.Description))
            .ToArray();

    private static string JobEmptyRecycleBin()
    {
        if (Platform.UserContext.IsRedirected)
            throw new InvalidOperationException(Loc.Tr("Корзина другой учётной записи недоступна. Используйте обычную очистку без повышения прав."));
        var ok = SafeDeleter.EmptyRecycleBin();
        var dto = new BrokerJobs.SimpleResultDto(ok, ok ? Loc.Tr("корзина очищена на всех дисках") : Loc.Tr("очистка не удалась"));
        return JsonSerializer.Serialize(dto);
    }

    private static string JobFlushDns()
    {
        var ipconfig = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
        var res = Platform.ProcessProbe.RunWithExit(ipconfig, ["/flushdns"], 30_000);
        if (res is null)
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("ipconfig не завершился за 30 с")));
        var dto = new BrokerJobs.SimpleResultDto(res.Value.ExitCode == 0,
            res.Value.ExitCode == 0 ? Loc.Tr("кэш DNS очищен") : Loc.Tr($"ipconfig вернул код {res.Value.ExitCode}"));
        return JsonSerializer.Serialize(dto);
    }

    private static string JobComponentCleanup()
    {
        var dismPath = Path.Combine(Environment.SystemDirectory, "dism.exe");
        if (!File.Exists(dismPath))
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("dism.exe не найден в System32")));

        if (CancelRequestedByUser())
        {
            _batchCancelled = true;
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Операция отменена до запуска заданий.")));
        }
        var running = Process.GetProcessesByName("dism");
        try
        {
            if (running.Length > 0)
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false,
                    Loc.Tr("DISM уже выполняется. Дождитесь завершения перед повтором.")));
        }
        finally { foreach (var other in running) other.Dispose(); }

        ReportStep(Loc.Tr("сжатие хранилища WinSxS (DISM)"), 0, 1);
        var psi = new ProcessStartInfo
        {
            FileName = dismPath,
            Arguments = "/Online /Cleanup-Image /StartComponentCleanup /Quiet",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        var timer = Stopwatch.StartNew();
        bool cancellationShown = false;
        while (!proc.WaitForExit(500))
        {
            if (CancelRequestedByUser() && !cancellationShown)
            {
                _batchCancelled = true;
                cancellationShown = true;
                ReportStep(Loc.Tr("DISM завершает начатый этап; следующие задания отменены."), 0, 1);
            }
            if (timer.Elapsed >= TimeSpan.FromMinutes(4))
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false,
                    Loc.Tr("Итог DISM не подтверждён: Windows может ещё выполнять очистку. Не запускайте её повторно.")));
        }
        try { Task.WaitAll([outTask, errTask], 2000); } catch { }
        ReportStep(Loc.Tr("сжатие хранилища WinSxS (DISM)"), 1, 1);
        var ok = proc.ExitCode is 0 or 3010; // 3010 = success, reboot recommended
        var msg = proc.ExitCode switch
        {
            0 => Loc.Tr("хранилище компонентов Windows (WinSxS) очищено"),
            3010 => Loc.Tr("хранилище компонентов Windows (WinSxS) очищено (требуется перезагрузка)"),
            _ => Loc.Tr($"DISM вернул код {proc.ExitCode}"),
        };
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, msg));
    }

    /// <summary>Audit S2: one journal session covers all startup toggles of this agent
    /// batch, so "revert last session" undoes the whole click like it does for catalog
    /// applies. Created lazily: a toggle that changes nothing leaves no empty session.</summary>
    private static Guid EnsureStartupSession() =>
        _startupSession ??= Engine().Journal.StartSession();

    private static string JobSetStartupEntry(BrokerJobs.SetStartupPayload p)
    {
        // Only known StartupApproved keys and existing entries are writable.
        if (!StartupService.IsAllowedToggleTarget(p.ApprovedPath, p.ValueName, out var reason))
            throw new InvalidOperationException(Loc.Tr($"отказано: {reason}"));

        // Journal-first registry write of the StartupApproved value: enable/disable
        // NEVER deletes the command, and revert restores the exact prior bytes.
        var value = StartupService.ApprovedValueBase64(p.Enable);
        var live = RegistryService.ReadValue(p.ApprovedPath, p.ValueName);
        // Audit S4: "already in the requested state" is bit0 (0 = enabled) and a missing
        // approved value means enabled. The timestamp of a disabled blob is not state, so
        // toggling to the same state twice must be a no-op - no session, no journal entry.
        var isEnabled = StartupService.IsEnabledByApproval(live?.Raw);
        if (isEnabled == p.Enable)
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(true,
                Loc.Tr($"{p.ValueName}: уже {(p.Enable ? Loc.Tr("включено") : Loc.Tr("отключено"))}")));

        EnsureStartupSession();
        var cs = new Wc.Core.Changes.ChangeSet();
        var change = new RegistryService(Engine().Journal)
            .Write(cs, p.ApprovedPath, p.ValueName, RegistryValueKind.Binary, value);
        if (change.Kind == Wc.Core.Changes.ChangeKind.Refused)
            throw new InvalidOperationException(Loc.Tr($"отказано: {change.Detail}"));
        var dto = new BrokerJobs.SimpleResultDto(true, Loc.Tr($"{p.ValueName}: {(p.Enable ? Loc.Tr("включено") : Loc.Tr("отключено"))} ({change.Detail})"));
        return JsonSerializer.Serialize(dto);
    }

    private sealed class LazySessionSink : Wc.Core.Journal.IJournalSink
    {
        public string RecordPending(string opType, string target, string beforeJson, string intent, string? intendedAfterJson = null)
        {
            EnsureStartupSession();
            return Engine().Journal.RecordPending(opType, target, beforeJson, intent, intendedAfterJson);
        }

        public void Complete(string entryId, string? afterJson, string status) =>
            Engine().Journal.Complete(entryId, afterJson, status);
    }

    private static string JobSetDns(BrokerJobs.SetDnsPayload p)
    {
        var change = Wc.Core.Network.DnsService.Apply(new LazySessionSink(), p.InterfaceId, p.PresetId);
        var ok = change.Kind is Wc.Core.Changes.ChangeKind.Change or Wc.Core.Changes.ChangeKind.Skip;
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail));
    }

    private static string JobEditHosts(BrokerJobs.EditHostsPayload p)
    {
        if (!Enum.TryParse<Wc.Core.Network.HostsActionKind>(p.Action, ignoreCase: false, out var kind))
            throw new InvalidOperationException($"Unsupported hosts action: {p.Action}");
        var req = new Wc.Core.Network.HostsActionRequest(kind, p.Ip, p.Hostname, p.LineNumber);
        var change = Wc.Core.Network.HostsService.Apply(new LazySessionSink(), req);
        var ok = change.Kind is Wc.Core.Changes.ChangeKind.Change or Wc.Core.Changes.ChangeKind.Skip;
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail));
    }

    private static string JobSetStartupTask(BrokerJobs.SetStartupTaskPayload p)
    {
        if (TaskManager.IsProtectedStartupTaskPath(p.TaskPath))
            throw new InvalidOperationException(Loc.Tr("отказано: системные или некорректные задачи Планировщика здесь защищены от изменения"));

        var cs = new Wc.Core.Changes.ChangeSet();
        var change = new TaskManager(new LazySessionSink()).SetState(cs, p.TaskPath, p.Enable);
        if (change.Kind == Wc.Core.Changes.ChangeKind.Refused)
            throw new InvalidOperationException(Loc.Tr($"отказано: {change.Detail}"));
        var ok = change.Kind is Wc.Core.Changes.ChangeKind.Change or Wc.Core.Changes.ChangeKind.Skip;
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok,
            Loc.Tr($"{p.TaskPath}: {(p.Enable ? Loc.Tr("включено") : Loc.Tr("отключено"))} ({change.Detail})")));
    }

    private static string JobApplyCustomizations(BrokerJobs.ApplyCustomizePayload p)
    {
        if (p.Items is not { Length: > 0 })
            return JsonSerializer.Serialize(new BrokerJobs.ApplyCustomizeResultDto(0, 0, 0, 0, []));

        if (!Engine().Journal.Mac.CanSign || !Engine().Journal.Mac.CanVerify)
            throw new InvalidOperationException(BrokerJobs.JournalBlockedError);

        var (changes, scope) = Wc.Core.Customize.CustomizeService.Apply(
            new LazySessionSink(),
            p.Items.Select(x => (x.Id, x.Enable)).ToArray());

        var applied = changes.Changes.Count(c => c.Kind == Wc.Core.Changes.ChangeKind.Change);
        var skipped = changes.Changes.Count(c => c.Kind == Wc.Core.Changes.ChangeKind.Skip);
        var refused = changes.Changes.Count(c => c.Kind is Wc.Core.Changes.ChangeKind.Refused or Wc.Core.Changes.ChangeKind.NotApplicable);
        var details = changes.Changes.Select(c => $"[{c.Kind}] {c.Target} — {c.Detail}").ToArray();
        return JsonSerializer.Serialize(new BrokerJobs.ApplyCustomizeResultDto(applied, skipped, refused, (int)scope, details));
    }

    private static string JobWslUpdate()
    {
        var outcome = Platform.WslService.Update();
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(outcome.Ok, outcome.Detail));
    }

    private static string JobForceEjectDrive(BrokerJobs.ForceEjectPayload p)
    {
        Platform.UsbDeviceIdentity? expected = p.Expected is null
            ? null
            : new Platform.UsbDeviceIdentity(
                p.Expected.PhysicalDiskNumber,
                p.Expected.DeviceInstanceId,
                p.Expected.SerialNumber,
                p.Expected.ModelName,
                p.Expected.ExpectedVolumes,
                p.Expected.ExpectedVolumeGuids);
        var outcome = Platform.UsbDriveService.ForceEjectDrive(p.DriveLetter, expected);
        var locks = outcome.BlockingProcesses
            .Select(x => new BrokerJobs.ForceEjectLockDto(x.Pid, x.StartTimeUtc, x.ProcessName, x.Detail, x.CanTerminate))
            .ToArray();
        return JsonSerializer.Serialize(new BrokerJobs.ForceEjectResultDto(
            outcome.Ok, outcome.Flushed, outcome.Dismounted, outcome.DeviceEjected, outcome.Detail, locks, outcome.PartialDismount));
    }

    private static List<CleanRule> SelectRules(string[]? ruleIds)
    {
        var all = CleanRuleStore.LoadEmbedded().Entries;
        if (ruleIds is not { Length: > 0 }) return all;
        var wanted = ruleIds.ToHashSet(StringComparer.Ordinal);
        return all.Where(r => wanted.Contains(r.Id)).ToList();
    }

    private static string ScansDir => CleanScansDirOverride
        ?? Wc.Core.WcPaths.CleanScansDir();

    // ---------------- P1-5: progress + cancel ----------------

    /// <summary>Publishes the state the UI polls. Never throws and never blocks a job.</summary>
    private static void ReportProgress()
    {
        var state = new ProgressState(_progressTotal, _progressDone, _progressCap,
            _progressPhase, _progressStepDone, _progressStepTotal, _batchCancelled, DateTime.UtcNow);
        var sink = _pipeProgressSink;
        if (sink is not null)
        {
            try { sink(state); } catch { /* best-effort */ }
            return;
        }
        if (_progressDir is null) return;
        ProgressFile.Write(_progressDir, state);
    }

    /// <summary>Phase/units of the long job in flight ("удаление файлов: 400 из 2000").</summary>
    private static void ReportStep(string phase, int done, int total)
    {
        _progressPhase = phase;
        _progressStepDone = done;
        _progressStepTotal = total;
        ReportProgress();
    }

    /// <summary>The UI's ОТМЕНА button. Checked between jobs, entries, rules, files and
    /// recycle chunks - never mid-write, so a cancel cannot leave a half-applied entry.</summary>
    private static bool CancelRequestedByUser() =>
        _pipeCancelRequested || (_progressDir is not null && ProgressFile.CancelRequested(_progressDir));

    private static string JobCleanAnalyze(BrokerJobs.CleanAnalyzePayload p)
    {
        _lastScan = null; // a failed scan cannot leave an older executable plan behind
        var scan = Clean().Analyze(SelectRules(p.RuleIds), p.Exclusions,
            (done, total) => ReportStep(Loc.Tr("сканирование мусора"), done, total), CancelRequestedByUser);
        if (!scan.Cancelled)
        {
            _lastScan = scan;
            PersistScan(scan);
        }
        var dto = new BrokerJobs.CleanAnalyzeResultDto(
            scan.TotalBytes, scan.Items.Count, scan.Truncated,
            scan.MissingPaths.ToArray(),
            CleanPlanView.BuildPreviewSlice(scan.Items).Select(i => new BrokerJobs.CleanItemDto(i.Id, i.RuleId, i.RuleTitle, i.Path, i.Bytes, i.LastWriteUtc)).ToArray(),
            scan.Items.GroupBy(i => (i.RuleId, i.RuleTitle))
                .Select(g => new BrokerJobs.RuleTotalDto(g.Key.RuleId, g.Key.RuleTitle, g.Count(), g.Sum(i => i.Bytes)))
                .OrderByDescending(t => t.Bytes).ToArray(),
            scan.SkippedRules.Select(s => $"{s.Title} — {s.Reason}").ToArray(),
            scan.SessionId,
            scan.RejectedPaths.ToArray(), // A5: rejections are visible, never silent
            scan.Cancelled);
        return JsonSerializer.Serialize(dto);
    }

    /// <summary>A4: persists the scan so the UI can execute exactly the plan it saw,
    /// even in a later agent process. Audit S1: the file is SIGNED with the journal machine
    /// key - it lives in the user's profile, and without a MAC a same-user process could
    /// rewrite the item paths and have the elevated agent delete arbitrary files. The
    /// CleanEngine additionally re-checks every path against its own rule root.</summary>
    private static void PersistScan(CleanScan scan)
    {
        try
        {
            var dir = ScansDir;
            Platform.SafeFileOps.EnsureSafeDirectory(dir);
            ScanPlanCrypto.CleanupExpired(dir, DateTime.UtcNow, ScanPlanCrypto.PlanLifetime);
            var path = Path.Combine(dir, $"{scan.SessionId:N}.scan.json");
            var mac = ScanMac();
            var envelope = ScanPlanCrypto.Encrypt(scan, mac);
            if (envelope is null)
            {
                Trace($"scan not persisted: no integrity key ({mac.DegradationNote})");
                return;
            }
            Platform.SafeFileOps.WriteAllBytesNoFollow(path, envelope);
            // keep only the newest 3 scans
            var olds = Directory.EnumerateFiles(dir, "*.scan.json")
                .Where(f => !Platform.SafeFileOps.IsReparsePoint(f))
                .Select(f => (File: f, Time: File.GetLastWriteTimeUtc(f)))
                .OrderByDescending(x => x.Time).Skip(3);
            foreach (var o in olds) { try { File.Delete(o.File); } catch { /* best effort */ } }
        }
        catch { /* best effort: without a persisted scan the UI falls back to the session-bound flow */ }
    }

    /// <summary>Audit S1 + P2-1b: only an AES-GCM encrypted &amp; authenticated plan is accepted.
    /// Missing file = "not found"; legacy plaintext / forged / broken = honest tamper reason.</summary>
    private static CleanScan? LoadScan(Guid sessionId, out string? tamperReason)
    {
        tamperReason = null;
        var path = Path.Combine(ScansDir, $"{sessionId:N}.scan.json");
        if (!File.Exists(path)) return null;
        if (Platform.SafeFileOps.IsReparsePoint(path))
        {
            tamperReason = Loc.Tr("план очистки является ссылкой (отклонено) — выполните СКАНИРОВАНИЕ заново");
            return null;
        }
        try
        {
            var mac = ScanMac();
            var bytes = File.ReadAllBytes(path);
            var targetSid = TargetUserSid();
            var scan = ScanPlanCrypto.Decrypt(bytes, mac, sessionId, targetSid, out tamperReason);
            if (scan is null) return null;
            if (!IsCurrentPlan(scan, sessionId, targetSid, DateTime.UtcNow))
            {
                tamperReason = Loc.Tr("План очистки устарел или не соответствует подтверждённой сессии. Повторите проверку.");
                return null;
            }
            return scan;
        }
        catch (Exception ex)
        {
            tamperReason = Loc.Tr($"план очистки не читается ({ex.GetType().Name}) — выполните СКАНИРОВАНИЕ заново");
            return null;
        }
    }

    private static string TargetUserSid() =>
        Platform.UserContext.TargetSid ?? Platform.UserContext.CurrentProcessSid();

    internal static bool IsCurrentPlan(CleanScan? scan, Guid requested, string targetSid, DateTime nowUtc) =>
        scan is { Cancelled: false } && requested != Guid.Empty && requested == scan.SessionId &&
        !string.IsNullOrWhiteSpace(targetSid) &&
        string.Equals(scan.TargetUserSid, targetSid, StringComparison.Ordinal) &&
        scan.StartedUtc <= nowUtc && nowUtc - scan.StartedUtc <= TimeSpan.FromMinutes(30);

    private static string JobCleanExecute(BrokerJobs.CleanExecutePayload p, bool gateAlreadyPassed = false)
    {
        var active = _lastScan;
        _lastScan = null; // an in-process plan can be consumed only once
        if (p.Mode is not ("Permanent" or "Recycle"))
            throw new InvalidOperationException(Loc.Tr("Неизвестный режим очистки."));
        if (p.Mode == "Recycle" && Platform.UserContext.IsRedirected)
            throw new InvalidOperationException(Loc.Tr("Корзина другой учётной записи недоступна. Используйте обычную очистку без повышения прав."));

        CleanScan scan;
        if (p.ScanSessionId != default)
        {
            scan = LoadScan(p.ScanSessionId, out var tamperReason)
                ?? throw new InvalidOperationException(
                    tamperReason
                    ?? Loc.Tr("план очистки не найден - выполните СКАНИРОВАНИЕ заново (план устарел или не сохранён)"));
        }
        else
        {
            scan = active ?? throw new InvalidOperationException(Loc.Tr("нет активной сессии сканирования в агенте"));
            if (!IsCurrentPlan(scan, scan.SessionId, TargetUserSid(), DateTime.UtcNow))
                throw new InvalidOperationException(Loc.Tr("План очистки устарел. Повторите проверку."));
        }
        var mode = p.Mode == "Permanent" ? DeleteMode.Permanent : DeleteMode.Recycle;
        string? cleanNote = null;
        if (mode == DeleteMode.Permanent && !gateAlreadyPassed)
            cleanNote = Wc.Core.Safety.RestorePointGate.Check(RestorePointProviderFactory(),
                "permanent clean", Loc.Tr("удаления НЕ выполнены")).Note;
        var wanted = p.RuleIds.ToHashSet(StringComparer.Ordinal);
        var ids = scan.Items.Where(i => wanted.Contains(i.RuleId)).Select(i => i.Id).ToList();
        // item 4: batch progress is at least visible in the agent trace (UI streaming
        // would require a protocol change - deferred)
        var engine = Clean();
        engine.Deleter.IncludeFullPathsInAudit = p.IncludeFullPathsInAudit;
        var receipt = engine.Clean(scan, SelectRules(p.RuleIds), ids, mode, exclusions: p.Exclusions,
            progress: (done, total) =>
            {
                Trace($"clean progress: {done}/{total} files");
                ReportStep(Loc.Tr("удаление файлов"), done, total);
            },
            cancelled: CancelRequestedByUser);
        if (p.ScanSessionId != default)
        {
            var scanPath = Path.Combine(ScansDir, $"{p.ScanSessionId:N}.scan.json");
            try
            {
                if (!Platform.SafeFileOps.IsReparsePoint(scanPath))
                    File.Delete(scanPath);
            }
            catch { /* best effort: the plan is consumed */ }
        }
        var dto = new BrokerJobs.CleanExecuteResultDto(
            receipt.FreedBytes,
            receipt.Items.Count(i => i.Outcome is CleanOutcome.DeletedRecycled or CleanOutcome.DeletedPermanent),
            receipt.Items.Count(i => i.Outcome is CleanOutcome.SkippedChanged or CleanOutcome.SkippedLocked
                or CleanOutcome.SkippedDenied or CleanOutcome.SkippedRunning or CleanOutcome.SkippedExcluded
                or CleanOutcome.SkippedUnsafe or CleanOutcome.SkippedCancelled
                or CleanOutcome.NotInSession or CleanOutcome.Missing),
            receipt.Items.Count(i => i.Outcome == CleanOutcome.Failed),
            receipt.Items
                .OrderBy(i => i.Outcome is CleanOutcome.DeletedRecycled or CleanOutcome.DeletedPermanent ? 1 : 0)
                .Take(500)
                .Select(i => new BrokerJobs.CleanReceiptItemDto(i.Outcome.ToString(), i.Path, i.Bytes, i.Detail)).ToArray(),
            cleanNote, // item 11: the restore-point gate result, visible in the UI
            receipt.Items.Count(i => i.Outcome == CleanOutcome.SkippedCancelled),
            receipt.RecycledBytes,
            receipt.ObservedFreeSpaceDeltaBytes,
            receipt.AuditSkippedCount,
            receipt.AuditWriteFailures);
        return JsonSerializer.Serialize(dto);
    }

    private static CatalogEntry? FindEntry(string entryId)
    {
        if (Status.DefenderControl.IsLegacyEntry(entryId)) return null;
        // M-14: the agent side enforces the same build-applicability filter as the UI -
        // an entry outside this Windows build is simply not executable.
        foreach (var name in new[] { EmbeddedCatalog.Privacy, EmbeddedCatalog.Apps })
        {
            var entry = CatalogStore.Applicable(CatalogStore.LoadEmbedded(name))
                .FirstOrDefault(e => e.Id == entryId);
            if (entry is not null) return entry;
        }
        return null;
    }

    private static void Trace(string msg)
    {
        // M-1: diagnostics belong to the program's data folder, not the shared %TEMP%
        // where a local process can pre-create or swap the log file.
        var file = TraceFilePath ?? ResolveTracePath();
        if (file is null) return; // item 7: no safe trace target - diagnostics are dropped
        try { Platform.SafeFileOps.AppendLineRotated(file, $"{DateTime.Now:HH:mm:ss.fff} AGENT: {msg}"); } catch { /* best-effort */ }
    }

    /// <summary>Overridable for tests; null = the program's data Logs folder.</summary>
    public static string? TraceFilePath { get; set; }

    private static string? _resolvedTracePath;
    private static string? ResolveTracePath()
    {
        if (_resolvedTracePath is { } cached) return cached;
        string path;
        try
        {
            // the agent's own process profile (NOT UserContext - diagnostics follow the
            // elevated account, not the redirected caller's profile)
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            path = Path.Combine(local, "OptiBox", "Logs", "agent.log");
            Platform.SafeFileOps.EnsureSafeDirectory(Path.GetDirectoryName(path)!);
        }
        catch
        {
            // item 7: the fallback NEVER uses a predictable shared-Temp name; a random
            // file with an admin-only DACL (the agent is elevated) or no trace at all
            try
            {
                path = Path.Combine(Path.GetTempPath(), "wc-agent-" + Guid.NewGuid().ToString("N") + ".log");
                Platform.SafeFileOps.WriteAllBytesNoFollow(path, []);
                Journal.JournalMac.HardenAcl(path);
            }
            catch
            {
                return null; // signal: nowhere to trace
            }
        }
        _resolvedTracePath = path;
        return path;
    }
}
