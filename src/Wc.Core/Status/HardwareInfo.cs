using System.Runtime.InteropServices;
using Microsoft.Win32;
using Wc.Core.Platform;

namespace Wc.Core.Status;

public sealed record HardwareSnapshot(
    string CpuName,
    int LogicalProcessors,
    ulong TotalRamBytes,
    ulong AvailableRamBytes,
    uint MemoryLoadPercent,
    string[] Gpus,
    string OsCaption,
    TimeSpan Uptime);

/// <summary>Read-only hardware and OS summary via registry and GlobalMemoryStatusEx (no WMI hang risk, no UAC).</summary>
public static class HardwareInfo
{
    private const string CpuRegPath = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
    private const string CurrentVersionRegPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string DisplayClassRegPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public static HardwareSnapshot Read()
    {
        var (totalRam, availRam, loadPct) = ReadMemoryStatus();
        return new HardwareSnapshot(
            ReadCpuName(),
            Environment.ProcessorCount,
            totalRam,
            availRam,
            loadPct,
            ReadGpus(),
            ReadOsCaption(),
            TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64)));
    }

    public static IReadOnlyList<string> ToSummaryLines(HardwareSnapshot hw)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(hw.CpuName))
            lines.Add(Loc.Tr($"Процессор: {hw.CpuName} ({hw.LogicalProcessors} потоков)"));
        if (hw.TotalRamBytes > 0)
        {
            var total = ByteSize.Format((long)Math.Min(long.MaxValue, hw.TotalRamBytes));
            var avail = ByteSize.Format((long)Math.Min(long.MaxValue, hw.AvailableRamBytes));
            lines.Add(Loc.Tr($"Оперативная память: занято {hw.MemoryLoadPercent}% · свободно {avail} из {total}"));
        }
        if (hw.Gpus.Length > 0)
            lines.Add(Loc.Tr($"Видеокарта: {string.Join(" / ", hw.Gpus)}"));
        if (!string.IsNullOrWhiteSpace(hw.OsCaption))
            lines.Add(Loc.Tr($"Система: {hw.OsCaption} · время работы {(int)hw.Uptime.TotalHours} ч {hw.Uptime.Minutes:D2} м"));
        return lines;
    }

    private static string ReadCpuName()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(CpuRegPath, writable: false);
            return (key?.GetValue("ProcessorNameString") as string ?? "").Trim();
        }
        catch { return ""; }
    }

    private static string ReadOsCaption()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(CurrentVersionRegPath, writable: false);
            var name = (key?.GetValue("ProductName") as string ?? "").Trim();
            var disp = (key?.GetValue("DisplayVersion") as string ?? "").Trim();
            var build = (key?.GetValue("CurrentBuildNumber") as string ?? "").Trim();
            return string.Join(" ", new[] { name, disp, build.Length > 0 ? $"({build})" : "" }.Where(s => s.Length > 0));
        }
        catch { return ""; }
    }

    private static string[] ReadGpus()
    {
        var gpus = new List<string>();
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var cls = hklm.OpenSubKey(DisplayClassRegPath, writable: false);
            if (cls is null) return [];
            foreach (var sub in cls.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                try
                {
                    using var dev = cls.OpenSubKey(sub, writable: false);
                    var desc = (dev?.GetValue("DriverDesc") as string ?? "").Trim();
                    if (desc.Length > 0 && !gpus.Contains(desc, StringComparer.OrdinalIgnoreCase))
                        gpus.Add(desc);
                }
                catch { /* skip single unreadable adapter key */ }
            }
        }
        catch { /* non-fatal */ }
        return gpus.ToArray();
    }

    private static (ulong Total, ulong Avail, uint LoadPercent) ReadMemoryStatus()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref ms)
            ? (ms.ullTotalPhys, ms.ullAvailPhys, ms.dwMemoryLoad)
            : (0, 0, 0);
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
