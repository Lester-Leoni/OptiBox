using System.Runtime.InteropServices;

namespace Wc.Core.Clean;

public enum ProbeResult { Deletable, Locked, NotFound, Denied }

/// <summary>
/// TryGetDeletableSize-style probe (FluentCleaner pattern, verified at
/// CleaningService.cs:409-415): opens the file requesting DELETE access before
/// promising anything, so "free X GB" never includes files that are locked right now.
/// </summary>
public static class DeleteProbe
{
    private const uint FileDeleteAccess = 0x00010000; // DELETE
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    public static ProbeResult Probe(string path)
    {
        var handle = CreateFileW(path, FileDeleteAccess, FileShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (handle != (IntPtr)(-1))
        {
            CloseHandle(handle);
            return ProbeResult.Deletable;
        }
        return Marshal.GetLastWin32Error() switch
        {
            ErrorSharingViolation or ErrorLockViolation => ProbeResult.Locked,
            ErrorFileNotFound or ErrorPathNotFound => ProbeResult.NotFound,
            ErrorAccessDenied => ProbeResult.Denied,
            _ => ProbeResult.Locked, // unknown sharing-ish failure: treat conservatively
        };
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
