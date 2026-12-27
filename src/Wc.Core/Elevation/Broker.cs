using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wc.Core.Elevation;

/// <summary>Closed enum of elevated capabilities (MangoDisk rule: the broker never
/// accepts a caller-selected executable or arbitrary command lines).</summary>
public enum WcCapability
{
    PlanCatalogEntry,   // read-only
    ApplyCatalogEntry,  // registry/service/task/appx mutations from a catalog entry
    RevertLastSession,  // journal-based rollback
    RevertSession,      // rollback of ONE explicitly chosen journal session
    CleanAnalyze,       // read-only scan (agent keeps the scan session in memory)
    CleanExecute,       // deletion, recycle bin default (uses the in-memory scan)
    ListBloatware,      // read-only AppX enumeration against apps.json
    RemoveBloatware,    // AppX removal, whitelist enforced server-side
    CreateRestorePoint, // manual restore point
    EmptyRecycleBin,    // recycle bin cleanup
    FlushDns,           // ipconfig /flushdns
    SetStartupEntry,    // StartupApproved toggle (journal-first, revertable)
    ApplyCatalogBatch,  // several catalog entries: ONE restore point, ONE journal session
    RestorePoints,      // read-only list of System Restore points (P1-4)
    DeleteRestorePoint, // PERMANENTLY DISABLED tombstone: JobDeleteRestorePoint always returns Ok=false; slot never reused
    JournalIntegrity,   // read-only: is the journal key trustworthy, does it need repair (P1-6)
    RepairJournal,      // quarantine an untrusted key/index/sessions, start a fresh epoch (P1-6)
    ComponentCleanup,   // WinSxS component store cleanup via DISM /Online /Cleanup-Image /StartComponentCleanup
    InstallDriverUpdates, // Windows Update only; IDs and revisions are re-resolved by the agent
    EnableDefenderRealtime,  // Windows Defender provider; never changes tamper protection
    DisableDefenderRealtime, // same provider, may be refused by Windows
    SetDns,             // network adapter DNS preset (journal-first, revertable)
    EditHosts,          // atomic hosts edit / reset (journal-first, revertable)
    SetStartupTask,     // non-Microsoft scheduled task toggle (journal-first, revertable)
    ApplyCustomizations,// closed Windows customization toggles (journal-first, revertable)
    WslUpdate,          // hardcoded wsl.exe --update without user-supplied arguments
    ForceEjectDrive,    // flush + dismount + PnP eject for a validated removable/USB drive letter
    ExportDrivers,      // pnputil /export-driver * <folder> (backup before driver changes)
    DeleteDriverPackage,// pnputil /delete-driver oemNN.inf /uninstall /force after backup check
    RunOsRepair,        // closed set: sfc /scannow, DISM ScanHealth/RestoreHealth, chkdsk /scan
    SetPowerPlan,       // powercfg /setactive for a live plan GUID
    SetServiceStartup,  // journal-first service startup type for a live non-protected service
    // Plan v2 (W3, W9, W10, W12, W13, W15)
    InstallWindowsUpdates,   // WUA COM: install explicitly selected software updates (re-resolved)
    ConfigureWindowsUpdate,  // active hours / pause through UX settings, journal-first
    SecureWipe,              // overwrite + delete explicitly chosen files (irreversible)
    RestoreDriverPackage,    // pnputil /add-driver from a validated backup folder
    ManageOptionalFeatures,  // DISM enable/disable from a closed allowlist
    ApplyContextMenu,        // HKCU shell verbs, journal-first
    SetUserPath,             // HKCU\Environment PATH, journal-first
    SetDoh,                  // DoH presets (Windows 11), journal-first
    ResetNetwork,            // netsh winsock reset + int ip reset (reboot required)
    ReadOptionalFeatures,    // read-only DISM feature state for the closed allowlist
    RunSysprep,              // W14: sysprep /audit /reboot, VM-only, explicit confirmation
    RelocateUserFolder,      // W12: known-folder path (and optional file move) journaled in the elevated journal
    SetDesktopWallpaper,     // W13: desktop wallpaper journaled in the elevated journal
}

public enum WcCapabilityCategory
{
    ReadOnly,
    ReversibleMutation,
    IrreversibleMutation,
    Protective,
    JournalRepair,
}

/// <summary>P2-3: single source of truth classifying every <see cref="WcCapability"/>.
/// Unclassified or unknown capabilities fail closed as mutations when the journal key is tampered.</summary>
public static class WcCapabilityPolicy
{
    public static readonly IReadOnlyDictionary<WcCapability, WcCapabilityCategory> Categories =
        new Dictionary<WcCapability, WcCapabilityCategory>
        {
            [WcCapability.PlanCatalogEntry] = WcCapabilityCategory.ReadOnly,
            [WcCapability.CleanAnalyze] = WcCapabilityCategory.ReadOnly,
            [WcCapability.ListBloatware] = WcCapabilityCategory.ReadOnly,
            [WcCapability.RestorePoints] = WcCapabilityCategory.ReadOnly,
            [WcCapability.JournalIntegrity] = WcCapabilityCategory.ReadOnly,
            [WcCapability.ReadOptionalFeatures] = WcCapabilityCategory.ReadOnly,

            [WcCapability.RepairJournal] = WcCapabilityCategory.JournalRepair,

            [WcCapability.CreateRestorePoint] = WcCapabilityCategory.Protective,

            [WcCapability.ApplyCatalogEntry] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.ApplyCatalogBatch] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.RevertLastSession] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.RevertSession] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.SetStartupEntry] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.SetDns] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.EditHosts] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.SetStartupTask] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.ApplyCustomizations] = WcCapabilityCategory.ReversibleMutation,

            [WcCapability.CleanExecute] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.RemoveBloatware] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.EmptyRecycleBin] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.FlushDns] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.DeleteRestorePoint] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.ComponentCleanup] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.InstallDriverUpdates] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.EnableDefenderRealtime] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.DisableDefenderRealtime] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.WslUpdate] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.ForceEjectDrive] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.ExportDrivers] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.DeleteDriverPackage] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.RunOsRepair] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.SetPowerPlan] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.SetServiceStartup] = WcCapabilityCategory.ReversibleMutation,

            [WcCapability.ConfigureWindowsUpdate] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.ApplyContextMenu] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.SetUserPath] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.SetDoh] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.RelocateUserFolder] = WcCapabilityCategory.ReversibleMutation,
            [WcCapability.SetDesktopWallpaper] = WcCapabilityCategory.ReversibleMutation,

            [WcCapability.InstallWindowsUpdates] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.SecureWipe] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.RestoreDriverPackage] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.ManageOptionalFeatures] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.ResetNetwork] = WcCapabilityCategory.IrreversibleMutation,
            [WcCapability.RunSysprep] = WcCapabilityCategory.IrreversibleMutation,
        };

    public static WcCapabilityCategory CategoryOf(WcCapability cap) =>
        Categories.TryGetValue(cap, out var category) ? category : WcCapabilityCategory.IrreversibleMutation;

    public static bool IsBlockedWhenJournalTampered(string capabilityName)
    {
        if (!Enum.TryParse<WcCapability>(capabilityName, out var cap)) return true;
        var category = CategoryOf(cap);
        return category is not (WcCapabilityCategory.ReadOnly or WcCapabilityCategory.JournalRepair);
    }
}

public static class BrokerJobs
{
    public const string JournalBlockedError = "задание не выполнено: ключ целостности журнала подменён - деструктивные операции отказаны до разбора";
    public const string JournalUnavailableError = "задание не выполнено: журнал целостности недоступен (ключ нечитаем или не создан) — деструктивные операции отказаны до восстановления";
    public sealed record ApplyPayload(string EntryId);
    public sealed record ApplyBatchPayload(string[] EntryIds);
    /// <summary>RuleIds empty = all rules of cleaning.json. Exclusions come from the UI
    /// keep-list so the PREVIEW already leaves kept paths out (they are skipped again at
    /// delete time - the engine never trusts the preview).</summary>
    public sealed record CleanAnalyzePayload(string[]? RuleIds = null, string[]? Exclusions = null,
        Clean.CleanRule[]? CustomRules = null);
    /// <summary>A4: ScanSessionId binds execution to the scan the USER has seen (empty =
    /// the same-session scan, used by the maintenance package). Exclusions come from the
    /// UI keep-list; the engine honours them per file.</summary>
    public sealed record CleanExecutePayload(string[] RuleIds, string Mode = "Recycle",
        Guid ScanSessionId = default, string[]? Exclusions = null, bool IncludeFullPathsInAudit = false,
        int ExpectedItemCount = 0, Clean.CleanRule[]? CustomRules = null);
    public sealed record RemoveBloatwarePayload(string[] EntryIds, string[] Packages, bool Deprovision = false,
        string[]? ExpectedFullNames = null, string? ExpectedSid = null, bool AllUsers = false);
    public sealed record SetStartupPayload(string ApprovedPath, string ValueName, bool Enable);
    public sealed record SetStartupTaskPayload(string TaskPath, bool Enable);
    public sealed record CustomizeItemPayload(string Id, bool Enable);
    public sealed record ApplyCustomizePayload(CustomizeItemPayload[] Items);
    public sealed record ApplyCustomizeResultDto(int Applied, int Skipped, int Refused, int RefreshScope, string[] Details);
    public sealed record SetDnsPayload(string InterfaceId, string PresetId);
    public sealed record EditHostsPayload(string Action, string Ip = "", string Hostname = "", int LineNumber = 0);
    public sealed record ForceEjectExpectedIdentity(
        int PhysicalDiskNumber,
        string DeviceInstanceId,
        string SerialNumber,
        string ModelName,
        string[] ExpectedVolumes,
        string[] ExpectedVolumeGuids);
    public sealed record ForceEjectPayload(string DriveLetter, ForceEjectExpectedIdentity? Expected = null);
    public sealed record DriverMaintenancePayload(string Op, string? Target = null, string? InfName = null);
    public sealed record OsRepairPayload(string Op);
    public sealed record SetPowerPlanPayload(string Guid);
    public sealed record SetServiceStartupPayload(string Name, string Startup);
    // Plan v2 payloads
    public sealed record UpdateSelectionDto(string UpdateId, int RevisionNumber);
    public sealed record InstallWindowsUpdatesPayload(UpdateSelectionDto[] Selected);
    public sealed record ConfigureWindowsUpdatePayload(string Mode, int StartHour = 0, int EndHour = 0, int Days = 0);
    public sealed record SecureWipePayload(string[] Paths, int Passes = 1, string? FreeSpaceRoot = null, long MaxBytes = 0);
    public sealed record OptionalFeaturePayload(string Feature, bool Enable);
    public sealed record ContextMenuPayload(string VerbId, bool Enable);
    public sealed record UserPathPayload(string[] Entries);
    public sealed record SetDohPayload(string PresetId, bool Clear = false);
    public sealed record ResetNetworkPayload(string? AdapterName = null);
    public sealed record RelocateFolderPayload(string FolderId, string Target, bool MoveFiles = false);
    public sealed record SetWallpaperPayload(string Path);
    public sealed record ForceEjectLockDto(int Pid, DateTime StartTimeUtc, string ProcessName, string Detail, bool CanTerminate);
    public sealed record ForceEjectResultDto(bool Ok, bool Flushed, bool Dismounted, bool DeviceEjected,
        string Detail, ForceEjectLockDto[] BlockingProcesses, bool PartialDismount = false);

    public sealed record PlanStepDto(string Op, string Target, string Kind, string Reason, bool IsError = false);

    public sealed record ApplyResultDto(string EntryId, int Applied, int Skipped, int NotApplicable, int Refused,
        int Irreversible, int Failed, string? BackupFolder, string RestorePointNote, PlanStepDto[] Steps, Guid SessionId,
        string? JournalNote = null);

    public sealed record ApplyBatchResultDto(Guid SessionId, string RestorePointNote, string? BackupFolder,
        ApplyResultDto[] Entries, string? JournalNote = null, bool Cancelled = false);

    public sealed record BloatwareItemDto(string EntryId, string Package, string Title, string FullName);

    public sealed record ListBloatwareResultDto(BloatwareItemDto[] Installed, string[] ProtectedSkipped);

    public sealed record RemoveBloatwareResultDto(int Removed, int Refused, int NotApplicable, int Failed,
        PlanStepDto[] Steps, string? RestorePointNote = null, int DeprovisionFailed = 0);

    public sealed record RestorePointResultDto(string Result, string Detail);

    /// <summary>P1-4: one restore point as the UI shows it. <see cref="Own"/> = created by
    /// OptiBox, i.e. the only kind the delete button is allowed to touch.</summary>
    public sealed record RestorePointDto(int SequenceNumber, DateTime CreatedUtc, bool Own, string? Description);

    public sealed record DeleteRestorePointPayload(int SequenceNumber);

    /// <summary>P1-4: answer of both the list and the delete job (the list is refreshed
    /// after a delete, so the UI never shows a point that is already gone).</summary>
    public sealed record RestorePointsResultDto(string Action, bool Ok, string Detail,
        RestorePointDto[] Points, int? DeletedSequence = null);

    /// <summary>P1-6: journal integrity as the elevated agent sees it. <see cref="State"/>
    /// is a stable token (ok / key-tampered / key-unreadable / sessions-without-key / empty).</summary>
    public sealed record JournalIntegrityDto(string State, bool NeedsRepair, string Detail, int Sessions,
        string[] QuarantineFolders, SessionMacResult[]? SessionResults = null, string? KeyState = null);

    /// <summary>Plan v3 S5: optional payload for JournalIntegrity. {} / null SessionIds keeps
    /// legacy behaviour 1:1; a non-empty list (1..64 valid GUID strings) requests per-session HMAC
    /// verification by the elevated agent's machine key.</summary>
    public sealed record JournalIntegrityVerifyPayload(string[]? SessionIds = null);

    /// <summary>Per-session result of real HMAC verification (never exposes key material).</summary>
    public sealed record SessionMacResult(Guid SessionId, bool Exists, bool Authenticated, string Reason);

    /// <summary>P1-6: answer of the repair job - what it did, where the evidence went and
    /// the integrity BEFORE and AFTER (the UI shows both).</summary>
    public sealed record RepairJournalResultDto(bool Repaired, string Detail, JournalIntegrityDto Before,
        JournalIntegrityDto After, string KeyState, string? QuarantineFolder = null, int MovedSessions = 0);

    public sealed record SimpleResultDto(bool Ok, string Detail);

    /// <summary>Explicit rollback target (audit P0-3): the user picks the session in the
    /// journal list instead of only ever being able to undo the newest one.</summary>
    public sealed record RevertSessionPayload(Guid SessionId);

    public sealed record RevertResultDto(RevertItemDto[] Items);

    public sealed record RevertItemDto(string Target, string Outcome, string Detail);

    public sealed record CleanItemDto(string Id, string RuleId, string RuleTitle, string Path, long Bytes, DateTime LastWriteUtc);

    public sealed record CleanAnalyzeResultDto(long TotalBytes, int ItemCount, bool Truncated,
        string[] MissingPaths, CleanItemDto[] ItemsPreview, RuleTotalDto[]? RuleTotals = null,
        string[]? SkippedRules = null, Guid SessionId = default, string[]? RejectedPaths = null,
        bool Cancelled = false);

    /// <summary>Exact per-rule totals over the WHOLE scan (the item preview is capped).</summary>
    public sealed record RuleTotalDto(string RuleId, string Title, int Files, long Bytes);

    public sealed record CleanExecuteResultDto(long FreedBytes, int Deleted, int Skipped, int Failed,
        CleanReceiptItemDto[] ItemsPreview, string? RestorePointNote = null, int Cancelled = 0,
        long RecycledBytes = 0, long? ObservedFreeSpaceDeltaBytes = null,
        int AuditSkipped = 0, int AuditWriteFailures = 0, bool TimedOut = false);

    public sealed record CleanReceiptItemDto(string Outcome, string Path, long Bytes, string Detail);
}

/// <summary>Outcome of one broker batch. <see cref="ResultJson"/> is the LAST job's
/// result; <see cref="AllResults"/> holds every job's result in request order.</summary>
public sealed record BrokerResult(bool Ok, bool Cancelled, string? ResultJson, string? Error, int ChildPid)
{
    public IReadOnlyList<string?> AllResults { get; init; } = [];
    public bool HasResultReceipt => (Ok || Cancelled) && !string.IsNullOrWhiteSpace(ResultJson);

    public static BrokerResult Fail(string error) => new(false, false, null, error, 0);
    public static BrokerResult UserCancelled => new(false, true, null, "UAC cancelled by user", 0);
}

/// <summary>Wire DTOs for the job/result files (case-insensitive on both sides).</summary>
public static class BrokerJson
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
}

/// <summary>Integrity binding between parent and elevated agent.</summary>
public static class BrokerIntegrity
{
    public const string JobsHashArg = "--jobs-sha256";
    public const string ParentPidArg = "--parent-pid";
    public const string ParentSecretArg = "--parent-secret";

    public static string HashHex(byte[] jobsBytes) => Convert.ToHexString(SHA256.HashData(jobsBytes));

    /// <summary>One-time ticket of this invocation (audit H-1/M-1): generated fresh by the
    /// parent, passed on the agent command line (fixed at UAC time), echoed back in
    /// results.json. It binds results to this run and pairs with the agent's parent
    /// process check; it is best-effort because a same-user process can read command lines.</summary>
    public static string NewParentSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}

/// <summary>
/// Runs elevated jobs through the short-lived Wc.Agent helper over an authenticated
/// Named Pipe channel: the parent listens on a unique per-batch pipe (ACL-restricted to
/// the caller, SYSTEM and Administrators), spawns the agent (one UAC per batch), binds
/// the connected pipe handle to the spawned child PID via GetNamedPipeClientProcessId,
/// streams jobs/progress/cancel/results in memory (zero session files in %TEMP%), and
/// verifies the jobs payload SHA-256 passed on the agent's UAC-locked command line.
/// </summary>
public static class BrokerJobRunner
{
    public sealed record JobRequest(WcCapability Capability, string PayloadJson);

    private sealed record JobFileItem(string Cap, string Payload);

    private sealed record ResultFileItem(bool Ok, string? ResultJson, string? Error);

    private sealed record ResultFile(bool Ok, List<ResultFileItem> Results, string? Error,
        string? ParentSecret = null, bool Cancelled = false);

    public static string? TraceFile { get; set; }

    internal static void Trace(string msg)
    {
        if (TraceFile is null) return;
        try { Platform.SafeFileOps.AppendLineRotated(TraceFile, $"{DateTime.Now:HH:mm:ss.fff} PARENT: {msg}"); } catch { /* best-effort */  }
    }

    /// <summary>Builds the agent file-session command line (kept for direct AgentHost tests).</summary>
    public static string BuildArguments(string sessionDir, string jobsHashHex, string? userSid = null,
        int? parentPid = null, string? parentSecret = null, string? language = null) =>
        $"{AgentHost.AgentSwitch} --session \"{sessionDir}\" {BrokerIntegrity.JobsHashArg} {jobsHashHex}"
        + $" {Platform.UserContext.SidArg} {userSid ?? Platform.UserContext.CurrentProcessSid()}"
        + $" {BrokerIntegrity.ParentPidArg} {parentPid ?? Environment.ProcessId}"
        + $" {BrokerIntegrity.ParentSecretArg} {parentSecret ?? BrokerIntegrity.NewParentSecret()}"
        + $" --lang {language ?? Loc.Code(Loc.Language)}";

    /// <summary>Builds the agent Named Pipe command line (UAC-locked arguments).</summary>
    public static string BuildPipeArguments(string pipeName, string jobsHashHex, string? userSid = null,
        int? parentPid = null, string? parentSecret = null, string? language = null) =>
        $"{AgentHost.AgentSwitch} --pipe \"{pipeName}\" {BrokerIntegrity.JobsHashArg} {jobsHashHex}"
        + $" {Platform.UserContext.SidArg} {userSid ?? Platform.UserContext.CurrentProcessSid()}"
        + $" {BrokerIntegrity.ParentPidArg} {parentPid ?? Environment.ProcessId}"
        + $" {BrokerIntegrity.ParentSecretArg} {parentSecret ?? BrokerIntegrity.NewParentSecret()}"
        + $" --lang {language ?? Loc.Code(Loc.Language)}";

    /// <summary>Builds a failure that still carries every per-job result the agent returned.
    /// A batch is sequential: if job N fails, jobs 1..N-1 may already have mutated the system.
    /// Hiding those receipts from the UI makes the user retry work that was already done.</summary>
    internal static BrokerResult? FailureFromResults(IReadOnlyList<JobRequest> jobs,
        IReadOnlyList<(bool Ok, string? ResultJson, string? Error)> results, int childPid)
    {
        for (var i = 0; i < jobs.Count && i < results.Count; i++)
        {
            if (results[i].Ok) continue;
            var all = results.Select(r => r.ResultJson).ToList();
            // ResultJson must belong to the FAILED job (never a later successful neighbour);
            // AllResults still carries every per-job receipt in original positions.
            var failedReceipt = results[i].ResultJson;
            return new BrokerResult(false, false, failedReceipt,
                $"agent job {jobs[i].Capability} failed: {results[i].Error}", childPid)
            {
                AllResults = all,
            };
        }
        return null;
    }

    /// <summary>Runs the whole batch under ONE UAC prompt over a Named Pipe.
    /// <paramref name="sessionStarted"/> is called BEFORE the UAC prompt so
    /// the UI can track live progress and arm the ОТМЕНА button at once.</summary>
    /// <param name="timeoutMs">Last-resort wait. Audit 29.11 §4: it must exceed the agent's
    /// worst legal batch (9-minute base deadline + restore-point helpers of up to 240 s
    /// each), so the default is 30 minutes - the UI stays responsive and ОТМЕНА still ends
    /// the agent early through cancel, the long wait only covers a runaway agent.</param>
    /// <summary>Computes the parent wait timeout so it always exceeds the agent's legal batch
    /// deadline (including helper-bound jobs and driver updates) with a 2-minute margin.</summary>
    internal static int ComputeParentTimeoutMs(IReadOnlyList<JobRequest> jobs, TimeSpan? baseDeadline = null)
    {
        var agentDeadline = AgentHost.ComputeBatchDeadline(
            baseDeadline ?? AgentHost.BatchDeadline,
            jobs.Select(j => (j.Capability.ToString(), (string?)j.PayloadJson)));
        var total = agentDeadline + TimeSpan.FromMinutes(2);
        return (int)Math.Min(Math.Max(total.TotalMilliseconds, 1), int.MaxValue);
    }

    public static BrokerResult RunJobs(string agentPath, IReadOnlyList<JobRequest> jobs,
        bool elevate = true, int? timeoutMs = null, Action<string>? sessionStarted = null)
    {
        // GUI and CLI (including scheduled maintenance) share one broker batch at a time per
        // logon session — two elevated agents must never mutate OS/journal concurrently.
        using var brokerMutex = new Mutex(initiallyOwned: false, @"Local\OptiBox.Broker");
        var owns = false;
        try
        {
            try { owns = brokerMutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { owns = true; }
            if (!owns)
                return BrokerResult.Fail(Loc.Tr("Другой пакет привилегированных операций уже выполняется или останавливается — дождитесь его завершения."));
            return RunJobsCore(agentPath, jobs, elevate, timeoutMs, sessionStarted);
        }
        finally { if (owns) brokerMutex.ReleaseMutex(); }
    }

    private static BrokerResult RunJobsCore(string agentPath, IReadOnlyList<JobRequest> jobs,
        bool elevate, int? timeoutMs, Action<string>? sessionStarted)
    {
        if (jobs.Count == 0) return BrokerResult.Fail("no jobs requested");
        if (!File.Exists(agentPath)) return BrokerResult.Fail($"agent not found: {agentPath}");

        var effectiveTimeoutMs = timeoutMs ?? ComputeParentTimeoutMs(jobs);

        var jobsBytes = JsonSerializer.SerializeToUtf8Bytes(
            jobs.Select(j => new JobFileItem(j.Capability.ToString(), j.PayloadJson)).ToList(), BrokerJson.Options);
        var jobsJson = PipeProtocol.WireEncoding.GetString(jobsBytes);
        var jobsHash = BrokerIntegrity.HashHex(jobsBytes);

        // H-1 caller ticket: fresh per invocation, passed on the agent command line.
        var parentSecret = BrokerIntegrity.NewParentSecret();
        var pipeName = $"OptiBox-Broker-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var sessionToken = PipeProtocol.PipePrefix + pipeName;
        var liveSession = BrokerLiveSession.Register(pipeName);

        using var pipeServer = PipeProtocol.CreateServer(pipeName);
        sessionStarted?.Invoke(sessionToken);

        Process? child = null;
        try
        {
            Trace($"spawning agent for {jobs.Count} job(s) on pipe {pipeName}");
            var psi = new ProcessStartInfo
            {
                FileName = agentPath,
                Arguments = BuildPipeArguments(pipeName, jobsHash,
                    parentPid: Environment.ProcessId, parentSecret: parentSecret),
                UseShellExecute = elevate,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(agentPath) ?? AppContext.BaseDirectory,
            };
            if (elevate) psi.Verb = "runas";

            try
            {
                child = Process.Start(psi);
            }
            catch (System.ComponentModel.Win32Exception w) when (w.NativeErrorCode == 1223)
            {
                return BrokerResult.UserCancelled; // UAC prompt dismissed
            }
            if (child is null) return BrokerResult.Fail("agent process failed to start");
            Trace($"agent pid={child.Id}, awaiting pipe connection (bounded {effectiveTimeoutMs} ms)");

            using var cts = new CancellationTokenSource(effectiveTimeoutMs);
            try
            {
                child.EnableRaisingEvents = true;
                child.Exited += (_, _) => { try { cts.Cancel(); } catch { /* already disposed */ } };
                if (child.HasExited) cts.Cancel();
            }
            catch
            {
                // Some handles may reject EnableRaisingEvents; timeout still bounds the wait.
            }

            try
            {
                pipeServer.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // Either child exited before connecting (e.g. exit 5/4/2) or batch timeout fired.
            }

            if (!pipeServer.IsConnected)
            {
                if (!child.WaitForExit(Math.Min(effectiveTimeoutMs, 10_000)))
                {
                    Trace("agent timed out before connecting to pipe");
                    return BrokerResult.Fail(Loc.Tr($"агент не завершился за {effectiveTimeoutMs / 1000} с — возможно, он ещё работает"));
                }
                Trace($"agent exited before pipe connect with code {child.ExitCode}");
                if (child.ExitCode == 1223) return BrokerResult.UserCancelled;
                if (child.ExitCode == 5) return BrokerResult.Fail(Loc.Tr("агент отклонил вызывающего: запуск не из OptiBox"));
                return BrokerResult.Fail(child.ExitCode == 4
                    ? "agent refused the job file (integrity check failed)"
                    : $"agent produced no results (exit {child.ExitCode})");
            }

            if (!PipeNative.GetNamedPipeClientProcessId(pipeServer.SafePipeHandle, out var clientPid)
                || clientPid != (uint)child.Id)
            {
                Trace($"pipe client PID mismatch: got {clientPid}, expected {child.Id}");
                return BrokerResult.Fail(Loc.Tr("агент отклонил вызывающего: запуск не из OptiBox"));
            }

            using var reader = new StreamReader(pipeServer, PipeProtocol.WireEncoding,
                detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);
            using var writer = new StreamWriter(pipeServer, PipeProtocol.WireEncoding,
                bufferSize: 65536, leaveOpen: true) { AutoFlush = true };
            using var writeGate = new SemaphoreSlim(1, 1);

            bool SendFrame(PipeProtocol.Frame frame)
            {
                if (!writeGate.Wait(2000))
                {
                    Trace($"pipe writeGate timed out sending frame '{frame.Type}'");
                    return false;
                }
                try
                {
                    if (!pipeServer.IsConnected) return false;
                    writer.WriteLine(PipeProtocol.Serialize(frame));
                    return true;
                }
                catch { /* pipe closed */ return false; }
                finally { writeGate.Release(); }
            }

            PipeProtocol.Frame? ReadFrame()
            {
                var line = reader.ReadLineAsync(cts.Token).GetAwaiter().GetResult();
                return PipeProtocol.Deserialize(line);
            }

            PipeProtocol.Frame? hello;
            try { hello = ReadFrame(); }
            catch (OperationCanceledException) { hello = null; }

            if (hello is null || !string.Equals(hello.Type, "hello", StringComparison.Ordinal)
                || !AgentHost.ConstantTimeEquals(hello.ParentSecret, parentSecret))
            {
                if (child.WaitForExit(5000))
                {
                    if (child.ExitCode == 1223) return BrokerResult.UserCancelled;
                    if (child.ExitCode == 5) return BrokerResult.Fail(Loc.Tr("агент отклонил вызывающего: запуск не из OptiBox"));
                    if (child.ExitCode == 4) return BrokerResult.Fail("agent refused the job file (integrity check failed)");
                }
                return BrokerResult.Fail(Loc.Tr("результаты не от этого агента: эхо-секрет не совпал (подмена сессии)"));
            }

            var jobsSent = false;
            if (!liveSession.DispatchUnlessCancelled(() =>
                jobsSent = SendFrame(new PipeProtocol.Frame("jobs", ParentSecret: parentSecret, JobsJson: jobsJson))))
                return new BrokerResult(false, true, null, Loc.Tr("Операция отменена до запуска заданий."), child.Id);
            if (!jobsSent)
                return BrokerResult.Fail(Loc.Tr("Не удалось передать задания агенту по каналу связи."));
            liveSession.AttachCancelHandler(() => SendFrame(new PipeProtocol.Frame("cancel")));

            ResultFile? file = null;
            var timedOut = false;
            while (true)
            {
                PipeProtocol.Frame? frame;
                try
                {
                    frame = ReadFrame();
                }
                catch (OperationCanceledException)
                {
                    if (!child.HasExited) timedOut = true;
                    break;
                }
                if (frame is null) break;

                if (string.Equals(frame.Type, "progress", StringComparison.Ordinal) && frame.Progress is not null)
                {
                    liveSession.UpdateProgress(frame.Progress);
                }
                else if (string.Equals(frame.Type, "result", StringComparison.Ordinal) && frame.ResultJson is not null)
                {
                    file = JsonSerializer.Deserialize<ResultFile>(frame.ResultJson, BrokerJson.Options);
                    SendFrame(new PipeProtocol.Frame("ack"));
                    break;
                }
            }

            if (timedOut)
            {
                Trace("agent timed out on pipe - sending cancel before giving up");
                liveSession.RequestCancel();
                // Give the agent a moment to stop at its next safe boundary (AUD-04). It now
                // checks the batch deadline/cancel inside long clean/removal loops.
                try { child.WaitForExit(5000); } catch { /* already gone */ }
                return BrokerResult.Fail(Loc.Tr($"агент не завершился за {effectiveTimeoutMs / 1000} с — возможно, он ещё работает"));
            }

            child.WaitForExit(15_000);
            if (file is null)
            {
                if (child.HasExited)
                {
                    Trace($"agent exited without result (code {child.ExitCode})");
                    if (child.ExitCode == 1223) return BrokerResult.UserCancelled;
                    if (child.ExitCode == 5) return BrokerResult.Fail(Loc.Tr("агент отклонил вызывающего: запуск не из OptiBox"));
                    if (child.ExitCode == 4) return BrokerResult.Fail("agent refused the job file (integrity check failed)");
                    return BrokerResult.Fail($"agent produced no results (exit {child.ExitCode})");
                }
                return BrokerResult.Fail("agent produced unreadable results");
            }

            // M-1: verify echo of the one-time ticket before trusting anything in the payload.
            if (!AgentHost.ConstantTimeEquals(file.ParentSecret, parentSecret))
                return BrokerResult.Fail(Loc.Tr("результаты не от этого агента: эхо-секрет не совпал (подмена сессии)"));

            // P1-5: a user cancel is not a failure - the UI says "отменено" and still shows
            // what the jobs that DID run produced.
            if (file.Cancelled)
            {
                Trace("session cancelled by the user");
                return new BrokerResult(false, true,
                    file.Results.LastOrDefault(r => r.ResultJson is not null)?.ResultJson,
                    Loc.Tr("операция отменена пользователем (кнопка ОТМЕНА)"), child.Id)
                {
                    AllResults = file.Results.Select(r => r.ResultJson).ToList(),
                };
            }

            // Per-job errors first - the specific reason beats the batch summary, but the
            // completed jobs' receipts must stay visible to the caller (AUD-05).
            var results = file.Results;
            var partialFailure = FailureFromResults(jobs,
                results.Select(r => (r.Ok, r.ResultJson, r.Error)).ToList(), child.Id);
            if (partialFailure is not null)
                return partialFailure;
            if (!file.Ok)
                return BrokerResult.Fail(file.Error ?? "agent reported failure without details");
            if (results.Count != jobs.Count)
                return BrokerResult.Fail($"agent returned {results.Count} result(s) for {jobs.Count} job(s)");

            Trace("session complete");
            return new BrokerResult(true, false, results[^1].ResultJson, null, child.Id)
            {
                AllResults = results.Select(r => r.ResultJson).ToList(),
            };
        }
        catch (Exception ex)
        {
            try { child?.Kill(entireProcessTree: true); } catch { /* elevated child: access denied is expected */ }
            return BrokerResult.Fail(ex.Message);
        }
        finally
        {
            BrokerLiveSession.Unregister(pipeName);
            try { if (child is not null && !child.HasExited) child.Kill(entireProcessTree: true); } catch { /* best-effort */  }
            child?.Dispose();
        }
    }
}
