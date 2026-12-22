using System.Globalization;

namespace Wc.Core.Platform;

/// <summary>P1-3: one human size format for lists and logs (bytes are honest; the
/// suffix changes with magnitude so "сессий в журнале" and app sizes read alike).</summary>
public static class ByteSize
{
    public static string Format(long bytes)
    {
        if (bytes < 0) return Loc.Tr("н/д");
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + Loc.Tr(" Б");
        double b = bytes;
        // P1-8: numbers follow the interface language (ev-Loc.Culture), not the OS locale, so an
        // English window shows "106.4 GB" and a Russian one "106,4 ГБ".
        var culture = Loc.Culture;
        if (b < 1024 * 1024) return (b / 1024).ToString("F0", culture) + Loc.Tr(" КБ");
        if (b < 1024L * 1024 * 1024) return (b / 1024 / 1024).ToString("F1", culture) + Loc.Tr(" МБ");
        return (b / 1024 / 1024 / 1024).ToString("F2", culture) + Loc.Tr(" ГБ");
    }
}
