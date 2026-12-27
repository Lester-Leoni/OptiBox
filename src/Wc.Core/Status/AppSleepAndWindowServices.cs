using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Wc.Core.Platform;

namespace Wc.Core.Status;

// ---------------- F9: Per-app Sleep grouper (Run + ScheduledTasks + Services) ----------------

public sealed record AppSleepHook(string Kind, string Target, bool Enabled, string Detail);

public sealed record AppSleepGroup(string AppKey, string DisplayName, IReadOnlyList<AppSleepHook> Hooks)
{
    public bool AnyEnabled => Hooks.Any(h => h.Enabled);
}

/// <summary>F9: groups startup entries, scheduled tasks and non-protected services by app token
/// so the user can review and pause background hooks per application via existing journaled broker
/// capabilities (SetStartupEntry / SetStartupTask / SetServiceStartup).</summary>
public static class AppSleepService
{
    public static IReadOnlyList<AppSleepGroup> GroupByApp(IEnumerable<AppSleepHook> hooks)
    {
        var groups = new Dictionary<string, (string Display, List<AppSleepHook> Items)>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in hooks ?? [])
        {
            if (h is null || string.IsNullOrWhiteSpace(h.Detail)) continue;
            var key = NormalizeKey(h.Detail);
            if (key.Length < 2) continue;
            if (!groups.TryGetValue(key, out var g))
                groups[key] = g = (h.Detail.Trim(), []);
            g.Items.Add(h);
        }
        return groups
            .Where(kv => kv.Value.Items.Count > 0)
            .OrderByDescending(kv => kv.Value.Items.Count)
            .ThenBy(kv => kv.Value.Display, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new AppSleepGroup(kv.Key, kv.Value.Display, kv.Value.Items.ToArray()))
            .ToArray();
    }

    internal static string NormalizeKey(string text)
    {
        var s = (text ?? "").Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}

// ---------------- F10: Shell Extensions & SendTo inventory ----------------

public sealed record ShellExtensionRow(string Scope, string Name, string Clsid, bool IsBlocked);

/// <summary>F10: read-only inventory of Explorer ContextMenuHandlers and SendTo items, plus
/// reversible blocking using Windows' documented HKCU\...\Shell Extensions\Blocked key.</summary>
public static class ShellExtensionService
{
    public const string BlockedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";

    public static IReadOnlyList<ShellExtensionRow> ReadContextMenuHandlers()
    {
        var blocked = ReadBlockedClsids();
        var list = new List<ShellExtensionRow>();
        var roots = new[]
        {
            ("Directory", @"Directory\shellex\ContextMenuHandlers"),
            ("Folder", @"Folder\shellex\ContextMenuHandlers"),
            ("AllFiles", @"*\shellex\ContextMenuHandlers"),
            ("Bg", @"Directory\Background\shellex\ContextMenuHandlers"),
        };
        foreach (var (scope, sub) in roots)
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey(sub);
                if (key is null) continue;
                foreach (var name in key.GetSubKeyNames().Take(100))
                {
                    try
                    {
                        using var h = key.OpenSubKey(name);
                        var clsid = (h?.GetValue("") as string ?? "").Trim();
                        if (string.IsNullOrEmpty(clsid) && Guid.TryParse(name, out _)) clsid = name;
                        var isBlocked = !string.IsNullOrEmpty(clsid) && blocked.Contains(clsid);
                        list.Add(new ShellExtensionRow(scope, name, clsid, isBlocked));
                    }
                    catch { }
                }
            }
            catch { }
        }
        return list.OrderBy(x => x.Scope, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<string> ReadSendToItems()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\SendTo");
            if (!Directory.Exists(dir) || SafeFileOps.IsReparsePoint(dir)) return [];
            return Directory.EnumerateFiles(dir)
                .Where(f => !SafeFileOps.IsReparsePoint(f))
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch { return []; }
    }

    public static HashSet<string> ReadBlockedClsids()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(BlockedKeyPath);
            if (key is null) return set;
            foreach (var name in key.GetValueNames())
                if (Guid.TryParse(name.Trim(), out _)) set.Add(name.Trim());
        }
        catch { }
        return set;
    }
}

// ---------------- F11: Win11 Efficiency Mode (EcoQoS) & PriorityClass ----------------

/// <summary>F11: applies standard Win32 EcoQoS (Efficiency Mode) or BelowNormal/Normal priority
/// after re-verifying PID, process name and StartTimeUtc (zero kernel drivers, protected names refused).</summary>
public static class ProcessTuningService
{
    public static (bool Ok, string Detail) SetPriority(ProcessRow target, ProcessPriorityClass priority)
    {
        if (target.IsProtected || ProcessService.IsProtectedName(target.Name))
            return (false, Loc.Tr("Системный процесс защищён от изменения приоритета."));
        if (priority is not (ProcessPriorityClass.Normal or ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle))
            return (false, Loc.Tr("Допустимы только приоритеты Normal, BelowNormal и Idle."));
        try
        {
            using var p = Process.GetProcessById(target.Pid);
            if (!VerifyIdentity(p, target, out var why)) return (false, why);
            p.PriorityClass = priority;
            return (true, Loc.Tr($"Приоритет процесса «{target.Name}» установлен: {priority}."));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, ex.Message);
        }
    }

    public static (bool Ok, string Detail) SetEfficiencyMode(ProcessRow target, bool enable)
    {
        if (target.IsProtected || ProcessService.IsProtectedName(target.Name))
            return (false, Loc.Tr("Системный процесс защищён от изменения режима эффективности."));
        try
        {
            using var p = Process.GetProcessById(target.Pid);
            if (!VerifyIdentity(p, target, out var why)) return (false, why);
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = 1,
                ControlMask = 0x1, // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
                StateMask = enable ? 0x1u : 0u,
            };
            var ok = SetProcessInformation(p.Handle, ProcessPowerThrottling, ref state,
                (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
            if (!ok)
                return (false, Loc.Tr("Windows не применила режим эффективности (EcoQoS) к этому процессу."));
            if (enable)
            {
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            }
            return (true, enable
                ? Loc.Tr($"Режим эффективности (EcoQoS) включён для «{target.Name}».")
                : Loc.Tr($"Режим эффективности (EcoQoS) выключен для «{target.Name}»."));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (false, ex.Message);
        }
    }

    private static bool VerifyIdentity(Process p, ProcessRow expected, out string reason)
    {
        reason = "";
        if (!string.Equals(p.ProcessName, expected.Name, StringComparison.OrdinalIgnoreCase))
        { reason = Loc.Tr("PID уже принадлежит другому процессу — обновите список."); return false; }
        if (expected.StartTimeUtc is { } expStart)
        {
            DateTime liveStart;
            try { liveStart = p.StartTime.ToUniversalTime(); }
            catch { reason = Loc.Tr("Нет доступа к сведениям о процессе — завершение отменено."); return false; }
            if (Math.Abs((liveStart - expStart).TotalSeconds) > 2)
            { reason = Loc.Tr("Процесс был перезапущен с тем же PID — обновите список."); return false; }
        }
        return true;
    }

    private const int ProcessPowerThrottling = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation, uint processInformationSize);
}

// ---------------- F14: Window picker / inspector (Hunter Mode read-only) ----------------

public sealed record InspectedWindowInfo(int Pid, string ProcessName, string WindowTitle,
    string ImagePath, string Signature, long PrivateBytes, bool Protected);

/// <summary>F14: inspects the process behind any screen coordinate (WindowFromPoint). Read-only —
/// never kills or injects into the target process.</summary>
public static class WindowInspectorService
{
    public static InspectedWindowInfo? InspectAtScreenPoint(int screenX, int screenY)
    {
        var hwnd = WindowFromPoint(new POINT { X = screenX, Y = screenY });
        if (hwnd == IntPtr.Zero) return null;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;

        var titleSb = new StringBuilder(256);
        _ = GetWindowTextW(hwnd, titleSb, titleSb.Capacity);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            var name = p.ProcessName;
            string path = "";
            try { path = p.MainModule?.FileName ?? ""; } catch { }
            long priv = 0;
            try { priv = p.PrivateMemorySize64; } catch { }
            var sig = string.IsNullOrEmpty(path) ? "" : ProcessSampler.SignatureStatusForPath(path);
            return new InspectedWindowInfo((int)pid, name, titleSb.ToString(), path, sig, priv,
                ProcessService.IsProtectedName(name));
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
}
