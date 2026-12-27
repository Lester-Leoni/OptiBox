using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wc.Core.Status;

/// <summary>W1: one sample of system load. All sizes are bytes. <see cref="CpuPercent"/> is the
/// average over the interval since the previous sample (0 on the very first call).</summary>
public sealed record SystemLoadSnapshot(
    ulong TotalRamBytes,
    ulong AvailableRamBytes,
    ulong UsedRamBytes,
    ulong CommitTotalBytes,
    ulong CommitLimitBytes,
    ulong CachedBytes,
    double CpuPercent,
    long SystemDriveFreeBytes,
    long SystemDriveTotalBytes,
    DateTime SampledUtc,
    double? DiskBusyPercent = null,
    double NetworkBytesPerSec = 0)
{
    public double RamUsedPercent => TotalRamBytes == 0 ? 0 : UsedRamBytes * 100.0 / TotalRamBytes;
}

/// <summary>W1: OptiBox Pulse data source. Uses only documented Win32 APIs
/// (GlobalMemoryStatusEx, GetPerformanceInfo, GetSystemTimes) and DriveInfo - no WMI, no
/// third-party libraries, no "RAM boost" actions. One instance is meant to be polled from a
/// single thread once per second; <see cref="Sample"/> is cheap and allocation-free apart from
/// the snapshot record.</summary>
public sealed class SystemLoadSampler : IDisposable
{
    private readonly object _gate = new();
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;
    private readonly string _systemDrive;
    private readonly PdhDiskSampler _disk = new();
    private readonly NetworkRateSampler _network = new();

    public SystemLoadSampler(string? systemDrive = null)
    {
        _systemDrive = string.IsNullOrWhiteSpace(systemDrive)
            ? Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\"
            : systemDrive;
    }

    public SystemLoadSnapshot Sample()
    {
        lock (_gate)
        {
            var (total, available) = ReadMemory();
            var (commitTotal, commitLimit, cached) = ReadPerformanceInfo();
            var cpu = ReadCpuPercent();
            var (free, size) = ReadDrive(_systemDrive);
            var used = total > available ? total - available : 0;
            return new SystemLoadSnapshot(total, available, used, commitTotal, commitLimit, cached,
                cpu, free, size, DateTime.UtcNow, _disk.Sample(), _network.SampleBytesPerSecond());
        }
    }

    public void Dispose() => _disk.Dispose();

    private double ReadCpuPercent()
    {
        if (!GetSystemTimes(out var idleTime, out var kernelTime, out var userTime)) return 0;
        var idle = ToUlong(idleTime);
        var kernel = ToUlong(kernelTime);
        var user = ToUlong(userTime);
        if (!_hasCpuBaseline)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuBaseline = true;
            return 0;
        }
        var percent = UsagePercent(_prevIdle, _prevKernel, _prevUser, idle, kernel, user);
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;
        return percent;
    }

    /// <summary>Pure calculation (unit-testable): kernel time includes idle time, so
    /// busy = (Δkernel + Δuser - Δidle) / (Δkernel + Δuser).</summary>
    public static double UsagePercent(ulong prevIdle, ulong prevKernel, ulong prevUser,
        ulong idle, ulong kernel, ulong user)
    {
        var dIdle = idle >= prevIdle ? idle - prevIdle : 0;
        var dKernel = kernel >= prevKernel ? kernel - prevKernel : 0;
        var dUser = user >= prevUser ? user - prevUser : 0;
        var total = dKernel + dUser;
        if (total == 0) return 0;
        var busy = total > dIdle ? total - dIdle : 0;
        return Math.Clamp(busy * 100.0 / total, 0, 100);
    }

    private static ulong ToUlong(FILETIME ft) => ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    private static (ulong Total, ulong Available) ReadMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status)) return (0, 0);
        return (status.ullTotalPhys, status.ullAvailPhys);
    }

    private static (ulong CommitTotal, ulong CommitLimit, ulong Cached) ReadPerformanceInfo()
    {
        if (!GetPerformanceInfo(out var info, (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>()))
            return (0, 0, 0);
        var page = (ulong)info.PageSize;
        return ((ulong)info.CommitTotal * page, (ulong)info.CommitLimit * page, (ulong)info.SystemCache * page);
    }

    private static (long Free, long Total) ReadDrive(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return (0, 0);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch
        {
            return (0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public IntPtr CommitTotal;
        public IntPtr CommitLimit;
        public IntPtr CommitPeak;
        public IntPtr PhysicalTotal;
        public IntPtr PhysicalAvailable;
        public IntPtr SystemCache;
        public IntPtr KernelTotal;
        public IntPtr KernelPaged;
        public IntPtr KernelNonpaged;
        public IntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);
}

/// <summary>W2: one process row for the process manager. WorkingSetBytes is honestly named
/// "рабочий набор" (it includes shared pages), not "private RAM".</summary>
public sealed record ProcessRow(int Pid, string Name, long WorkingSetBytes, long PrivateBytes,
    DateTime? StartTimeUtc, bool IsProtected, double CpuPercent = 0, string ImagePath = "",
    string Signature = "");

/// <summary>W2: read-only process list plus guarded termination. Only processes of the current
/// user are listed as terminable; system-critical images are refused before any handle is opened.
/// Termination is done in-process without elevation (asInvoker), re-verifying PID + name +
/// start time to close the PID-reuse race.</summary>
public enum ProcessSortOrder
{
    WorkingSet,
    PrivateBytes,
}

/// <summary>Minimal abstraction for graceful window close: deliberately has NO Kill method,
/// so graceful close can never fall back to forced termination.</summary>
internal interface IGracefulProcess : IDisposable
{
    string Name { get; }
    DateTime? StartTimeUtc { get; }
    bool CloseMainWindow();
    bool WaitForExit(int milliseconds);
}

public static class ProcessService
{
    /// <summary>Images that must never be terminated from here: killing them bugchecks or
    /// logs the session out. Matched case-insensitively without the ".exe" suffix.</summary>
    public static readonly IReadOnlySet<string> ProtectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass",
        "lsaiso", "svchost", "dwm", "explorer", "fontdrvhost", "sihost", "taskhostw", "ctfmon",
        "spoolsv", "audiodg", "msmpeng", "nissrv", "securityhealthservice", "securityhealthsystray",
        "smartscreen", "wudfhost", "dllhost", "runtimebroker", "searchhost", "startmenuexperiencehost",
        "shellexperiencehost", "textinputhost", "applicationframehost", "systemsettings", "lockapp",
        "logonui", "consent", "wlanext", "msdtc", "trustedinstaller", "tiworker", "wuauclt",
        "microsoftedgeupdate", "backgroundtaskhost", "sppsvc", "winlogon",
    };

    public static bool IsProtectedName(string? name)
    {
        var stem = (name ?? "").Trim();
        if (stem.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) stem = stem[..^4];
        return ProtectedNames.Contains(stem);
    }

    public static IReadOnlyList<ProcessRow> List(int max = 300, ProcessSortOrder sort = ProcessSortOrder.WorkingSet)
    {
        var rows = new List<ProcessRow>();
        Process[] all;
        try { all = Process.GetProcesses(); }
        catch { return rows; }
        foreach (var p in all)
        {
            try
            {
                var name = SafeName(p);
                DateTime? started = null;
                try { started = p.StartTime.ToUniversalTime(); } catch { /* protected process */ }
                long ws = 0, priv = 0;
                try { ws = p.WorkingSet64; } catch { }
                try { priv = p.PrivateMemorySize64; } catch { }
                rows.Add(new ProcessRow(p.Id, name, ws, priv, started, IsProtectedName(name)));
            }
            catch { /* process exited while enumerating */ }
            finally { p.Dispose(); }
        }
        var ordered = sort == ProcessSortOrder.PrivateBytes
            ? rows.OrderByDescending(r => r.PrivateBytes).ThenByDescending(r => r.WorkingSetBytes)
            : rows.OrderByDescending(r => r.WorkingSetBytes).ThenByDescending(r => r.PrivateBytes);
        return ordered.ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(max, 1, 2000)).ToArray();
    }

    private static string SafeName(Process p)
    {
        try { return p.ProcessName; } catch { return "?"; }
    }

    /// <summary>W2: CPU deltas + image path + signature status (two snapshots over
    /// <paramref name="intervalMs"/>; call off the UI thread).</summary>
    public static IReadOnlyList<ProcessRow> ListWithCpu(int max = 300, int intervalMs = 200) =>
        ProcessSampler.Sample(max, intervalMs);

    /// <summary>Terminates one process after re-verifying that the PID still belongs to the same
    /// image and start time the user saw. Returns an honest (ok, detail) pair.</summary>
    public static (bool Ok, string Detail) Terminate(int pid, string expectedName, DateTime? expectedStartUtc, bool force = false)
    {
        if (pid <= 0 || pid == Environment.ProcessId)
            return (false, Loc.Tr("Нельзя завершить этот процесс."));
        if (IsProtectedName(expectedName))
            return (false, Loc.Tr($"Процесс «{expectedName}» защищён: его завершение небезопасно для Windows."));

        Process? proc = null;
        try
        {
            proc = Process.GetProcessById(pid);
            var liveName = SafeName(proc);
            if (!string.Equals(liveName, expectedName, StringComparison.OrdinalIgnoreCase))
                return (false, Loc.Tr("PID уже принадлежит другому процессу — обновите список."));
            if (expectedStartUtc is { } seen)
            {
                DateTime liveStart;
                try { liveStart = proc.StartTime.ToUniversalTime(); }
                catch { return (false, Loc.Tr("Нет доступа к сведениям о процессе — завершение отменено.")); }
                if (Math.Abs((liveStart - seen).TotalSeconds) > 1)
                    return (false, Loc.Tr("Процесс был перезапущен с тем же PID — обновите список."));
            }
            if (force)
            {
                proc.Kill(entireProcessTree: false);
            }
            else
            {
                try { proc.CloseMainWindow(); } catch { /* no window */ }
                if (!proc.WaitForExit(2000))
                    proc.Kill(entireProcessTree: false);
            }
            if (!proc.WaitForExit(5000))
                return (false, Loc.Tr("Процесс ещё завершается — повторите проверку."));
            return (true, Loc.Tr($"Процесс «{expectedName}» (PID {pid}) завершён."));
        }
        catch (ArgumentException)
        {
            return (true, Loc.Tr("Процесс уже завершён."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, Loc.Tr($"Не удалось завершить процесс: {ex.Message}"));
        }
        finally
        {
            proc?.Dispose();
        }
    }

    /// <summary>Plan v3 S2: polite close ONLY — CloseMainWindow + WaitForExit, never Kill.
    /// Re-verifies PID + image name + StartTimeUtc (within 1 s) before asking to close.</summary>
    public static (bool Ok, string Detail) CloseGracefully(int pid, string expectedName,
        DateTime? expectedStartUtc, int gracefulTimeoutMs = 4000) =>
        CloseGracefullyCore(pid, expectedName, expectedStartUtc, gracefulTimeoutMs, OpenGracefulProcess);

    internal static (bool Ok, string Detail) CloseGracefullyCore(int pid, string expectedName,
        DateTime? expectedStartUtc, int gracefulTimeoutMs, Func<int, IGracefulProcess?> openProcess)
    {
        if (pid <= 0 || pid == Environment.ProcessId)
            return (false, Loc.Tr("Нельзя завершить этот процесс."));
        if (IsProtectedName(expectedName))
            return (false, Loc.Tr($"Процесс «{expectedName}» защищён: его завершение небезопасно для Windows."));

        var timeout = Math.Clamp(gracefulTimeoutMs, 250, 60_000);
        IGracefulProcess? proc;
        try
        {
            proc = openProcess(pid);
        }
        catch (ArgumentException)
        {
            return (true, Loc.Tr("Процесс уже завершён."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, Loc.Tr($"Не удалось завершить процесс: {ex.Message}"));
        }

        if (proc is null) return (true, Loc.Tr("Процесс уже завершён."));
        using (proc)
        {
            try
            {
                if (!string.Equals(proc.Name, expectedName, StringComparison.OrdinalIgnoreCase))
                    return (false, Loc.Tr("PID уже принадлежит другому процессу — обновите список."));
                if (expectedStartUtc is { } seen)
                {
                    if (proc.StartTimeUtc is not { } liveStart)
                        return (false, Loc.Tr("Нет доступа к сведениям о процессе — завершение отменено."));
                    if (Math.Abs((liveStart - seen).TotalSeconds) > 1)
                        return (false, Loc.Tr("Процесс был перезапущен с тем же PID — обновите список."));
                }

                bool closeSent;
                try { closeSent = proc.CloseMainWindow(); }
                catch { closeSent = false; }
                if (!closeSent)
                    return (false, Loc.Tr($"У процесса «{expectedName}» нет открытого главного окна для мягкого закрытия. Принудительное завершение не выполнялось."));

                if (!proc.WaitForExit(timeout))
                    return (false, Loc.Tr("Процесс не закрылся мягко (возможно, ждёт сохранения или диалога). Принудительное завершение не выполнялось."));
                return (true, Loc.Tr($"Процесс «{expectedName}» (PID {pid}) завершён."));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return (false, Loc.Tr($"Не удалось завершить процесс: {ex.Message}"));
            }
        }
    }

    private static IGracefulProcess? OpenGracefulProcess(int pid) =>
        new ProcessGracefulAdapter(Process.GetProcessById(pid));

    private sealed class ProcessGracefulAdapter(Process process) : IGracefulProcess
    {
        public string Name => SafeName(process);
        public DateTime? StartTimeUtc
        {
            get { try { return process.StartTime.ToUniversalTime(); } catch { return null; } }
        }
        public bool CloseMainWindow() => process.CloseMainWindow();
        public bool WaitForExit(int milliseconds)
        {
            try { return process.WaitForExit(milliseconds); }
            catch (InvalidOperationException) { return true; }
        }
        public void Dispose() => process.Dispose();
    }
}
