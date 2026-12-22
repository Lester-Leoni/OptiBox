using System.Runtime.InteropServices;

namespace Wc.Core.Platform;

/// <summary>Process identity helpers for the agent's caller binding (audit H-1):
/// the elevated agent must prove it was started by the OptiBox UI, not by a
/// rogue local process that crafted its own jobs.json and UAC prompt.</summary>
public static class NativeProcess
{
    /// <summary>Real parent PID of the current process (InheritedFromUniqueProcessId),
    /// or null when it cannot be determined. UAC preserves the original caller as the
    /// parent of the elevated process, so the agent's parent is the UI that spawned it.</summary>
    public static int? GetParentProcessId()
    {
        try
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            var status = NtQueryInformationProcess(GetCurrentProcess(), ProcessBasicInformation,
                ref pbi, (uint)Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
            return status == 0 && pbi.InheritedFromUniqueProcessId != IntPtr.Zero
                ? (int)pbi.InheritedFromUniqueProcessId
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Image path of the given process, null when it cannot be read (exited or denied).</summary>
    public static string? GetImagePath(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when the current process token carries the Administrators role
    /// (i.e. it is actually elevated, not a filtered admin token).</summary>
    public static bool IsElevated()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private const int ProcessBasicInformation = 0;

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr hProcess, int infoClass, ref PROCESS_BASIC_INFORMATION info,
        uint size, out uint returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_1;
        public IntPtr Reserved2_2;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }
}
