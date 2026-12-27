namespace Wc.Core.Clean;

/// <summary>
/// Second line of defense behind the catalog whitelist (Kudu deletion-root guard +
/// BleachBit protected-path warnings). Catalog rules are the ONLY source of deletion
/// targets; this policy additionally rejects anything that looks dangerous even if
/// a rule would resolve to it: volume roots, device namespaces, UNC paths, OS/user
/// profile roots themselves.
/// </summary>
public static class DeletionPathPolicy
{
    public static bool IsAllowed(string path, out string rejectReason) =>
        IsAllowedCore(path, allowTildeInLeaf: false, out rejectReason);

    /// <summary>File-level policy check used by <see cref="SafeDeleter"/>: directory segments
    /// keep the strict 8.3 ban, while a file name may start with '~' (common temp files like
    /// ~DF1234.tmp) as long as it is not a Windows 8.3 short name (e.g. FOO~1.TMP).</summary>
    public static bool IsAllowedFile(string path, out string rejectReason) =>
        IsAllowedCore(path, allowTildeInLeaf: true, out rejectReason);

    private static bool IsAllowedCore(string path, bool allowTildeInLeaf, out string rejectReason)
    {
        rejectReason = "";
        var p = Path.TrimEndingDirectorySeparator(path.Replace('/', '\\'));

        if (!Path.IsPathFullyQualified(p))
        {
            rejectReason = "not a fully qualified absolute path";
            return false;
        }
        if (p.StartsWith(@"\\?\") || p.StartsWith(@"\\."))
        {
            rejectReason = "device namespace path";
            return false;
        }
        if (p.StartsWith(@"\\"))
        {
            rejectReason = "UNC/network path";
            return false;
        }
        // All checks below are prefix comparisons, so the path must already be in its
        // final form: "C:\Users\x\Temp\..\..\..\Windows\System32" would otherwise slip
        // past the Windows-subtree check.
        // W7: exact allowlisted root targets ($WinREAgent, $Windows.~WS, ...) may contain '~'.
        var systemRootTarget = IsSystemRootTarget(p);
        var segments = p.Split('\\');
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment is "." or "..")
            {
                rejectReason = "relative segment ('.' or '..')";
                return false;
            }
            var isLeafFile = allowTildeInLeaf && i == segments.Length - 1;
            // M-8: Win32 strips trailing dots/spaces, so "C:\Windows." opens C:\Windows,
            // and a '~' segment is an 8.3 short name ("WINDOW~1" = Windows). Directories
            // forbid '~' outright; leaf temp files allow '~' (e.g. ~DF*.tmp) unless 8.3.
            if (!systemRootTarget && segment.Length > 0 && (segment.EndsWith('.') || segment.EndsWith(' ')
                || (isLeafFile ? IsShort83Name(segment) : segment.Contains('~'))))
            {
                rejectReason = $"path segment ends with dot/space or uses an 8.3 short name: '{segment}'";
                return false;
            }
        }
        if (p.Any(c => c < 0x20) || p.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 || p.IndexOf(':', 2) >= 0)
        {
            rejectReason = "wildcard, alternate data stream or invalid character";
            return false;
        }
        var root = Path.GetPathRoot(p)?.TrimEnd('\\') ?? "";
        if (string.IsNullOrEmpty(root))
        {
            rejectReason = "no volume root";
            return false;
        }
        // TrimEndingDirectorySeparator deliberately leaves "C:\" intact (it stays a
        // root), so compare on the manually trimmed form too.
        var pNoSep = p.TrimEnd('\\');
        if (string.Equals(pNoSep, root, StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = "volume root";
            return false;
        }

        // W7: Windows.old is NEVER deleted by OptiBox - only measured and handed off to cleanmgr.
        // Checked on every segment: neither the folder itself nor anything below it.
        if (pNoSep.Split('\\').Any(s => string.Equals(s, "Windows.old", StringComparison.OrdinalIgnoreCase)))
        {
            rejectReason = "Windows.old is handled by Windows Disk Cleanup only";
            return false;
        }

        // The whole Windows subtree is off-limits except explicit known-internal
        // cleaning targets (Update cache, Windows Temp).
        var windir = Path.TrimEndingDirectorySeparator(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (windir.Length > 0)
        {
            if (string.Equals(p, windir, StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = "Windows directory itself";
                return false;
            }
            if (p.StartsWith(windir + @"\", StringComparison.OrdinalIgnoreCase))
            {
                var knownInternal = WindowsInternalTargets(windir)
                    .Any(t => p.Equals(t, StringComparison.OrdinalIgnoreCase)
                              || p.StartsWith(t + @"\", StringComparison.OrdinalIgnoreCase));
                if (!knownInternal)
                {
                    rejectReason = "inside Windows directory (not a known internal cleaning target)";
                    return false;
                }
            }
        }

        // Well-known profile/system roots themselves are never targets.
        foreach (var protectedRoot in ProtectedRoots())
        {
            if (protectedRoot.Length > 0 && string.Equals(p, protectedRoot, StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = $"protected root itself ({protectedRoot})";
                return false;
            }
        }

        // M-9 (runtime half): the FINAL segment must never be sensitive user data. The
        // build-time validator keeps the catalog clean; this closes the gap for any
        // future rule that slips past review.
        var final = p.Split('\\').LastOrDefault(s => s.Length > 0);
        if (final is not null && SensitiveFinalSegments.Contains(final))
        {
            rejectReason = $"sensitive data folder is never a cleaning target ({final})";
            return false;
        }
        return true;
    }

    /// <summary>Audit M-9 deny list: profile data that cleaning must never touch,
    /// matched on the final path segment (case-insensitive).</summary>
    public static readonly HashSet<string> SensitiveFinalSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookies", "Login Data", "History", "Local Storage", "IndexedDB", "Service Worker",
        "Sessions", "Web Data", "Bookmarks", "Favicons",
        "Places.sqlite", "cookies.sqlite", "logins.json", "key4.db", "formhistory.sqlite",
        "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos",
    };

    private static bool IsShort83Name(string segment)
    {
        var tilde = segment.IndexOf('~');
        if (tilde <= 0) return false;
        var dot = segment.IndexOf('.', tilde);
        var stem = dot >= 0 ? segment[..dot] : segment;
        var ext = dot >= 0 ? segment[(dot + 1)..] : "";
        if (stem.Length > 8 || ext.Length > 3) return false;
        var digits = stem[(tilde + 1)..];
        return digits.Length > 0 && digits.All(char.IsAsciiDigit);
    }

    private static IEnumerable<string> ProtectedRoots()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        // the redirected target user's roots are protected the same way
        yield return Platform.UserContext.UserProfile;
        yield return Platform.UserContext.LocalAppData;
        yield return Platform.UserContext.RoamingAppData;
        yield return Path.GetDirectoryName(Platform.UserContext.UserProfile) ?? ""; // C:\Users
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    }

    /// <summary>The only cleaning targets allowed inside C:\Windows itself.</summary>
    public static IEnumerable<string> WindowsInternalTargets(string windir)
    {
        yield return Path.Combine(windir, "SoftwareDistribution", "Download");
        yield return Path.Combine(windir, "Temp");
        yield return Path.Combine(windir, "SystemTemp");
        yield return Path.Combine(windir, "ServiceProfiles", "NetworkService", "AppData", "Local",
            "Microsoft", "Windows", "DeliveryOptimization", "Cache");
    }

    /// <summary>W7: closed list of root-level system targets that the catalog may name. Matched
    /// by exact path or by a subpath below it; nothing else under the drive root is widened.</summary>
    public static IEnumerable<string> SystemRootTargets(string? systemDrive = null)
    {
        var drive = string.IsNullOrWhiteSpace(systemDrive)
            ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\')
            : systemDrive.TrimEnd('\\');
        yield return drive + @"\$WinREAgent";
        yield return drive + @"\$SysReset";
        yield return drive + @"\$Windows.~WS";
        yield return drive + @"\$GetCurrent";
        yield return drive + @"\ESD";
        yield return drive + @"\PerfLogs";
    }

    private static bool IsSystemRootTarget(string fullPath) =>
        SystemRootTargets().Any(t => fullPath.Equals(t, StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith(t + @"\", StringComparison.OrdinalIgnoreCase));
}
