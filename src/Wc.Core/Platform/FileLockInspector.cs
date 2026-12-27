using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wc.Core.Platform;

public enum RmAppType
{
    Unknown = 0,
    MainWindow = 1,
    OtherWindow = 2,
    Service = 3,
    Explorer = 4,
    Console = 5,
    Critical = 1000,
}

public sealed record FileLockProcess(
    int Pid,
    DateTime StartTimeUtc,
    string ProcessName,
    string AppName,
    string ServiceName,
    RmAppType AppType,
    bool CanTerminate);

public sealed record FileLockReport(
    string TargetPath,
    int InspectedFiles,
    IReadOnlyList<FileLockProcess> Processes,
    string? Error = null);

/// <summary>Inspects processes locking a file or folder via Windows Restart Manager API (rstrtmgr.dll).
/// Read-only inspection by default; process termination is explicit and blocks critical OS processes.</summary>
public static class FileLockInspector
{
    private const int MaxFolderFiles = 200;
    private const int ErrorMoreData = 234;
    private const int RmRebootReasonNone = 0;

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "LsaIso",
        "svchost", "dwm", "fontdrvhost", "sihost", "Memory Compression", "Registry",
        "MsMpEng", "SecurityHealthService", "NisSrv", "TrustedInstaller", "TiWorker",
    };

    public static FileLockReport Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new("", 0, [], Loc.Tr("Путь не указан."));

        var normalized = path.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(normalized) || normalized.StartsWith(@"\\", StringComparison.Ordinal))
            return new(normalized, 0, [], Loc.Tr("Укажите локальный файл или папку (сетевые и \\\\?\\ пути не поддерживаются)."));

        string[] resources;
        try
        {
            if (File.Exists(normalized))
                resources = [normalized];
            else if (Directory.Exists(normalized))
                resources = CollectDirectoryFiles(normalized);
            else
                return new(normalized, 0, [], Loc.Tr("Файл или папка не найдены."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(normalized, 0, [], ex.Message);
        }

        if (resources.Length == 0)
            return new(normalized, 0, []);

        var key = Guid.NewGuid().ToString("N");
        var rc = RmStartSession(out var handle, 0, key);
        if (rc != 0)
            return new(normalized, resources.Length, [], Loc.Tr($"Restart Manager вернул ошибку {rc}."));

        try
        {
            rc = RmRegisterResources(handle, (uint)resources.Length, resources, 0, null, 0, null);
            if (rc != 0)
                return new(normalized, resources.Length, [], Loc.Tr($"Не удалось зарегистрировать ресурс (код {rc})."));

            uint needed = 0, count = 0, reason = RmRebootReasonNone;
            rc = RmGetList(handle, out needed, ref count, null, ref reason);
            if (rc == 0 || needed == 0)
                return new(normalized, resources.Length, []);
            if (rc != ErrorMoreData)
                return new(normalized, resources.Length, [], Loc.Tr($"Ошибка чтения блокировок (код {rc})."));

            var infos = new RM_PROCESS_INFO[needed];
            count = needed;
            rc = RmGetList(handle, out needed, ref count, infos, ref reason);
            if (rc != 0)
                return new(normalized, resources.Length, [], Loc.Tr($"Ошибка получения списка процессов (код {rc})."));

            var list = new List<FileLockProcess>((int)count);
            var selfPid = Environment.ProcessId;
            for (var i = 0; i < count; i++)
            {
                var info = infos[i];
                var pid = info.Process.dwProcessId;
                var startUtc = FileTimeToUtc(info.Process.ProcessStartTime);
                var procName = "";
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    procName = proc.ProcessName;
                }
                catch { /* process may have exited or denied query */ }

                var canKill = CanTerminateProcess(pid, selfPid, procName, info.ApplicationType);
                list.Add(new FileLockProcess(
                    pid,
                    startUtc,
                    procName,
                    info.strAppName?.Trim() ?? "",
                    info.strServiceShortName?.Trim() ?? "",
                    info.ApplicationType,
                    canKill));
            }
            return new(normalized, resources.Length, list
                .GroupBy(p => p.Pid)
                .Select(g => g.First())
                .OrderBy(p => p.ProcessName.Length > 0 ? p.ProcessName : p.AppName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray());
        }
        finally
        {
            RmEndSession(handle);
        }
    }

    internal static bool CanTerminateProcess(int pid, int selfPid, string processName, RmAppType appType) =>
        pid > 4
        && pid != selfPid
        && appType != RmAppType.Critical
        && !string.IsNullOrWhiteSpace(processName)
        && !ProtectedProcessNames.Contains(processName);

    public static (bool Ok, string Detail) TerminateProcess(FileLockProcess target)
    {
        if (!target.CanTerminate || !CanTerminateProcess(target.Pid, Environment.ProcessId, target.ProcessName, target.AppType))
            return (false, Loc.Tr("Системный или защищённый процесс нельзя завершать."));
        if (target.StartTimeUtc == DateTime.MinValue)
            return (false, Loc.Tr("Нет доступа для проверки времени запуска процесса."));

        try
        {
            using var proc = Process.GetProcessById(target.Pid);
            // Re-verify process name and start time immediately before kill to defeat PID reuse races.
            string liveName;
            try { liveName = proc.ProcessName; }
            catch { return (false, Loc.Tr("Нет доступа для проверки времени запуска процесса.")); }
            if (!string.Equals(liveName, target.ProcessName, StringComparison.OrdinalIgnoreCase)
                || !CanTerminateProcess(target.Pid, Environment.ProcessId, liveName, target.AppType))
                return (false, Loc.Tr("Процесс уже завершился (PID переиспользован)."));

            DateTime liveStart;
            try { liveStart = proc.StartTime.ToUniversalTime(); }
            catch { return (false, Loc.Tr("Нет доступа для проверки времени запуска процесса.")); }
            if (Math.Abs((liveStart - target.StartTimeUtc).TotalSeconds) > 2)
                return (false, Loc.Tr("Процесс уже завершился (PID переиспользован)."));
            if (proc.HasExited)
                return (true, Loc.Tr("Процесс уже завершился."));

            proc.Kill(entireProcessTree: false);
            if (!proc.WaitForExit(3000))
                return (false, Loc.Tr($"Процесс {target.ProcessName} (PID {target.Pid}) ещё завершается — повторите проверку."));
            return (true, Loc.Tr($"Процесс {target.ProcessName} (PID {target.Pid}) завершён."));
        }
        catch (ArgumentException)
        {
            return (true, Loc.Tr("Процесс уже не запущен."));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, Loc.Tr($"Не удалось завершить процесс: {ex.Message}"));
        }
    }

    private static string[] CollectDirectoryFiles(string dir)
    {
        var files = new List<string>(64);
        var pending = new Stack<string>();
        pending.Push(dir);
        while (pending.Count > 0 && files.Count < MaxFolderFiles)
        {
            var current = pending.Pop();
            try
            {
                if (SafeFileOps.IsReparsePoint(current)) continue;
                foreach (var f in Directory.EnumerateFiles(current))
                {
                    if (!SafeFileOps.IsReparsePoint(f)) files.Add(f);
                    if (files.Count >= MaxFolderFiles) break;
                }
                if (files.Count >= MaxFolderFiles) break;
                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    if (!SafeFileOps.IsReparsePoint(sub)) pending.Push(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return files.ToArray();
    }

    private static DateTime FileTimeToUtc(System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        var raw = ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
        return raw > 0 ? DateTime.FromFileTimeUtc(raw) : DateTime.MinValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public RmAppType ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, [In] RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded,
        ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);
}
