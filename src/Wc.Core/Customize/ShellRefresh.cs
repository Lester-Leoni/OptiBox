using System.Runtime.InteropServices;

namespace Wc.Core.Customize;

/// <summary>
/// Non-destructive Windows Shell notification helpers for UI/Explorer customization changes.
/// Broadcasts WM_SETTINGCHANGE / WM_THEMECHANGED / SHChangeNotify with short timeouts
/// instead of forcibly killing explorer.exe.
/// </summary>
public static class ShellRefresh
{
    private static readonly IntPtr HwndBroadcast = new(0xffff);
    private const uint WmSettingChange = 0x001A;
    private const uint WmThemeChanged = 0x031A;
    private const uint WmCommand = 0x0111;
    private const uint SmtoAbortIfHung = 0x0002;
    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfFlush = 0x1000;
    private static readonly IntPtr DesktopRefreshCmd = new(0x7103);

    public static void Apply(CustomizeRefreshScope scope)
    {
        if (scope == CustomizeRefreshScope.None || !OperatingSystem.IsWindows())
            return;

        if ((scope & CustomizeRefreshScope.Settings) != 0)
        {
            BroadcastSettingChange("Environment");
            BroadcastSettingChange("ShellState");
        }

        if ((scope & CustomizeRefreshScope.TaskbarSettings) != 0)
            BroadcastSettingChange("TraySettings");

        if ((scope & CustomizeRefreshScope.Theme) != 0)
        {
            BroadcastSettingChange("ImmersiveColorSet");
            _ = SendMessageTimeout(HwndBroadcast, WmThemeChanged, IntPtr.Zero, IntPtr.Zero,
                SmtoAbortIfHung, 400, out _);
        }

        if ((scope & (CustomizeRefreshScope.Associations | CustomizeRefreshScope.DesktopIcons)) != 0)
        {
            try { SHChangeNotify(ShcneAssocChanged, ShcnfFlush, IntPtr.Zero, IntPtr.Zero); }
            catch { /* best-effort */ }
        }

        if ((scope & CustomizeRefreshScope.DesktopIcons) != 0)
            RefreshDesktopShellView();
    }

    private static void BroadcastSettingChange(string area)
    {
        try
        {
            _ = SendMessageTimeout(HwndBroadcast, WmSettingChange, IntPtr.Zero, area,
                SmtoAbortIfHung, 400, out _);
        }
        catch { /* best-effort */ }
    }

    private static void RefreshDesktopShellView()
    {
        try
        {
            var progman = FindWindow("Progman", null);
            var defView = progman != IntPtr.Zero ? FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) : IntPtr.Zero;
            if (defView == IntPtr.Zero)
            {
                EnumWindows((hwnd, _) =>
                {
                    var view = FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (view == IntPtr.Zero) return true;
                    defView = view;
                    return false;
                }, IntPtr.Zero);
            }
            if (defView != IntPtr.Zero)
                _ = SendMessageTimeout(defView, WmCommand, DesktopRefreshCmd, IntPtr.Zero, SmtoAbortIfHung, 400, out _);
        }
        catch { /* best-effort */ }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, string? lParam,
        uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string? lclassName, string? windowTitle);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
}
