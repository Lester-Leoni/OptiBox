using System.Buffers.Binary;
using System.Text;

namespace Wc.Core.Primitives;

// [MS-SHLLINK] 2.1–2.4. This is an offline *hint*, not a general resolver:
// a stored local path can be stale even when Windows can still resolve a link.
// Unsupported fields, redirects and ambiguous encodings have no automated fallback.
internal sealed record LocalShortcut(string Target, string? Icon)
{
    private const uint HasIdList = 1, HasLinkInfo = 2, HasIcon = 0x40, IsUnicode = 0x80;
    private const uint AlternateTargets = 0x100 | 0x200 | 0x1000 | 0x4000 | 0x02000000;
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    internal static LocalShortcut? TryRead(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 76 or > 262144 || U32(data) != 76 || new Guid(data.Slice(4, 16)) != ShellLinkClass)
            return null;
        uint flags = U32(data[20..]);
        if ((flags & HasLinkInfo) == 0 || (flags & AlternateTargets) != 0) return null;
        int start = 76;
        if ((flags & HasIdList) != 0)
        {
            if (data.Length < 78) return null;
            start += 2 + BinaryPrimitives.ReadUInt16LittleEndian(data[76..]);
        }
        if (start > data.Length - 28) return null;
        var info = data[start..];
        uint size = U32(info), header = U32(info[4..]);
        if (size > info.Length || header >= size || (header != 28 && header < 36)
            || U32(info[8..]) != 1 || U32(info[20..]) != 0) return null;
        info = info[..(int)size];
        uint volume = U32(info[12..]);
        if (volume < header || volume > size - 16) return null;
        uint volumeSize = U32(info[(int)volume..]);
        if (volumeSize < 16 || volumeSize > size - volume || U32(info[((int)volume + 4)..]) != 3)
            return null; // not stored on a fixed drive
        bool wide = header >= 36;
        string? target = ReadZ(info, header, U32(info[(wide ? 28 : 16)..]), wide);
        if (target == null || !LocalIconFile.IsPlainPath(target) ||
            ReadZ(info, header, U32(info[(wide ? 32 : 24)..]), wide) != "") return null;

        string? icon = null;
        if ((flags & HasIcon) != 0)
        {
            bool unicode = (flags & IsUnicode) != 0;
            var strings = data[(start + (int)size)..];
            for (uint bit = 4; bit <= HasIcon; bit <<= 1)
            {
                if ((flags & bit) == 0) continue;
                if (strings.Length < 2) return null;
                int bytes = BinaryPrimitives.ReadUInt16LittleEndian(strings) * (unicode ? 2 : 1);
                if (bytes > strings.Length - 2) return null;
                if (bit == HasIcon && bytes != 0)
                {
                    icon = Decode(strings.Slice(2, bytes), unicode);
                    if (icon is null || !LocalIconFile.IsPlainPath(icon)) return null;
                }
                strings = strings[(2 + bytes)..];
            }
        }
        return new(target, icon);
    }

    private static uint U32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32LittleEndian(data);

    private static string? ReadZ(ReadOnlySpan<byte> data, uint header, uint offset, bool wide)
    {
        if (offset < header || offset >= data.Length) return null;
        var value = data[(int)offset..];
        int step = wide ? 2 : 1;
        for (int n = 0; n <= value.Length - step && n < 260 * step; n += step)
            if (value[n] == 0 && (!wide || value[n + 1] == 0)) return Decode(value[..n], wide);
        return null;
    }

    private static string? Decode(ReadOnlySpan<byte> bytes, bool wide)
    {
        if (!wide) return bytes.ContainsAnyExceptInRange((byte)0, (byte)127) ? null : Encoding.ASCII.GetString(bytes);
        try { return Utf16.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }
}
