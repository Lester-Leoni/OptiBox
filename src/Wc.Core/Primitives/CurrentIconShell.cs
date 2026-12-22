using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Wc.Core.Changes;
using Wc.Core.Platform;

namespace Wc.Core.Primitives;

internal sealed class CurrentIconShell : IIconShell
{
    public bool Managed => DesktopIcons.IsManaged;
    public bool Hidden => DesktopIcons.IsHidden();
    public ChangeKind Show() => DesktopIcons.Show(new ChangeSet()).Kind;
    public IconObservation Inspect(string path) => LocalIconFile.Inspect(path);

    public ShellSession? Current()
    {
        if (!Environment.UserInteractive || UserContext.IsRedirected || NativeProcess.IsElevated()) return null;
        using var impersonating = WindowsIdentity.GetCurrent(ifImpersonating: true);
        if (impersonating is not null) return null;

        var desktop = GetShellWindow();
        if (desktop == 0 || GetWindowThreadProcessId(desktop, out int pid) == 0 || pid <= 0) return null;
        using var current = Process.GetCurrentProcess();
        using var shell = Process.GetProcessById(pid);
        if (current.SessionId <= 0 || current.SessionId != shell.SessionId) return null;
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (!string.Equals(NativeProcess.GetImagePath(pid), explorer, StringComparison.OrdinalIgnoreCase))
            return null;

        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, TokenQuery, out var token)) return null;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var sid = identity.User?.Value;
            if (string.IsNullOrEmpty(sid) || sid != UserContext.CurrentProcessSid()) return null;
            return new(sid, current.SessionId, pid);
        }
    }

    // SHCNE_UPDATEITEM + SHCNF_PATHW: one existing item. Do not use the global
    // association-change event, which also invalidates unrelated thumbnail caches.
    public void RequestRefresh(string path) => SHChangeNotify(0x00002000, 0x0005, path, IntPtr.Zero);

    private const uint QueryLimitedInformation = 0x1000, TokenQuery = 0x0008;

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out int pid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item, nint unused);
}
