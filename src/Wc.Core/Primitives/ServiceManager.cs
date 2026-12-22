using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Wc.Core.Changes;
using Wc.Core.Journal;

namespace Wc.Core.Primitives;

/// <summary>Service start types; numeric values match the ChangeServiceConfig API.</summary>
public enum ServiceStartType
{
    BootStart = 0,
    SystemStart = 1,
    Automatic = 2,
    Manual = 3,
    Disabled = 4,
}

/// <summary>Serializable state of one service (goes into the DPAPI journal).</summary>
/// <summary>DelayedAutoStart (round-3 item 18): null = unknown at the time - the read
/// failed. Revert comparisons treat null as "not counted against".</summary>
public sealed record ServiceOpData(string Name, int Start, bool? DelayedAutoStart, bool WasRunning);

/// <summary>Typed Win32 failure so access-denied / missing-service are detectable without string parsing
/// (sentinel codes instead of localized text, Kudu lesson).</summary>
public sealed class ServiceOperationException : InvalidOperationException
{
    public int Win32Error { get; }
    public ServiceOperationException(string what, int win32Error)
        : base($"{what} failed, Win32 error {win32Error}") => Win32Error = win32Error;
}

/// <summary>All advapi32 declarations in one place.</summary>
internal static class ServiceNative
{
    public const uint ScManagerConnect = 0x0001;
    public const uint ServiceQueryConfig = 0x0001;
    public const uint ServiceChangeConfig = 0x0002;
    public const uint ServiceQueryStatus = 0x0004;
    public const uint ServiceStartAccess = 0x0010;
    public const uint ServiceStop = 0x0020;
    public const uint ServiceNoChange = 0xFFFFFFFF;
    public const uint ServiceControlStop = 0x0001;
    public const int ServiceStartPending = 0x00000002;
    public const int ServiceStopped = 0x00000001;
    public const int ServiceRunning = 0x00000004;
    public const int ErrorAccessDenied = 5;
    public const int ErrorServiceDoesNotExist = 1060;
    public const int ErrorServiceAlreadyRunning = 1056;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct QUERY_SERVICE_CONFIG
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwAccess);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceConfigW(IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ChangeServiceConfigW(IntPtr hService, uint dwServiceType, uint dwStartType, uint dwErrorControl,
        string? lpBinaryPathName, string? lpLoadOrderGroup, IntPtr lpTagId, string? lpDependencies,
        string? lpServiceStartName, string? lpPassword, string? lpDisplayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);
}

/// <summary>
/// THE single write point for service start types. Reads via QueryServiceConfig P/Invoke
/// (never localized sc.exe output), persists original StartType + DelayedAutoStart +
/// running state, verifies by re-read after apply and after revert (optimizerDuck pattern).
/// </summary>
public sealed class ServiceManager
{
    private readonly IJournalSink? _journal;
    public ServiceManager(IJournalSink? journal = null) => _journal = journal;

    /// <summary>Journal intent marker of a runtime start (selects the revert step type).</summary>
    public const string StartNowIntent = "start now";

    /// <summary>Audit H-2: hard protected list of system-critical services - the AppX
    /// analog that was missing. A catalog entry or capability payload can no longer
    /// disable or stop these, even elevated: the primitive refuses before touching SCM.
    /// Starting a protected service (the defender-restore path) stays allowed.</summary>
    public static readonly IReadOnlyList<string> ProtectedServices =
    [
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs",          // RPC/LSA/session core
        "EventLog", "Schedule", "ProfSvc", "cryptsvc",                  // log, scheduler, profiles, crypto
        "WinDefend", "WdNisSvc", "WdAutoStartSvc", "WdFilter", "WdNisDrv", // Defender
        "SecurityHealthService", "wscsvc",                              // security health / Security Center
        "mpssvc", "BFE",                                                // firewall + its engine
    ];

    public static bool IsProtected(string serviceName) =>
        ProtectedServices.Contains(serviceName, StringComparer.OrdinalIgnoreCase);

    public sealed record Snapshot(ServiceStartType Start, bool? DelayedAutoStart, bool WasRunning);

    public Snapshot Read(string serviceName)
    {
        var sc = ServiceNative.OpenSCManagerW(null, null, ServiceNative.ScManagerConnect);
        if (sc == IntPtr.Zero) throw Win32Error("OpenSCManager");
        try
        {
            var svc = ServiceNative.OpenServiceW(sc, serviceName, ServiceNative.ServiceQueryConfig | ServiceNative.ServiceQueryStatus);
            if (svc == IntPtr.Zero) throw Win32Error($"OpenService({serviceName})");
            try
            {
                var start = QueryStartType(svc);
                var running = QueryRunning(svc);
                return new Snapshot((ServiceStartType)start, ReadDelayedAutoStart(serviceName), running);
            }
            finally { ServiceNative.CloseServiceHandle(svc); }
        }
        finally { ServiceNative.CloseServiceHandle(sc); }
    }

    /// <summary>Sets the startup type (and optionally stops a running service). Journal-first.
    /// Protected services (H-2) cannot be disabled or stopped - refused before anything else.</summary>
    public Change SetStartup(ChangeSet cs, string serviceName, ServiceStartType target, bool stopIfRunning = false)
    {
        var targetDesc = $"service {serviceName} -> {target}";

        if (target == ServiceStartType.Disabled || stopIfRunning)
        {
            if (IsProtected(serviceName))
            {
                var refused = new Change(ChangeKind.Refused, targetDesc,
                    Loc.Tr("системно-критическая служба защищена: отключение и остановка запрещены"), null);
                cs.Add(refused);
                return refused;
            }
        }

        Snapshot before;
        try
        {
            before = Read(serviceName);
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorServiceDoesNotExist)
        {
            var na = new Change(ChangeKind.NotApplicable, targetDesc, "service does not exist on this machine", null);
            cs.Add(na);
            return na;
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorAccessDenied)
        {
            var refused = new Change(ChangeKind.Refused, targetDesc, $"cannot open service: {ex.Message}", null);
            cs.Add(refused);
            return refused;
        }

        if (before.Start == target && (!stopIfRunning || !before.WasRunning))
        {
            var skip = new Change(ChangeKind.Skip, targetDesc, $"already {target}", null);
            cs.Add(skip);
            return skip;
        }

        var beforeData = new ServiceOpData(serviceName, (int)before.Start, before.DelayedAutoStart, before.WasRunning);
        var afterData = new ServiceOpData(serviceName, (int)target,
            before.DelayedAutoStart == true && target == ServiceStartType.Automatic,
            stopIfRunning ? false : before.WasRunning);
        // The intended after-state is journalled up front, so a crash mid-change still
        // leaves enough data for a conflict-aware revert of the Pending entry.
        var entryId = _journal?.RecordPending("service", targetDesc, JsonSerializer.Serialize(beforeData), $"set startup {target}",
            JsonSerializer.Serialize(afterData));

        bool delayedWriteFailed;
        try
        {
            ApplyStartType(serviceName, target, before.DelayedAutoStart, out delayedWriteFailed);
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorAccessDenied)
        {
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Refused");
            var refused = new Change(ChangeKind.Refused, targetDesc, $"access denied: {ex.Message}", null);
            cs.Add(refused);
            return refused;
        }

        // Stopping is a separate, best-effort step: the startup type is already changed
        // (and must be journalled as Applied), a service that refuses to stop simply
        // stays running until the next reboot - reported, never silent.
        var stopNote = "";
        if (stopIfRunning && before.WasRunning)
        {
            try
            {
                StopByName(serviceName);
                stopNote = ", stopped now";
            }
            catch (Exception ex)
            {
                stopNote = $", could not stop now ({ex.Message}) - stops after reboot";
            }
        }

        // read-back verify
        var after = Read(serviceName);
        afterData = afterData with { WasRunning = after.WasRunning };
        if (after.Start != target)
        {
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Failed");
            throw new InvalidOperationException($"Service change not verified after apply: {targetDesc} (still {after.Start})");
        }

        var step = new ServiceRevertStep(beforeData, afterData);
        if (delayedWriteFailed)
        {
            // item 14: the START TYPE changed (journalled Applied with a valid revert),
            // only the DelayedAutoStart flag did not - the honest bucket is
            // "applied but not fully confirmed", never a green Applied or a fake Refused.
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
            var partial = new Change(ChangeKind.Irreversible, targetDesc,
                Loc.Tr($"was {before.Start} (delayed={before.DelayedAutoStart}, running={before.WasRunning}) -> {target}: тип запуска изменён, но DelayedAutoStart не обновлён (частичное применение)"), step, true);
            cs.Add(partial);
            return partial;
        }
        if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
        var change = new Change(ChangeKind.Change, targetDesc,
            $"was {before.Start} (delayed={before.DelayedAutoStart}, running={before.WasRunning}) -> {target}{stopNote}", step);
        cs.Add(change);
        return change;
    }

    /// <summary>Starts a stopped service NOW (runtime action, not startup type).
    /// Journal-first: if already running → Skip; revert stops it again if it was
    /// stopped before. Used e.g. to bring WinDefend back after defender-related
    /// policies are removed.</summary>
    public Change StartNow(ChangeSet cs, string serviceName)
    {
        var targetDesc = $"service {serviceName} -> started now";
        Snapshot before;
        try
        {
            before = Read(serviceName);
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorServiceDoesNotExist)
        {
            var na = new Change(ChangeKind.NotApplicable, targetDesc, "service does not exist on this machine", null);
            cs.Add(na);
            return na;
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorAccessDenied)
        {
            var refused = new Change(ChangeKind.Refused, targetDesc, $"cannot open service: {ex.Message}", null);
            cs.Add(refused);
            return refused;
        }

        if (before.WasRunning)
        {
            var skip = new Change(ChangeKind.Skip, targetDesc, "already running", null);
            cs.Add(skip);
            return skip;
        }

        var beforeData = new ServiceOpData(serviceName, (int)before.Start, before.DelayedAutoStart, before.WasRunning);
        var afterData = new ServiceOpData(serviceName, (int)before.Start, before.DelayedAutoStart, true);
        var entryId = _journal?.RecordPending("service", targetDesc, JsonSerializer.Serialize(beforeData), StartNowIntent,
            JsonSerializer.Serialize(afterData));

        try
        {
            var sc = ServiceNative.OpenSCManagerW(null, null, ServiceNative.ScManagerConnect);
            if (sc == IntPtr.Zero) throw Win32Error("OpenSCManager");
            try
            {
                var svc = ServiceNative.OpenServiceW(sc, serviceName, ServiceNative.ServiceStartAccess | ServiceNative.ServiceQueryStatus);
                if (svc == IntPtr.Zero) throw Win32Error($"OpenService({serviceName}, start)");
                try
                {
                    if (!ServiceNative.StartServiceW(svc, 0, IntPtr.Zero))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err != ServiceNative.ErrorServiceAlreadyRunning)
                            throw new ServiceOperationException($"StartService({serviceName})", err);
                    }
                    var deadline = DateTime.UtcNow.AddSeconds(30);
                    while (!ServiceNative.QueryServiceStatus(svc, out var st) || st.dwCurrentState != ServiceNative.ServiceRunning)
                    {
                        if (DateTime.UtcNow > deadline)
                            throw new TimeoutException($"Service {serviceName} did not reach RUNNING within 30 s");
                        Thread.Sleep(150);
                    }
                }
                finally { ServiceNative.CloseServiceHandle(svc); }
            }
            finally { ServiceNative.CloseServiceHandle(sc); }
        }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorAccessDenied)
        {
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Refused");
            var refused = new Change(ChangeKind.Refused, targetDesc, $"access denied: {ex.Message}", null);
            cs.Add(refused);
            return refused;
        }

        // read-back verify
        var after = Read(serviceName);
        if (!after.WasRunning)
        {
            if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Failed");
            throw new InvalidOperationException($"Service start not verified: {targetDesc}");
        }

        var step = new ServiceStartRevertStep(beforeData, afterData);
        if (entryId is not null) _journal!.Complete(entryId, JsonSerializer.Serialize(afterData), "Applied");
        var change = new Change(ChangeKind.Change, targetDesc, "service started (was stopped)", step);
        cs.Add(change);
        return change;
    }

    // ---------------- mutation core (shared with the revert step) ----------------

    internal static void ApplyStartType(string serviceName, ServiceStartType target, bool? keepDelayedFlag,
        out bool delayedWriteFailed)
    {
        delayedWriteFailed = false;
        var sc = ServiceNative.OpenSCManagerW(null, null, ServiceNative.ScManagerConnect);
        if (sc == IntPtr.Zero) throw Win32Error("OpenSCManager");
        try
        {
            var svc = ServiceNative.OpenServiceW(sc, serviceName,
                ServiceNative.ServiceQueryStatus | ServiceNative.ServiceChangeConfig
                | ServiceNative.ServiceStop | ServiceNative.ServiceStartAccess);
            if (svc == IntPtr.Zero) throw Win32Error($"OpenService({serviceName}, change)");
            try
            {
                // item 14: the type change is step ONE. If the DelayedAutoStart write
                // (step TWO) fails afterwards, the caller reports the PARTIAL state as
                // Irreversible instead of a dishonest Refused.
                if (!ServiceNative.ChangeServiceConfigW(svc, ServiceNative.ServiceNoChange, (uint)target, ServiceNative.ServiceNoChange,
                        null, null, IntPtr.Zero, null, null, null, null))
                    throw Win32Error($"ChangeServiceConfig({serviceName})");

                if (target == ServiceStartType.Automatic && keepDelayedFlag is not null)
                {
                    try
                    {
                        WriteDelayedAutoStart(serviceName, keepDelayedFlag.Value);
                    }
                    catch (Exception ex) when (ex is ServiceOperationException or UnauthorizedAccessException
                                               or System.Security.SecurityException)
                    {
                        delayedWriteFailed = true; // step 2 failed - step 1 already applied
                    }
                }
            }
            finally { ServiceNative.CloseServiceHandle(svc); }
        }
        finally { ServiceNative.CloseServiceHandle(sc); }
    }

    internal static void RestoreCore(ServiceOpData target)
    {
        if ((ServiceStartType)target.Start == ServiceStartType.Disabled && IsProtected(target.Name))
            throw new InvalidOperationException(Loc.Tr("системно-критическая служба защищена: отключение и остановка запрещены"));
        ApplyStartType(target.Name, (ServiceStartType)target.Start, target.DelayedAutoStart, out _);
        if (target.WasRunning)
        {
            var sc = ServiceNative.OpenSCManagerW(null, null, ServiceNative.ScManagerConnect);
            if (sc == IntPtr.Zero) throw Win32Error("OpenSCManager");
            try
            {
                var svc = ServiceNative.OpenServiceW(sc, target.Name, ServiceNative.ServiceStartAccess | ServiceNative.ServiceQueryStatus);
                if (svc == IntPtr.Zero) throw Win32Error($"OpenService({target.Name}, start)");
                try
                {
                    if (!ServiceNative.StartServiceW(svc, 0, IntPtr.Zero))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err != ServiceNative.ErrorServiceAlreadyRunning)
                            throw new ServiceOperationException($"StartService({target.Name})", err);
                    }
                }
                finally { ServiceNative.CloseServiceHandle(svc); }
            }
            finally { ServiceNative.CloseServiceHandle(sc); }
        }
    }

    private static void StopByName(string serviceName)
    {
        var sc = ServiceNative.OpenSCManagerW(null, null, ServiceNative.ScManagerConnect);
        if (sc == IntPtr.Zero) throw Win32Error("OpenSCManager");
        try
        {
            var svc = ServiceNative.OpenServiceW(sc, serviceName, ServiceNative.ServiceStop | ServiceNative.ServiceQueryStatus);
            if (svc == IntPtr.Zero) throw Win32Error($"OpenService({serviceName}, stop)");
            try
            {
                if (!ServiceNative.ControlService(svc, ServiceNative.ServiceControlStop, out var status))
                    throw Win32Error($"ControlService(stop {serviceName})");
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (status.dwCurrentState != ServiceNative.ServiceStopped)
                {
                    if (DateTime.UtcNow > deadline)
                        throw new TimeoutException($"Service {serviceName} did not stop within 30 s");
                    Thread.Sleep(150);
                    if (!ServiceNative.QueryServiceStatus(svc, out status)) throw Win32Error("QueryServiceStatus(stop wait)");
                }
            }
            finally { ServiceNative.CloseServiceHandle(svc); }
        }
        finally { ServiceNative.CloseServiceHandle(sc); }
    }

    // ---------------- helpers ----------------

    private static uint QueryStartType(IntPtr svc)
    {
        ServiceNative.QueryServiceConfigW(svc, IntPtr.Zero, 0, out var needed);
        if (needed == 0) throw Win32Error("QueryServiceConfig(size)");
        var buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!ServiceNative.QueryServiceConfigW(svc, buf, needed, out _)) throw Win32Error("QueryServiceConfig");
            var cfg = Marshal.PtrToStructure<ServiceNative.QUERY_SERVICE_CONFIG>(buf);
            return cfg.dwStartType;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static bool QueryRunning(IntPtr svc)
    {
        if (!ServiceNative.QueryServiceStatus(svc, out var status)) throw Win32Error("QueryServiceStatus");
        return status.dwCurrentState is ServiceNative.ServiceRunning or ServiceNative.ServiceStartPending;
    }

    /// <summary>Item 18: a read ERROR is not "false" - it is unknown (null). An unknown
    /// flag is preserved in the journal and never counted against a revert.</summary>
    private static bool? ReadDelayedAutoStart(string serviceName)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            return key?.GetValue("DelayedAutostart") is int i && i != 0;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteDelayedAutoStart(string serviceName, bool value)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: true)
                  ?? throw new ServiceOperationException($"OpenServiceKey({serviceName})", ServiceNative.ErrorAccessDenied);
        key.SetValue("DelayedAutostart", value ? 1 : 0, RegistryValueKind.DWord);
    }

    private static ServiceOperationException Win32Error(string what) =>
        new(what, Marshal.GetLastWin32Error());
}

/// <summary>Conflict-aware revert of one service start type (read-back verified).</summary>
public sealed class ServiceRevertStep : IRevertStep
{
    public ServiceOpData Before { get; }
    public ServiceOpData After { get; }

    public ServiceRevertStep(ServiceOpData before, ServiceOpData after)
    {
        Before = before;
        After = after;
    }

    public string Description => $"service {Before.Name}";

    public RevertOutcome Revert()
    {
        ServiceManager.Snapshot live;
        try { live = new ServiceManager().Read(Before.Name); }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorServiceDoesNotExist)
        {
            return RevertOutcome.AlreadyRestored; // service vanished since our change: nothing to restore
        }
        catch
        {
            return RevertOutcome.Failed;
        }

        // item 16: the DelayedAutoStart flag participates - a live state equal in start
        // type and running state but with a different delayed flag is NOT "already restored"
        if (live.Start == (ServiceStartType)Before.Start && live.WasRunning == Before.WasRunning
            && DelayedMatches(live.DelayedAutoStart, Before.DelayedAutoStart))
            return RevertOutcome.AlreadyRestored;
        if (live.Start != (ServiceStartType)After.Start)
            return RevertOutcome.Conflict;

        try
        {
            ServiceManager.RestoreCore(Before);
            var check = new ServiceManager().Read(Before.Name);
            var ok = check.Start == (ServiceStartType)Before.Start
                && (!Before.WasRunning || check.WasRunning)
                && DelayedMatches(check.DelayedAutoStart, Before.DelayedAutoStart);
            return ok ? RevertOutcome.Restored : RevertOutcome.Failed;
        }
        catch
        {
            return RevertOutcome.Failed;
        }
    }

    /// <summary>item 18: an unknown (null) delayed flag never counts against a revert.</summary>
    internal static bool DelayedMatches(bool? live, bool? before) =>
        before is null || live == before;
}

/// <summary>Conflict-aware revert of a runtime service start: stop it again unless
/// someone (or Windows) legitimately started it after us (newer state wins).</summary>
public sealed class ServiceStartRevertStep : IRevertStep
{
    public ServiceOpData Before { get; }
    public ServiceOpData After { get; }

    public ServiceStartRevertStep(ServiceOpData before, ServiceOpData after)
    {
        Before = before;
        After = after;
    }

    public string Description => $"service {Before.Name} (runtime start)";

    public RevertOutcome Revert()
    {
        ServiceManager.Snapshot live;
        try { live = new ServiceManager().Read(Before.Name); }
        catch (ServiceOperationException ex) when (ex.Win32Error == ServiceNative.ErrorServiceDoesNotExist)
        {
            return RevertOutcome.AlreadyRestored;
        }
        catch { return RevertOutcome.Failed; }

        // our change only toggled the RUNNING state; start type was never touched
        if (live.WasRunning == Before.WasRunning && live.Start == (ServiceStartType)Before.Start)
            return RevertOutcome.AlreadyRestored;
        if (!Before.WasRunning && live.WasRunning)
        {
            if (ServiceManager.IsProtected(Before.Name)) return RevertOutcome.Failed;
            // it is running because we started it (or someone else) - stop again
            try
            {
                var sc = ServiceNative.OpenSCManagerW(null, null, ServiceNative.ScManagerConnect);
                if (sc == IntPtr.Zero) return RevertOutcome.Failed;
                try
                {
                    var svc = ServiceNative.OpenServiceW(sc, Before.Name, ServiceNative.ServiceStop | ServiceNative.ServiceQueryStatus);
                    if (svc == IntPtr.Zero) return RevertOutcome.Failed;
                    try
                    {
                        if (!ServiceNative.ControlService(svc, ServiceNative.ServiceControlStop, out var status))
                            return RevertOutcome.Failed;
                        var deadline = DateTime.UtcNow.AddSeconds(30);
                        while (status.dwCurrentState != ServiceNative.ServiceStopped)
                        {
                            if (DateTime.UtcNow > deadline) return RevertOutcome.Failed;
                            Thread.Sleep(150);
                            ServiceNative.QueryServiceStatus(svc, out status);
                        }
                        var check = new ServiceManager().Read(Before.Name);
                        return check.WasRunning ? RevertOutcome.Failed : RevertOutcome.Restored;
                    }
                    finally { ServiceNative.CloseServiceHandle(svc); }
                }
                finally { ServiceNative.CloseServiceHandle(sc); }
            }
            catch { return RevertOutcome.Failed; }
        }
        return RevertOutcome.Conflict;
    }
}
