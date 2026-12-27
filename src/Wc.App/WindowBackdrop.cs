using System.Runtime.InteropServices;

namespace Wc.App;

/// <summary>
/// Safe DWM visual polish for Windows 11 (build 22000+ rounded corners, 22621+ Mica backdrop).
/// Silently degrades to solid themed surfaces on Windows 10 (19041+), High Contrast, or custom hosts.
/// </summary>
internal static class WindowBackdrop
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtNone = 1;
    private const int DwmsbtMainWindow = 2; // Mica

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    internal static bool SupportsRoundedCorners => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    internal static bool SupportsMica => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    internal static void ApplyRoundedCorners(Form form)
    {
        if (!SupportsRoundedCorners || form.IsDisposed || form.Disposing || !form.IsHandleCreated) return;
        try
        {
            var preference = DwmwcpRound;
            _ = DwmSetWindowAttribute(form.Handle, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        }
        catch { /* older Windows / headless hosts */ }
    }

    internal static void ApplyMica(Form form, bool enable = true)
    {
        if (!SupportsMica || form.IsDisposed || form.Disposing || !form.IsHandleCreated) return;
        try
        {
            var backdrop = enable && !SystemInformation.HighContrast ? DwmsbtMainWindow : DwmsbtNone;
            _ = DwmSetWindowAttribute(form.Handle, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
        }
        catch { /* older Windows / headless hosts */ }
    }
}
