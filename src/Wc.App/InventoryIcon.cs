using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Wc.Core.Applications;

namespace Wc.App;

internal static class InventoryIcon
{
    // No associated application invocation, file association, COM icon handler or shell open.
    // Unsupported / untrusted locations use the same neutral glyph as an absent icon.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string file, int index, out IntPtr large, IntPtr small, uint count);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    internal static bool SmallPng(ReadOnlySpan<byte> header) =>
        header.Length >= 24 && header[0] == 137 && header[1..8].SequenceEqual("PNG\r\n\x1a\n"u8) &&
        header[12..16].SequenceEqual("IHDR"u8) &&
        BinaryPrimitives.ReadUInt32BigEndian(header[16..]) is > 0 and <= 512 &&
        BinaryPrimitives.ReadUInt32BigEndian(header[20..]) is > 0 and <= 512;

    internal static Bitmap? Read(AppImage image)
    {
        try
        {
            using var input = AppFiles.OpenImage(image);
            if (input == null || input.Length is <= 0 or > 134217728) return null;
            if (image.File.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                if (input.Length > 1048576) return null;
                Span<byte> header = stackalloc byte[24];
                input.ReadExactly(header);
                if (!SmallPng(header)) return null;
                input.Position = 0;
                using var decoded = Image.FromStream(input, false, true);
                return new Bitmap(decoded, 32, 32);
            }
            if (image.File.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && input.Length > 1048576) return null;
            IntPtr icon = IntPtr.Zero;
            try
            {
                if (ExtractIconExW(image.File, image.Index, out icon, IntPtr.Zero, 1) != 1 || icon == IntPtr.Zero)
                    return null;
                using var wrapped = Icon.FromHandle(icon);
                return wrapped.ToBitmap();
            }
            finally { if (icon != IntPtr.Zero) DestroyIcon(icon); }
        }
        catch (Exception e) when (e is not (StackOverflowException or AccessViolationException)) { return null; }
    }

    internal static Bitmap Neutral()
    {
        var image = new Bitmap(32, 32);
        using var g = Graphics.FromImage(image);
        g.Clear(Color.Transparent);
        WcIcons.Draw(g, WcIconKind.Apps, new Rectangle(3, 3, 26, 26), UiTheme.Muted);
        return image;
    }
}
