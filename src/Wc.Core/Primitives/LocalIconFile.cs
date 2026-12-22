using System.Globalization;
using System.Security.Cryptography;
using Wc.Core.Platform;

namespace Wc.Core.Primitives;

internal static class LocalIconFile
{
    // SHCNF_PATHW has a MAX_PATH limit. No shell namespaces, UNC, devices, streams,
    // shorthand, invisible controls, ambiguous separators or traversal components.
    internal static bool IsPlainPath(string path)
    {
        if (path.Length is < 4 or >= 260 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            return false;
        if (path.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            || path.AsSpan(3).IndexOfAny("/:*?\"<>|") >= 0) return false;
        foreach (string part in path[3..].Split('\\'))
        {
            if (part.Length == 0 || part[^1] is '.' or ' ') return false;
            string stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                    || stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3])))
                return false;
        }
        return true;
    }

    private static bool IsIndirect(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".url" or ".website" or ".scf" or ".pif" or ".library-ms" or ".search-ms" or ".searchconnector-ms"
        or ".appref-ms" or ".settingcontent-ms" or ".rdp";

    internal static IconObservation Inspect(string path)
    {
        try
        {
            if (!IsPlainPath(path) || IsIndirect(path)) return new(null, IconOutcome.Unsupported);
            var state = Stamp(path, IconOutcome.MissingFile);
            if (state.Error != null) return new(null, state.Error);
            if (!string.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase))
                return new(new(path, state.Key!));

            // Never invoke a shortcut, ask the shell to resolve it, or search for its target.
            // Read just this file. Support the ordinary, bounded local LinkInfo subset.
            using var file = SafeFileOps.OpenLocalRead(path);
            if (file.Length is < 76 or > 262144) return new(null, IconOutcome.Unsupported);
            byte[] data = new byte[(int)file.Length];
            file.ReadExactly(data);
            var info = LocalShortcut.TryRead(data);
            if (info is null) return new(null, IconOutcome.Unsupported);
            var target = Stamp(info.Target, IconOutcome.MissingTarget, allowFolder: true);
            if (target.Error != null) return new(null, target.Error);
            string key = $"{state.Key}|{Convert.ToHexString(SHA256.HashData(data))}|{target.Key}";
            if (info.Icon is { } image)
            {
                var icon = Stamp(image, IconOutcome.MissingIcon);
                if (icon.Error != null) return new(null, icon.Error);
                key += "|" + icon.Key;
            }
            return new(new(path, key, info.Target, info.Icon));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException)
        {
            return new(null, IconOutcome.Unknown);
        }
    }

    private static (string? Key, IconOutcome? Error) Stamp(string path, IconOutcome missing, bool allowFolder = false)
    {
        if (!IsPlainPath(path) || IsIndirect(path) ||
            (missing != IconOutcome.MissingFile && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            || new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
            return (null, IconOutcome.Unsupported);

        try
        {
            string current = path[..3];
            FileAttributes attributes = default;
            foreach (var name in path[3..].Split('\\'))
            {
                current = Path.Combine(current, name);
                attributes = File.GetAttributes(current);
                if ((attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes | FileAttributes.Device)) != 0)
                    return (null, IconOutcome.Unsupported);
            }
            bool directory = attributes.HasFlag(FileAttributes.Directory);
            if (directory && !allowFolder) return (null, IconOutcome.Unsupported);
            FileSystemInfo item = directory ? new DirectoryInfo(path) : new FileInfo(path);
            item.Refresh();
            if (!item.Exists) return (null, IconOutcome.Unknown);
            return ($"{item.CreationTimeUtc.Ticks}:{item.LastWriteTimeUtc.Ticks}:{(item as FileInfo)?.Length}:{attributes}", null);
        }
        catch (FileNotFoundException) { return (null, missing); }
        catch (DirectoryNotFoundException) { return (null, missing); }
    }
}
