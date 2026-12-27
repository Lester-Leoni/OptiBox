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

    /// <summary>AUD-11: the legacy file-based --session protocol is test-host only. The shipped
    /// OptiBox.exe refuses it in every context (including non-elevated runs); Wc.Agent.exe and
    /// in-process test hosts keep it for protocol tests.</summary>
    public static bool LegacySessionFileModeAllowed { get; set; } =
        !string.Equals(System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name, "OptiBox",
            StringComparison.OrdinalIgnoreCase);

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
    private static DateTime _batchDeadlineUtc;
    private static bool _jobTimedOut;
    private static readonly object _batchCtsGate = new();
    private static CancellationTokenSource? _batchCts;

    private static CancellationToken BatchProcessToken
    {
        get { lock (_batchCtsGate) return _batchCts?.Token ?? CancellationToken.None; }
    }

    private static void CancelBatchProcesses()
    {
        lock (_batchCtsGate) { try { _batchCts?.Cancel(); } catch (ObjectDisposedException) { } }
    }

    private static void DisposeBatchCts()
    {
        lock (_batchCtsGate)
        {
            try { _batchCts?.Cancel(); } catch { }
            _batchCts?.Dispose();
            _batchCts = null;
        }
    }

    internal static TimeSpan RemainingWorkerTimeout(TimeSpan preferred)
    {
        if (_batchDeadlineUtc == default) return preferred;
        var remaining = _batchDeadlineUtc - DateTime.UtcNow - TimeSpan.FromSeconds(15);
        if (remaining < TimeSpan.FromSeconds(1)) return TimeSpan.Zero;
        return remaining < preferred ? remaining : preferred;
    }

    private static bool DeadlineExceeded() =>
        _batchDeadlineUtc != default && DateTime.UtcNow > _batchDeadlineUtc;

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
        var pipeFinishingNormally = 0;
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
            if (fileMode && (!LegacySessionFileModeAllowed || CallerBindingRequired()))
            {
                Trace("legacy --session file mode is refused in production agent");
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
                            {
                                _pipeCancelRequested = true;
                                CancelBatchProcesses();
                            }
                            else if (string.Equals(frame.Type, "ack", StringComparison.Ordinal))
                            {
                                Volatile.Write(ref pipeFinishingNormally, 1);
                                ackReceived.TrySetResult(true);
                                break;
                            }
                        }
                        // Unexpected EOF (UI closed/crashed) must stop running jobs — an
                        // elevated agent cannot be killed from the non-elevated UI.
                        if (Volatile.Read(ref pipeFinishingNormally) == 0 && !ct.IsCancellationRequested)
                        {
                            _pipeCancelRequested = true;
                            CancelBatchProcesses();
                        }
                    }
                    catch
                    {
                        if (!ct.IsCancellationRequested && Volatile.Read(ref pipeFinishingNormally) == 0)
                        {
                            _pipeCancelRequested = true;
                            CancelBatchProcesses();
                        }
                    }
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
            _batchDeadlineUtc = batchStart + batchDeadline;
            lock (_batchCtsGate)
            {
                _batchCts?.Dispose();
                _batchCts = new CancellationTokenSource(batchDeadline);
            }
            _jobTimedOut = false;

            // round-4 item 1: the journal key state is checked ONCE at batch entry. When
            // the key is Tampered or Keyless (unreadable/not created), EVERY destructive job
            // in the batch (AppX removal, permanent clean, catalog applies, startup toggles,
            // recycle-bin emptying) is refused BEFORE any mutation - not just the ApplyEngine path.
            var destructiveKnown = false;
            var journalBlocked = false;
            var journalBlockedState = Journal.JournalMac.MacState.Ready;
            bool JournalBlocked()
            {
                if (!destructiveKnown)
                {
                    journalBlockedState = Engine().Journal.Mac.State;
                    // Display is the non-elevated UI/dev context: it never reaches a production
                    // elevated batch. Production elevated states are Ready, Keyless and Tampered.
                    journalBlocked = journalBlockedState is Journal.JournalMac.MacState.Tampered
                        or Journal.JournalMac.MacState.Keyless;
                    destructiveKnown = true;
                    if (journalBlocked)
                        Trace($"journal key {journalBlockedState} - non-read-only jobs are refused at batch entry");
                }
                return journalBlocked;
            }
            foreach (var job in jobs)
            {
                if (WcCapabilityPolicy.IsBlockedWhenJournalTampered(job.Cap) && JournalBlocked())
                {
                    allOk = false;
                    Trace($"job {job.Cap} refused: journal key {journalBlockedState}");
                    results.Add(new ResultItem(false, null, Loc.Tr(journalBlockedState == Journal.JournalMac.MacState.Tampered
                        ? BrokerJobs.JournalBlockedError
                        : BrokerJobs.JournalUnavailableError)));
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
                _jobTimedOut = false;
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
                    var timedOutInJob = _jobTimedOut;
                    _jobTimedOut = false;
                    var (domainOk, domainDetail) = timedOutInJob
                        ? (false, (string?)Loc.Tr("задание остановлено по таймауту агента; частичные результаты сохранены"))
                        : EvaluateDomainResult(job.Cap, result);
                    var jobOk = domainOk && !timedOutInJob;
                    if (!jobOk) allOk = false;
                    results.Add(new ResultItem(jobOk, result, jobOk ? null : domainDetail ?? Loc.Tr("задание завершилось с доменной ошибкой")));
                    Trace($"job {job.Cap} {(jobOk ? "done" : timedOutInJob ? "timed out (partial result kept)" : "domain failure (receipt kept)")} ({result.Length} chars)");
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
                Volatile.Write(ref pipeFinishingNormally, 1);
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
            Volatile.Write(ref pipeFinishingNormally, 1);
            DisposeBatchCts();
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
            nameof(WcCapability.JournalIntegrity) => JobJournalIntegrity(
                string.IsNullOrWhiteSpace(payload) ? new BrokerJobs.JournalIntegrityVerifyPayload()
                    : Payload<BrokerJobs.JournalIntegrityVerifyPayload>(payload)),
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
            nameof(WcCapability.ExportDrivers) or nameof(WcCapability.DeleteDriverPackage)
                or nameof(WcCapability.RestoreDriverPackage) =>
                JobDriverMaintenance(Payload<BrokerJobs.DriverMaintenancePayload>(payload), capability),
            nameof(WcCapability.RunOsRepair) => JobOsRepair(Payload<BrokerJobs.OsRepairPayload>(payload)),
            nameof(WcCapability.SetPowerPlan) => JobSetPowerPlan(Payload<BrokerJobs.SetPowerPlanPayload>(payload)),
            nameof(WcCapability.SetServiceStartup) => JobSetServiceStartup(Payload<BrokerJobs.SetServiceStartupPayload>(payload)),
            nameof(WcCapability.InstallWindowsUpdates) => JobInstallWindowsUpdates(Payload<BrokerJobs.InstallWindowsUpdatesPayload>(payload)),
            nameof(WcCapability.ConfigureWindowsUpdate) => JobConfigureWindowsUpdate(Payload<BrokerJobs.ConfigureWindowsUpdatePayload>(payload)),
            nameof(WcCapability.SecureWipe) => JobSecureWipe(Payload<BrokerJobs.SecureWipePayload>(payload)),
            nameof(WcCapability.ManageOptionalFeatures) => JobManageOptionalFeature(Payload<BrokerJobs.OptionalFeaturePayload>(payload)),
            nameof(WcCapability.ApplyContextMenu) => JobApplyContextMenu(Payload<BrokerJobs.ContextMenuPayload>(payload)),
            nameof(WcCapability.SetUserPath) => JobSetUserPath(Payload<BrokerJobs.UserPathPayload>(payload)),
            nameof(WcCapability.SetDoh) => JobSetDoh(Payload<BrokerJobs.SetDohPayload>(payload)),
            nameof(WcCapability.ResetNetwork) => JobResetNetwork(Payload<BrokerJobs.ResetNetworkPayload>(payload)),
            nameof(WcCapability.ReadOptionalFeatures) => JsonSerializer.Serialize(Systems.OptionalFeaturesService.Read()),
            nameof(WcCapability.RunSysprep) => JobRunSysprep(),
            nameof(WcCapability.InstallDriverUpdates) => JobInstallDriverUpdates(Payload<Wc.Core.Updates.DriverSelection[]>(payload)),
            nameof(WcCapability.RelocateUserFolder) => JobRelocateUserFolder(Payload<BrokerJobs.RelocateFolderPayload>(payload)),
            nameof(WcCapability.SetDesktopWallpaper) => JobSetDesktopWallpaper(Payload<BrokerJobs.SetWallpaperPayload>(payload)),
            _ => throw new InvalidOperationException($"capability '{capability}' is not accepted by the agent"),
        };
    }

    private static readonly HashSet<string> SimpleResultCapabilities = new(StringComparer.Ordinal)
    {
        nameof(WcCapability.SetStartupEntry), nameof(WcCapability.EmptyRecycleBin), nameof(WcCapability.FlushDns),
        nameof(WcCapability.ComponentCleanup), nameof(WcCapability.SetDns), nameof(WcCapability.EditHosts),
        nameof(WcCapability.SetStartupTask), nameof(WcCapability.SetPowerPlan), nameof(WcCapability.SetServiceStartup),
        nameof(WcCapability.ConfigureWindowsUpdate), nameof(WcCapability.ManageOptionalFeatures),
        nameof(WcCapability.ApplyContextMenu), nameof(WcCapability.SetUserPath), nameof(WcCapability.SetDoh),
        nameof(WcCapability.RunSysprep), nameof(WcCapability.ResetNetwork), nameof(WcCapability.RunOsRepair),
        nameof(WcCapability.ExportDrivers), nameof(WcCapability.DeleteDriverPackage),
        nameof(WcCapability.RestoreDriverPackage), nameof(WcCapability.WslUpdate),
        nameof(WcCapability.RelocateUserFolder), nameof(WcCapability.SetDesktopWallpaper),
    };

    internal static bool IsSuccessfulChange(Wc.Core.Changes.Change change) =>
        change.Kind is Wc.Core.Changes.ChangeKind.Change or Wc.Core.Changes.ChangeKind.Skip && !change.IsError;

    /// <summary>Maps the DTO inside ResultJson back to the outer per-job Ok flag so callers of
    /// BrokerResult / BrokerJobRunner never see Ok=true for a domain failure (AUD-05/H-04).</summary>
    internal static (bool Ok, string? Detail) EvaluateDomainResult(string capability, string resultJson)
    {
        try
        {
            if (SimpleResultCapabilities.Contains(capability))
            {
                var dto = JsonSerializer.Deserialize<BrokerJobs.SimpleResultDto>(resultJson, BrokerJson.Options);
                return dto is not null ? (dto.Ok, dto.Detail) : (false, Loc.Tr("пустой ответ задания"));
            }
            if (capability == nameof(WcCapability.CleanExecute))
            {
                var dto = JsonSerializer.Deserialize<BrokerJobs.CleanExecuteResultDto>(resultJson, BrokerJson.Options);
                if (dto is null) return (false, Loc.Tr("пустой ответ очистки"));
                if (dto.Failed > 0) return (false, Loc.Tr($"ошибок удаления файлов: {dto.Failed}"));
                if (dto.TimedOut) return (false, Loc.Tr("очистка остановлена по таймауту агента; частичные результаты сохранены"));
                if (dto.AuditWriteFailures > 0 || dto.AuditSkipped > 0)
                    return (false, Loc.Tr($"нарушена запись аудита очистки (ошибок записи: {dto.AuditWriteFailures}, пропущено: {dto.AuditSkipped})"));
                return (true, null);
            }
            if (capability == nameof(WcCapability.InstallWindowsUpdates))
            {
                var dto = JsonSerializer.Deserialize<Systems.WindowsUpdateInstallResult>(resultJson, BrokerJson.Options);
                return dto is not null ? (dto.Ok, dto.Detail) : (false, Loc.Tr("пустой ответ установки обновлений"));
            }
            if (capability == nameof(WcCapability.SecureWipe))
            {
                var dto = JsonSerializer.Deserialize<Clean.WipeReceipt>(resultJson, BrokerJson.Options);
                if (dto is null) return (false, Loc.Tr("пустой ответ затирания"));
                if (dto.Failed > 0) return (false, Loc.Tr($"ошибок затирания: {dto.Failed}"));
                if (dto.Cancelled) return (false, Loc.Tr("затирание отменено пользователем"));
                return (true, null);
            }
            return (true, null);
        }
        catch (JsonException ex)
        {
            return (false, Loc.Tr("агент сформировал нечитаемый JSON ответа: ") + ex.GetType().Name);
        }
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
        var budget = TimeSpan.Zero;
        foreach (var job in jobs)
        {
            switch (job.Cap)
            {
                case nameof(WcCapability.CreateRestorePoint):
                case nameof(WcCapability.DeleteRestorePoint):
                case nameof(WcCapability.ComponentCleanup):
                    budget += TimeSpan.FromSeconds(HelperBudgetSeconds);
                    break;
                case nameof(WcCapability.RemoveBloatware):
                    // Each package may wait up to 5 min for RemovePackageAsync and up to 5 min
                    // for deprovision; one helper budget covers the first, 10 min each next one.
                    budget += TimeSpan.FromSeconds(HelperBudgetSeconds);
                    var extraPackages = Math.Max(0, PackageCount(job.Payload) - 1);
                    budget += TimeSpan.FromMinutes(10 * extraPackages);
                    break;
                case nameof(WcCapability.CleanExecute):
                    try
                    {
                        var ce = Payload<BrokerJobs.CleanExecutePayload>(job.Payload ?? "{}");
                        if (ce.Mode == "Permanent")
                        {
                            budget += TimeSpan.FromSeconds(HelperBudgetSeconds);
                            if (ce.ExpectedItemCount > 0)
                            {
                                // Conservative 100 files/s floor, capped at one extra hour. A caller
                                // that does not send the count keeps the old 240 s helper budget.
                                var seconds = Math.Min(3600, (ce.ExpectedItemCount + 99) / 100);
                                budget += TimeSpan.FromSeconds(seconds);
                            }
                        }
                    }
                    catch { /* malformed payload: keep the minimum budget; the job will report the error */ }
                    break;
                case nameof(WcCapability.InstallDriverUpdates):
                    budget += TimeSpan.FromMinutes(15);
                    break;
                case nameof(WcCapability.ExportDrivers):
                case nameof(WcCapability.DeleteDriverPackage):
                case nameof(WcCapability.RestoreDriverPackage):
                    budget += TimeSpan.FromMinutes(5);
                    break;
                case nameof(WcCapability.RunOsRepair):
                    budget += IsWuRepairPayload(job.Payload) ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(20);
                    break;
                case nameof(WcCapability.SetPowerPlan):
                case nameof(WcCapability.SetServiceStartup):
                case nameof(WcCapability.ConfigureWindowsUpdate):
                case nameof(WcCapability.SetDoh):
                    budget += TimeSpan.FromMinutes(1);
                    break;
                case nameof(WcCapability.InstallWindowsUpdates):
                    budget += TimeSpan.FromMinutes(30);
                    break;
                case nameof(WcCapability.ManageOptionalFeatures):
                    budget += TimeSpan.FromMinutes(10);
                    break;
                case nameof(WcCapability.SecureWipe):
                    budget += TimeSpan.FromMinutes(10);
                    break;
                case nameof(WcCapability.ResetNetwork):
                case nameof(WcCapability.RunSysprep):
                    budget += TimeSpan.FromMinutes(2);
                    break;
            }
        }
        return baseDeadline + budget;
    }

    private static bool IsWuRepairPayload(string? payload)
    {
        try { return string.Equals(Payload<BrokerJobs.OsRepairPayload>(payload ?? "{}").Op, "WuRepair", StringComparison.Ordinal); }
        catch { return false; }
    }

    private static int PackageCount(string? payload)
    {
        try
        {
            var p = Payload<BrokerJobs.RemoveBloatwarePayload>(payload ?? "{}");
            if (p.Packages is { Length: > 0 }) return p.Packages.Length;
            if (p.EntryIds is { Length: > 0 }) return p.EntryIds.Length;
        }
        catch { /* malformed payload: keep the minimum budget; the job will report the error */ }
        return 1;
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
    private static void ResetEngine() { _engine = null; _cleanEngine = null; }

    internal static void ResetEngineForTests()
    {
        _engine = null;
        _cleanEngine = null;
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
            // W14: our own OEM catalog (apps-oem.json) is a second closed allowlist
            var oem = Wc.Core.Catalog.OemCatalogStore.LoadEmbedded();
            foreach (var e in oem.Entries.Where(e => wanted.Contains(e.Id))) packageList.Add(e.Package);
        }
        if (packageList.Count == 0) throw new InvalidOperationException(Loc.Tr("список пакетов пуст"));

        bool fromSelection = p.Packages is { Length: > 0 };
        if (p.AllUsers)
        {
            if (fromSelection)
                throw new InvalidOperationException(Loc.Tr("Удаление для всех пользователей доступно только для записей каталога OEM."));
            var notAllowed = packageList.Where(x => !Applications.ProvisioningService.IsAllowedPackage(x)).ToArray();
            if (notAllowed.Length > 0)
                throw new InvalidOperationException(Loc.Tr("Пакеты не входят в разрешённый список OEM: ") + string.Join(", ", notAllowed));
        }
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

        var removalTimedOut = false;
        var started = RunRemovalUntilCancelled(packageList.Count, () =>
        {
            if (CancelRequestedByUser()) return true;
            if (DeadlineExceeded()) { removalTimedOut = true; return true; }
            return false;
        }, index =>
        {
            string pkg = packageList[index];
            try
            {
                if (p.AllUsers)
                {
                    var (ok, detail) = Applications.ProvisioningService.RemoveAllUsers(pkg);
                    if (ok && p.Deprovision)
                    {
                        var prov = Applications.ProvisioningService.RemoveProvisioned(pkg);
                        detail += " " + prov.Detail;
                    }
                    if (ok) removed++; else refused++;
                    steps.Add(new BrokerJobs.PlanStepDto("appx", "appx " + pkg, ok ? "Irreversible" : "Refused", detail, !ok));
                    return;
                }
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
            if (removalTimedOut)
            {
                _jobTimedOut = true;
                foreach (var skipped in packageList.Skip(started))
                    steps.Add(new BrokerJobs.PlanStepDto("appx", skipped, "Timeout",
                        Loc.Tr("Остановлено по таймауту агента: удаление этого приложения не началось.")));
            }
            else
            {
                _batchCancelled = true;
                foreach (var skipped in packageList.Skip(started))
                    steps.Add(new BrokerJobs.PlanStepDto("appx", skipped, "Cancelled",
                        Loc.Tr("Отменено: удаление этого приложения не началось.")));
            }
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

    private static string JobJournalIntegrity(BrokerJobs.JournalIntegrityVerifyPayload? payload)
    {
        // Plan v3 S5: strict GUID validation BEFORE touching disk/key files.
        var ids = payload?.SessionIds is { Length: > 0 }
            ? Journal.JournalSessionVerifier.ValidateSessionIds(payload.SessionIds)
            : [];

        var integrity = Journal.JournalRepair.Inspect(JournalKeyPath, JournalDir);
        Trace($"journal integrity: {integrity.State}, sessions {integrity.Sessions}, need repair {integrity.NeedsRepair}");
        var dto = ToIntegrityDto(integrity) with { KeyState = KeyStateFor(integrity.State) };

        if (ids.Length > 0)
        {
            byte[]? keyBytes = null;
            Journal.JournalMac? verifier = null;
            string keyState = dto.KeyState ?? "Display";
            try
            {
                var (key, tampered, exists) = Journal.JournalMac.ReadAndHardenKey(JournalKeyPath, strictOwner: true, harden: false);
                keyBytes = key;
                if (tampered) keyState = Journal.JournalMac.MacState.Tampered.ToString();
                else if (key is { Length: > 0 }) { verifier = Journal.JournalMac.ForKey(key); keyState = verifier.State.ToString(); }
                else keyState = Journal.JournalMac.MacState.Keyless.ToString();
            }
            catch
            {
                keyState = Journal.JournalMac.MacState.Keyless.ToString();
            }
            try
            {
                var results = Journal.JournalSessionVerifier.VerifySessions(JournalDir, verifier, ids);
                dto = dto with { SessionResults = results, KeyState = keyState };
            }
            finally
            {
                if (keyBytes is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(keyBytes);
            }
        }

        return JsonSerializer.Serialize(dto);
    }

    internal static string KeyStateFor(string integrityState) => integrityState switch
    {
        "ok" => "Ready",
        "key-tampered" => "Tampered",
        "key-unreadable" or "sessions-without-key" or "legacy-unsigned" => "Keyless",
        _ => "Display",
    };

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
        var res = Platform.ProcessProbe.RunWithExit(ipconfig, ["/flushdns"], 30_000, BatchProcessToken);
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
        using var proc = Process.Start(psi);
        if (proc is null)
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false,
                Loc.Tr("Не удалось запустить DISM.")));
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
            {
                _ = outTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false,
                    Loc.Tr("Итог DISM не подтверждён: Windows может ещё выполнять очистку. Не запускайте её повторно.")));
            }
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
        var ok = IsSuccessfulChange(change);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail));
    }

    private static string JobEditHosts(BrokerJobs.EditHostsPayload p)
    {
        if (!Enum.TryParse<Wc.Core.Network.HostsActionKind>(p.Action, ignoreCase: false, out var kind))
            throw new InvalidOperationException($"Unsupported hosts action: {p.Action}");
        var req = new Wc.Core.Network.HostsActionRequest(kind, p.Ip, p.Hostname, p.LineNumber);
        var change = Wc.Core.Network.HostsService.Apply(new LazySessionSink(), req);
        var ok = IsSuccessfulChange(change);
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
        var ok = IsSuccessfulChange(change);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok,
            Loc.Tr($"{p.TaskPath}: {(p.Enable ? Loc.Tr("включено") : Loc.Tr("отключено"))} ({change.Detail})")));
    }

    private static string JobApplyCustomizations(BrokerJobs.ApplyCustomizePayload p)
    {
        if (p.Items is not { Length: > 0 })
            return JsonSerializer.Serialize(new BrokerJobs.ApplyCustomizeResultDto(0, 0, 0, 0, []));

        if (!Engine().Journal.Mac.CanSign || !Engine().Journal.Mac.CanVerify)
            throw new InvalidOperationException(Loc.Tr(BrokerJobs.JournalUnavailableError));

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

    private static string JobDriverMaintenance(BrokerJobs.DriverMaintenancePayload p, string capability)
    {
        var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        if (!File.Exists(pnputil))
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("pnputil.exe не найден в System32")));

        if (capability == nameof(WcCapability.ExportDrivers))
        {
            if (string.IsNullOrWhiteSpace(p.Target) || !Path.IsPathFullyQualified(p.Target))
                throw new InvalidOperationException(Loc.Tr("Укажите локальную папку для резервной копии драйверов."));
            var target = Path.GetFullPath(p.Target);
            if (!Systems.DriverBackupGuard.IsOutsideWindows(target, out var winWhy))
                throw new InvalidOperationException(winWhy);
            Platform.SafeFileOps.EnsureSafeDirectory(target);
            if (Platform.SafeFileOps.IsReparsePoint(target))
                throw new InvalidOperationException(Loc.Tr("Папка экспорта не должна быть ссылкой."));
            // Export into an isolated admin-only stage FIRST so no unprivileged process can plant
            // files between pnputil completing and HMAC manifest signing (CWE-367).
            var exportStage = Systems.DriverBackupGuard.CreateExportStage();
            try
            {
                var export = Platform.ProcessProbe.RunWithExit(pnputil, ["/export-driver", "*", exportStage], 300_000, BatchProcessToken);
                if (export is not { ExitCode: 0 })
                    return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("pnputil не завершил экспорт драйверов.")));
                var signed = Systems.DriverBackupGuard.TryPublishStagedExport(exportStage, target, out var manifestDetail);
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(signed,
                    signed ? Loc.Tr($"Драйверы экспортированы в защищённый манифестом бэкап: {target}. {manifestDetail}") : manifestDetail));
            }
            finally { Systems.DriverBackupGuard.CleanupStage(exportStage); }
        }

        if (capability == nameof(WcCapability.RestoreDriverPackage))
        {
            // Never pass a user-writable directory to elevated pnputil. Only an HMAC-signed
            // OptiBox export manifest allows staging into a fresh admin-only directory.
            var gate = Wc.Core.Safety.RestorePointGate.Check(RestorePointProviderFactory(),
                "restore drivers", Loc.Tr("установка драйверов НЕ выполнена"));
            Trace($"restore drivers restore point: {gate.Result}");
            if (!Systems.DriverBackupGuard.TryStageVerified(p.Target ?? "", out var stage, out var infs, out var detail))
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, detail));
            try
            {
                var added = Platform.ProcessProbe.RunWithExit(pnputil,
                    ["/add-driver", Path.Combine(stage, "*.inf"), "/subdirs", "/install"], 300_000, BatchProcessToken);
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(added is { ExitCode: 0 },
                    added is { ExitCode: 0 }
                        ? Loc.Tr($"Драйверы установлены из проверенного манифеста бэкапа ({infs.Length} INF-пакетов).")
                        : Loc.Tr("pnputil не установил драйверы из проверенной резервной копии.")));
            }
            finally { Systems.DriverBackupGuard.CleanupStage(stage); }
        }

        if (p.InfName is null || !System.Text.RegularExpressions.Regex.IsMatch(p.InfName, @"^oem\d+\.inf$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidOperationException(Loc.Tr("Удалять можно только пакет драйвера вида oemNN.inf."));
        // Exact specific-driver backup proof, not merely "some .inf exists in this folder".
        if (!Systems.DriverBackupGuard.TryVerifySpecificPackage(p.Target ?? "", p.InfName, out var backupDetail))
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, backupDetail));
        var delGate = Wc.Core.Safety.RestorePointGate.Check(RestorePointProviderFactory(),
            $"delete driver {p.InfName}", Loc.Tr("удаление драйвера НЕ выполнено"));
        Trace($"delete driver restore point: {delGate.Result}");
        var deleted = Platform.ProcessProbe.RunWithExit(pnputil,
            ["/delete-driver", p.InfName, "/uninstall", "/force"], 300_000, BatchProcessToken);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(deleted is { ExitCode: 0 },
            deleted is { ExitCode: 0 } ? Loc.Tr($"Пакет драйвера {p.InfName} удалён (проверенная резервная копия сохранена).")
                : Loc.Tr($"pnputil не удалил пакет {p.InfName} (возможно, он используется).")));
    }

    private static string JobOsRepair(BrokerJobs.OsRepairPayload p)
    {
        var sys = Environment.SystemDirectory;
        var drive = (Path.GetPathRoot(sys) ?? @"C:\").TrimEnd('\\');
        if (p.Op == BrokerOperationSets.OsRepairWu)
        {
            var dismExe = Path.Combine(sys, "dism.exe");
            var sfcExe = Path.Combine(sys, "sfc.exe");
            if (!File.Exists(dismExe) || !File.Exists(sfcExe))
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Системная утилита не найдена.")));
            var dismRes = Platform.ProcessProbe.RunWithExit(dismExe,
                ["/Online", "/Cleanup-Image", "/RestoreHealth"], 900_000, BatchProcessToken);
            if (CancelRequestedByUser())
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Операция отменена пользователем.")));
            if (DeadlineExceeded())
                return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Ремонт остановлен по таймауту пакета после этапа DISM.")));
            var sfcRes = Platform.ProcessProbe.RunWithExit(sfcExe, ["/scannow"], 600_000, BatchProcessToken);
            var ok = dismRes is { ExitCode: 0 } && sfcRes is { ExitCode: 0 };
            var detail = Loc.Tr($"DISM RestoreHealth: код {(dismRes?.ExitCode.ToString() ?? "—")}; SFC: код {(sfcRes?.ExitCode.ToString() ?? "—")}.");
            // W3: also clear the Windows Update download cache through the existing CleanEngine
            try
            {
                var cacheRules = CleanRuleStore.LoadEmbedded().Entries.Where(r => r.Id == "clean.system.wu-cache").ToList();
                if (cacheRules.Count > 0)
                {
                    var cacheScan = Clean().Analyze(cacheRules, null);
                    if (!cacheScan.Cancelled && cacheScan.Items.Count > 0)
                    {
                        var cacheReceipt = Clean().Clean(cacheScan, cacheRules, cacheScan.Items.Select(i => i.Id), DeleteMode.Recycle);
                        detail += " " + Loc.Tr($"Кэш обновлений в корзину: {Platform.ByteSize.Format(cacheReceipt.RecycledBytes)}.");
                    }
                }
            }
            catch (Exception ex)
            {
                detail += " " + Loc.Tr($"Кэш обновлений не очищен: {ex.Message}");
            }
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, detail));
        }
        var (exe, args) = p.Op switch
        {
            BrokerOperationSets.OsRepairSfc => (Path.Combine(sys, "sfc.exe"), new[] { "/scannow" }),
            BrokerOperationSets.OsRepairDismScan => (Path.Combine(sys, "dism.exe"), new[] { "/Online", "/Cleanup-Image", "/ScanHealth" }),
            BrokerOperationSets.OsRepairDismRestore => (Path.Combine(sys, "dism.exe"), new[] { "/Online", "/Cleanup-Image", "/RestoreHealth" }),
            BrokerOperationSets.OsRepairChkdsk => (Path.Combine(sys, "chkdsk.exe"), new[] { drive, "/scan" }),
            _ => throw new InvalidOperationException(Loc.Tr("Неизвестная операция ремонта ОС.")),
        };
        if (!File.Exists(exe))
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Системная утилита не найдена.")));
        var result = Platform.ProcessProbe.RunWithExit(exe, args, 1_200_000, BatchProcessToken);
        if (result is null)
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Операция не завершилась за 20 минут.")));
        var tail = string.Join(' ', result.Value.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).TakeLast(2)).Trim();
        if (tail.Length > 240) tail = tail[^240..];
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(result.Value.ExitCode == 0,
            Loc.Tr($"Код выхода {result.Value.ExitCode}.") + (tail.Length > 0 ? " " + tail : "")));
    }

    private static string JobSetPowerPlan(BrokerJobs.SetPowerPlanPayload p)
    {
        if (!Guid.TryParse(p.Guid, out var guid))
            throw new InvalidOperationException(Loc.Tr("Некорректный GUID схемы питания."));
        var plans = Systems.PowerPlanService.List();
        if (!plans.Any(x => string.Equals(x.Guid, guid.ToString("D"), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(Loc.Tr("Схема питания не найдена на этой системе."));
        var currentActive = plans.FirstOrDefault(x => x.Active)?.Guid;
        if (string.IsNullOrWhiteSpace(currentActive))
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Не удалось определить текущую активную схему питания — изменение отменено.")));
        var targetGuid = guid.ToString("D");
        if (string.Equals(currentActive, targetGuid, StringComparison.OrdinalIgnoreCase))
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(true, Loc.Tr("Выбранная схема питания уже активна.")));
        var journal = new LazySessionSink();
        var before = new Systems.PowerPlanOpData(currentActive);
        var after = new Systems.PowerPlanOpData(targetGuid);
        var entryId = journal.RecordPending("powerplan", "powerplan:active", JsonSerializer.Serialize(before),
            "powercfg setactive", JsonSerializer.Serialize(after));
        var exe = Path.Combine(Environment.SystemDirectory, "powercfg.exe");
        var result = Platform.ProcessProbe.RunWithExit(exe, ["/setactive", targetGuid], 15_000, BatchProcessToken);
        var live = Systems.PowerPlanService.List().FirstOrDefault(x => x.Active)?.Guid;
        if (result is { ExitCode: 0 } && string.Equals(live, targetGuid, StringComparison.OrdinalIgnoreCase))
        {
            journal.Complete(entryId, JsonSerializer.Serialize(after), "Applied");
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(true, Loc.Tr("Схема питания изменена (обратимо через журнал).")));
        }
        if (!string.IsNullOrWhiteSpace(live) && !string.Equals(live, currentActive, StringComparison.OrdinalIgnoreCase))
        {
            journal.Complete(entryId, JsonSerializer.Serialize(new Systems.PowerPlanOpData(live)), "Applied");
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("Схема питания изменена частично — доступен откат через журнал.")));
        }
        journal.Complete(entryId, null, "Refused");
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(false, Loc.Tr("powercfg не изменил схему питания.")));
    }

    private static string JobSetServiceStartup(BrokerJobs.SetServiceStartupPayload p)
    {
        if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 256 || p.Name.Any(c => char.IsControl(c) || c == '\\'))
            throw new InvalidOperationException(Loc.Tr("Некорректное имя службы."));
        if (!Enum.TryParse<ServiceStartType>(p.Startup, ignoreCase: true, out var target)
            || target is not (ServiceStartType.Automatic or ServiceStartType.Manual or ServiceStartType.Disabled))
            throw new InvalidOperationException(Loc.Tr("Недопустимый тип запуска службы."));
        var cs = new Wc.Core.Changes.ChangeSet();
        var change = new ServiceManager(new LazySessionSink()).SetStartup(cs, p.Name, target,
            stopIfRunning: target == ServiceStartType.Disabled);
        var ok = IsSuccessfulChange(change);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, Loc.Tr($"{p.Name}: {change.Detail}")));
    }

    private static List<CleanRule> SelectRules(string[]? ruleIds, CleanRule[]? customRules = null)
    {
        var all = CleanRuleStore.LoadEmbedded().Entries.ToList();
        if (customRules is { Length: > 0 })
        {
            // W8: user rules are re-validated in the elevated agent (the UI is not trusted)
            var sanitized = Wc.Core.Clean.UserCleanerImportService.SanitizeRules(customRules, out var rejected);
            if (rejected.Length > 0) Trace($"user rules rejected: {string.Join("; ", rejected.Take(5))}");
            all.AddRange(sanitized);
        }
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
        var analyzeTimedOut = false;
        var scan = Clean().Analyze(SelectRules(p.RuleIds, p.CustomRules), p.Exclusions,
            (done, total) => ReportStep(Loc.Tr("сканирование мусора"), done, total),
            () =>
            {
                if (CancelRequestedByUser()) return true;
                if (DeadlineExceeded()) { analyzeTimedOut = true; return true; }
                return false;
            });
        if (analyzeTimedOut) _jobTimedOut = true;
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
            var bytes = Platform.SafeFileOps.ReadAllBytesNoFollowLimited(path, 128L * 1024 * 1024);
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
        var cleanTimedOut = false;
        var lastProgressPublishTicks = 0L;
        Trace($"clean start: {ids.Count} planned file(s), mode {mode}");
        var receipt = engine.Clean(scan, SelectRules(p.RuleIds, p.CustomRules), ids, mode, exclusions: p.Exclusions,
            progress: (done, total) =>
            {
                // Publish at most ~3 updates/sec (never 250,000 trace file rewrites/pipe frames).
                var nowTicks = Environment.TickCount64;
                if (done < total && nowTicks - lastProgressPublishTicks < 300) return;
                lastProgressPublishTicks = nowTicks;
                ReportStep(Loc.Tr("удаление файлов"), done, total);
            },
            cancelled: () =>
            {
                if (CancelRequestedByUser()) return true;
                if (DeadlineExceeded()) { cleanTimedOut = true; return true; }
                return false;
            });
        if (cleanTimedOut) _jobTimedOut = true;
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
            receipt.AuditWriteFailures,
            TimedOut: cleanTimedOut);
        return JsonSerializer.Serialize(dto);
    }

    // ---------------- Plan v2 jobs (W3, W9, W12, W13, W15) ----------------

    private static string JobInstallWindowsUpdates(BrokerJobs.InstallWindowsUpdatesPayload p)
    {
        var selected = (p.Selected ?? []).Select(s => new Systems.WindowsUpdateSelection(s.UpdateId, s.RevisionNumber)).ToArray();
        if (selected.Length == 0) throw new InvalidOperationException(Loc.Tr("Обновления не выбраны."));
        var gate = Wc.Core.Safety.RestorePointGate.Check(RestorePointProviderFactory(),
            $"windows update ({selected.Length})", Loc.Tr("установка обновлений НЕ выполнена"));
        Trace($"WU restore point: {gate.Result}");
        ReportStep(Loc.Tr("установка обновлений Windows (изолированный worker)"), 0, selected.Length);
        var run = Systems.OsUpdateWorker.Run("wu",
            selected.Select(s => s.UpdateId).ToArray(), selected.Select(s => s.RevisionNumber).ToArray(), null,
            RemainingWorkerTimeout(TimeSpan.FromMinutes(28)), CancelRequestedByUser, DeadlineExceeded);
        if (run.TimedOut) _jobTimedOut = true;
        if (run.Cancelled) _batchCancelled = true;
        if (run.ResultJson is not null) return run.ResultJson;
        return JsonSerializer.Serialize(new Systems.WindowsUpdateInstallResult(false, 0, 0, false,
            run.Error ?? Loc.Tr("Установка обновлений не вернула результат."), []), BrokerJson.Options);
    }

    private static string JobInstallDriverUpdates(Wc.Core.Updates.DriverSelection[] selected)
    {
        Wc.Core.Updates.DriverUpdates.ValidateSelection(selected);
        ReportStep(Loc.Tr("установка драйверов Windows Update (изолированный worker)"), 0, selected.Length);
        var run = Systems.OsUpdateWorker.Run("drivers", null, null, selected,
            RemainingWorkerTimeout(TimeSpan.FromMinutes(13)), CancelRequestedByUser, DeadlineExceeded);
        if (run.TimedOut) _jobTimedOut = true;
        if (run.Cancelled) _batchCancelled = true;
        if (run.ResultJson is not null) return run.ResultJson;
        var outcomes = selected.Select(s => new Wc.Core.Updates.DriverOutcome(s, "", false,
            run.Error ?? Loc.Tr("Worker обновления драйверов не вернул результат."), false, run.Cancelled)).ToArray();
        return JsonSerializer.Serialize(new Wc.Core.Updates.DriverReceipt(outcomes, false, run.Cancelled), BrokerJson.Options);
    }

    private static string JobRelocateUserFolder(BrokerJobs.RelocateFolderPayload p)
    {
        var change = Systems.FolderRelocationService.Relocate(new LazySessionSink(), p.FolderId, p.Target, p.MoveFiles);
        var ok = change.Kind is Wc.Core.Changes.ChangeKind.Change or Wc.Core.Changes.ChangeKind.Skip && !change.IsError;
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail), BrokerJson.Options);
    }

    private static string JobSetDesktopWallpaper(BrokerJobs.SetWallpaperPayload p)
    {
        var change = Systems.WallpaperService.Set(new LazySessionSink(), p.Path);
        var ok = change.Kind is Wc.Core.Changes.ChangeKind.Change or Wc.Core.Changes.ChangeKind.Skip && !change.IsError;
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail), BrokerJson.Options);
    }

    private static string JobConfigureWindowsUpdate(BrokerJobs.ConfigureWindowsUpdatePayload p)
    {
        var change = Systems.WindowsUpdateCenterService.Configure(new LazySessionSink(), p.Mode, p.StartHour, p.EndHour, p.Days);
        var ok = IsSuccessfulChange(change);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail));
    }

    private static string JobSecureWipe(BrokerJobs.SecureWipePayload p)
    {
        if (!string.IsNullOrWhiteSpace(p.FreeSpaceRoot))
            return JobSecureWipeFreeSpace(p);
        var paths = p.Paths ?? [];
        if (paths.Length == 0) throw new InvalidOperationException(Loc.Tr("Файлы для затирания не выбраны."));
        if (paths.Length > Wc.Core.Clean.SecureWipeService.MaxFiles)
            throw new InvalidOperationException(Loc.Tr($"Слишком много файлов за один раз (максимум {Wc.Core.Clean.SecureWipeService.MaxFiles})."));
        foreach (var path in paths)
        {
            if (!Wc.Core.Clean.SecureWipeService.IsAllowedTarget(path, out var why))
                throw new InvalidOperationException(Loc.Tr($"Путь отклонён политикой ({why}): {path}"));
        }
        var wipeUserCancel = false;
        var wipeTimeout = false;
        var rawReceipt = Wc.Core.Clean.SecureWipeService.WipeFiles(paths, p.Passes,
            (done, total) => ReportStep(Loc.Tr("затирание файлов"), done, total), () =>
            {
                if (CancelRequestedByUser()) { wipeUserCancel = true; return true; }
                if (DeadlineExceeded()) { wipeTimeout = true; return true; }
                return false;
            });
        if (wipeTimeout) _jobTimedOut = true;
        var receipt = rawReceipt with { Cancelled = wipeUserCancel };
        // W9: irreversible action - leave a local audit record (counts only, no file paths)
        try
        {
            var auditDir = WcPaths.AuditDir(DataRootOverride);
            Platform.SafeFileOps.EnsureSafeDirectory(auditDir);
            Platform.SafeFileOps.AppendLineRotated(Path.Combine(auditDir, "wipe-audit.jsonl"),
                JsonSerializer.Serialize(new { utc = DateTime.UtcNow, receipt.Wiped, receipt.Failed, receipt.Bytes, receipt.Cancelled }),
                1_000_000, 3, flushToDisk: true);
        }
        catch { /* audit must not break the report */ }
        return JsonSerializer.Serialize(receipt);
    }

    private static string JobSecureWipeFreeSpace(BrokerJobs.SecureWipePayload p)
    {
        var root = p.FreeSpaceRoot!;
        if (!Path.IsPathFullyQualified(root))
            throw new InvalidOperationException(Loc.Tr("Укажите полный путь к корню локального диска."));
        var full = Path.GetFullPath(root);
        var rootOnly = (Path.GetPathRoot(full) ?? "").TrimEnd('\\');
        var trimmed = full.TrimEnd('\\');
        if (!string.Equals(trimmed, rootOnly, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Loc.Tr("Затирание свободного места доступно только для корня локального диска (например, C:\\)."));
        DriveInfo drive;
        try { drive = new DriveInfo(trimmed + "\\"); }
        catch (ArgumentException) { throw new InvalidOperationException(Loc.Tr("Диск недоступен.")); }
        if (drive.DriveType != DriveType.Fixed)
            throw new InvalidOperationException(Loc.Tr("Затирание свободного места разрешено только для фиксированных дисков."));
        var maxBytes = Math.Clamp(p.MaxBytes <= 0 ? 1024L * 1024 * 1024 : p.MaxBytes, 64L * 1024 * 1024, 16L * 1024 * 1024 * 1024);
        var wasCancelled = false;
        var freeTimeout = false;
        var (written, ok, detail) = Wc.Core.Clean.SecureWipeService.WipeFreeSpace(trimmed + "\\", p.Passes,
            maxBytes, () =>
            {
                if (CancelRequestedByUser()) { wasCancelled = true; return true; }
                if (DeadlineExceeded()) { freeTimeout = true; return true; }
                return false;
            });
        if (freeTimeout) _jobTimedOut = true;
        var succeeded = ok && written > 0 && !wasCancelled && !freeTimeout;
        var receipt = new Wc.Core.Clean.WipeReceipt(succeeded ? 1 : 0, !succeeded && !wasCancelled && !freeTimeout ? 1 : 0, written,
            [new Wc.Core.Clean.WipeOutcome(trimmed + "\\", succeeded, detail)], wasCancelled);
        try
        {
            var auditDir = WcPaths.AuditDir(DataRootOverride);
            Platform.SafeFileOps.EnsureSafeDirectory(auditDir);
            Platform.SafeFileOps.AppendLineRotated(Path.Combine(auditDir, "wipe-audit.jsonl"),
                JsonSerializer.Serialize(new { utc = DateTime.UtcNow, receipt.Wiped, receipt.Failed, receipt.Bytes, receipt.Cancelled, kind = "freespace" }),
                1_000_000, 3, flushToDisk: true);
        }
        catch { /* audit must not break the report */ }
        return JsonSerializer.Serialize(receipt);
    }

    private static string JobManageOptionalFeature(BrokerJobs.OptionalFeaturePayload p)
    {
        if (!Systems.OptionalFeaturesService.IsAllowed(p.Feature))
            throw new InvalidOperationException(Loc.Tr("Компонент не входит в разрешённый список."));
        var gate = Wc.Core.Safety.RestorePointGate.Check(RestorePointProviderFactory(),
            $"optional feature {p.Feature}", Loc.Tr("изменение компонента НЕ выполнено"));
        Trace($"optional feature restore point: {gate.Result}");
        var (ok, _, detail) = Systems.OptionalFeaturesService.Set(p.Feature, p.Enable);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, detail));
    }

    private static string JobApplyContextMenu(BrokerJobs.ContextMenuPayload p)
    {
        var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "OptiBox.exe");
        var change = Systems.ContextMenuService.SetVerb(new LazySessionSink(), exe, p.VerbId, p.Enable);
        var ok = IsSuccessfulChange(change);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail));
    }

    private static string JobSetUserPath(BrokerJobs.UserPathPayload p)
    {
        var change = Systems.UserPathService.Write(new LazySessionSink(), p.Entries ?? []);
        var ok = IsSuccessfulChange(change);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail));
    }

    private static string JobSetDoh(BrokerJobs.SetDohPayload p)
    {
        var change = p.Clear
            ? Network.DohService.Clear(new LazySessionSink())
            : Network.DohService.Apply(new LazySessionSink(), p.PresetId);
        var ok = IsSuccessfulChange(change);
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, change.Detail));
    }

    private static string JobRunSysprep()
    {
        var (ok, detail) = Applications.ProvisioningService.RunSysprepAudit();
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, detail));
    }

    private static string JobResetNetwork(BrokerJobs.ResetNetworkPayload p)
    {
        if (!string.IsNullOrWhiteSpace(p.AdapterName))
        {
            var (ok, detail) = Network.NetworkDiagnosticsService.RenewDhcp(p.AdapterName);
            return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(ok, detail));
        }
        var (resetOk, _, resetDetail) = Network.NetworkDiagnosticsService.ResetStack();
        return JsonSerializer.Serialize(new BrokerJobs.SimpleResultDto(resetOk, resetDetail));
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
