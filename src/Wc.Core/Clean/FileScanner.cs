namespace Wc.Core.Clean;

/// <summary>One file found by a scan.</summary>
public sealed record ScannedFile(string Path, long Length, DateTime LastWriteUtc);

/// <summary>
/// Recursive file enumeration for cleaning rules: skips ALL reparse points (junctions
/// and symlinks are never followed - the All Users → ProgramData forever-loop guard),
/// applies the rule's age filter and user exclusions, caps the result set.
/// Uses FileSystemInfo enumeration, so attributes/size/time come from the directory
/// listing itself (no extra per-file system call).
/// </summary>
public static class FileScanner
{
    public const int MaxFiles = 250_000; // Kudu MAX_RECENCY_ITEMS-style cap (whole scan)

    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = false,     // manual stack: reparse dirs are never entered
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <param name="maxFiles">Remaining budget for this call (the engine shares one cap across all rules).</param>
    public static (List<ScannedFile> Files, bool Truncated) Scan(
        string root,
        int minAgeDays,
        IReadOnlyCollection<string>? exclusionPrefixes = null,
        int maxFiles = MaxFiles,
        Func<bool>? cancelled = null, FileAttributes skipAttributes = 0)
    {
        var files = new List<ScannedFile>();
        if (maxFiles <= 0) return (files, true);
        if (!Directory.Exists(root)) return (files, false);

        var rootInfo = new DirectoryInfo(Path.GetFullPath(root));
        if (rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)) return (files, false); // never follow, even at the root

        var cutoff = DateTime.UtcNow.AddDays(-minAgeDays);
        var options = skipAttributes == 0 ? Options : new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | skipAttributes,
        };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(rootInfo);

        while (pending.Count > 0)
        {
            if (cancelled?.Invoke() == true) return (files, false);
            var dir = pending.Pop();
            IEnumerator<FileSystemInfo> it;
            try { it = dir.EnumerateFileSystemInfos("*", options).GetEnumerator(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException) { continue; }

            using (it)
            {
                while (true)
                {
                    if (cancelled?.Invoke() == true) return (files, false);
                    FileSystemInfo info;
                    try
                    {
                        if (!it.MoveNext()) break;
                        info = it.Current;
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
                    {
                        break; // directory vanished or became unreadable mid-listing
                    }

                    if ((info.Attributes & options.AttributesToSkip) != 0
                        || PathPrefix.IsUnderAny(info.FullName, exclusionPrefixes)) continue;
                    if (info is DirectoryInfo d)
                    {
                        pending.Push(d);
                        continue;
                    }
                    if (info is not FileInfo f) continue;

                    if (minAgeDays > 0 && f.LastWriteTimeUtc > cutoff) continue; // fresh files protected
                    if (files.Count >= maxFiles) return (files, true);
                    files.Add(new ScannedFile(f.FullName, f.Length, f.LastWriteTimeUtc));
                }
            }
        }
        return (files, false);
    }
}

/// <summary>Prefix matching on path-segment boundaries: "C:\Foo" covers "C:\Foo\x"
/// but NOT "C:\FooBar".</summary>
public static class PathPrefix
{
    public static bool IsUnder(string path, string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return false;
        var p = prefix.Replace('/', '\\').TrimEnd('\\');
        if (p.Length == 0) return false;
        if (!path.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length == p.Length || path[p.Length] == '\\';
    }

    public static bool IsUnderAny(string path, IReadOnlyCollection<string>? prefixes)
    {
        if (prefixes is null || prefixes.Count == 0) return false;
        foreach (var prefix in prefixes)
            if (IsUnder(path, prefix)) return true;
        return false;
    }
}
