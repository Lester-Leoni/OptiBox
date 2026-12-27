using Microsoft.Win32;
using Wc.Core.Platform;

namespace Wc.Core.Systems;

public enum CloudFileCategory
{
    Normal,
    LocalCloudFile,
    CloudPlaceholder,
    OfflineAttribute,
    UnknownReparse,
}

public sealed record CloudTreeNode(string Name, bool IsDirectory, int RawAttributes, long Bytes,
    IReadOnlyList<CloudTreeNode>? Children = null);

public sealed record CloudWalkStats(int FilesVisited, long LocalAvailableBytes, long CloudOnlyBytes,
    int LocalFiles, int CloudOnlyFiles, int UnknownReparseSkipped, bool DepthCapped, bool FileCapReached);

public sealed record CloudLocalFileItem(string Path, long Bytes, string CategoryLabel);

public sealed record CloudFolderSummary(string RootPath, string ProviderLabel, long LocalAvailableBytes,
    long CloudOnlyBytes, int FilesVisited, int LocalFiles, int CloudOnlyFiles, int UnknownReparseSkipped,
    bool Truncated, IReadOnlyList<CloudLocalFileItem> LargestLocalFiles);

/// <summary>Plan v3 S10: recall-free cloud footprint analyzer. Cloud placeholder files have
/// FILE_ATTRIBUTE_REPARSE_POINT (0x400) plus recall bits — ordinary "skip all reparse" rules would
/// miss OneDrive files completely. Here we NEVER open a FileStream on any file: only attributes and
/// logical Length from directory enumeration metadata are read, and reparse directories are never
/// entered. OptiBox never deletes anything from a cloud sync folder.</summary>
public static class CloudFootprintAnalyzer
{
    // From winnt.h:
    public const int FileAttributeReparsePoint = 0x00000400;          // FILE_ATTRIBUTE_REPARSE_POINT
    public const int FileAttributeOffline = 0x00001000;               // FILE_ATTRIBUTE_OFFLINE (FileAttributes.Offline)
    public const int FileAttributeRecallOnOpen = 0x00040000;          // FILE_ATTRIBUTE_RECALL_ON_OPEN
    public const int FileAttributeRecallOnDataAccess = 0x00400000;    // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
    public const int MaxDepth = 12;
    public const int MaxCloudFiles = 200_000;

    public static CloudFileCategory ClassifyCloudFile(int rawAttributes, bool insideSyncRoot = false)
    {
        var isReparse = (rawAttributes & FileAttributeReparsePoint) != 0;
        var offline = (rawAttributes & FileAttributeOffline) != 0;
        var recallOpen = (rawAttributes & FileAttributeRecallOnOpen) != 0;
        var recallData = (rawAttributes & FileAttributeRecallOnDataAccess) != 0;

        if (offline) return CloudFileCategory.OfflineAttribute;
        if (isReparse)
        {
            if (recallOpen || recallData) return CloudFileCategory.CloudPlaceholder;
            // Non-recall reparse outside a confirmed SyncRoot is treated as an unknown link/junction file:
            // skipped and NEVER opened. Inside a confirmed SyncRoot a hydrated cloud file can retain its
            // placeholder reparse tag after recall bits were cleared; we still read ONLY metadata length.
            return insideSyncRoot ? CloudFileCategory.LocalCloudFile : CloudFileCategory.UnknownReparse;
        }
        return insideSyncRoot ? CloudFileCategory.LocalCloudFile : CloudFileCategory.Normal;
    }

    public static bool IsLocalAvailableCategory(CloudFileCategory c) =>
        c is CloudFileCategory.LocalCloudFile or CloudFileCategory.Normal;

    /// <summary>Pure root validation: rejects C:\, the whole user profile root, C:\Windows and anything
    /// inside Windows, UNC, relative paths and '..' segments. directoryExists is an injectable seam.</summary>
    public static bool IsValidSyncRootPath(string? path, Func<string, bool>? directoryExists = null,
        string? windowsDir = null, string? userProfile = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var raw = path.Replace('/', '\\');
        if (raw.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (!Path.IsPathFullyQualified(path)) return false;
        if (raw.Split('\\').Any(s => s is ".." or ".")) return false;

        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); } catch { return false; }
        var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? "");
        if (root.Length == 0 || string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return false;

        var win = Path.TrimEndingDirectorySeparator(windowsDir ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (win.Length > 0 && (string.Equals(full, win, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))) return false;

        var prof = Path.TrimEndingDirectorySeparator(userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (prof.Length > 0 && string.Equals(full, prof, StringComparison.OrdinalIgnoreCase)) return false;

        try { return (directoryExists ?? Directory.Exists)(full); } catch { return false; }
    }

    /// <summary>Read-only discovery of registered Cloud Files SyncRoots in HKCU SyncRootManager.
    /// Reads string values exclusively from UserSyncRoots subkeys (preferring the current user SID),
    /// expanding %ENV% only. No DLL resources are resolved (strings starting with '@' are skipped).</summary>
    public static IReadOnlyList<(string ProviderId, string Path)> ReadRegisteredSyncRoots()
    {
        var result = new List<(string, string)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentSid = UserContext.CurrentProcessSid();
        try
        {
            using var manager = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager");
            if (manager is null) return [];
            foreach (var nsId in manager.GetSubKeyNames().Take(64))
            {
                try
                {
                    using var nsKey = manager.OpenSubKey(nsId);
                    if (nsKey is null) continue;
                    var candidates = new List<string>();
                    using (var usr = nsKey.OpenSubKey("UserSyncRoots"))
                    {
                        if (usr is not null) CollectUserSyncRootValues(usr, currentSid, candidates);
                    }

                    foreach (var raw in candidates)
                    {
                        if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart().StartsWith('@')) continue;
                        var expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
                        if (!IsValidSyncRootPath(expanded)) continue;
                        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
                        if (!seenPaths.Add(full)) continue;
                        var label = Path.GetFileName(full);
                        if (string.IsNullOrWhiteSpace(label)) label = nsId.Split('!')[0];
                        result.Add((label.Length > 0 ? label : nsId, full));
                        if (result.Count >= 32) return result;
                    }
                }
                catch { /* skip broken namespace entry */ }
            }
        }
        catch { }
        return result;
    }

    private static void CollectUserSyncRootValues(RegistryKey key, string currentSid, List<string> sink)
    {
        var names = key.GetValueNames();
        var sidMatches = names.Where(n => !string.IsNullOrEmpty(currentSid)
            && string.Equals(n, currentSid, StringComparison.OrdinalIgnoreCase)).ToArray();
        var chosen = sidMatches.Length > 0 ? sidMatches : names;
        foreach (var name in chosen)
        {
            try
            {
                var kind = key.GetValueKind(name);
                if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)) continue;
                if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string s)
                    sink.Add(s);
            }
            catch { }
        }
    }

    /// <summary>Pure model-tree walker (unit-tested without touching real cloud directories).
    /// Reparse directories are NEVER entered; depth above maxDepth is not descended; file cap stops counting.</summary>
    public static CloudWalkStats WalkModel(CloudTreeNode root, int maxDepth = MaxDepth,
        int maxFiles = MaxCloudFiles, CancellationToken ct = default)
    {
        var filesVisited = 0;
        long localBytes = 0, cloudBytes = 0;
        var localFiles = 0;
        var cloudOnlyFiles = 0;
        var skippedUnknown = 0;
        var depthCapped = false;
        var fileCapReached = false;

        var stack = new Stack<(CloudTreeNode Node, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (node, depth) = stack.Pop();
            if (node is null) continue;

            if (node.IsDirectory)
            {
                if ((node.RawAttributes & FileAttributeReparsePoint) != 0) continue; // never follow reparse dirs
                if (depth >= maxDepth)
                {
                    if (node.Children is { Count: > 0 }) depthCapped = true;
                    continue;
                }
                if (node.Children is { Count: > 0 })
                    for (var i = node.Children.Count - 1; i >= 0; i--)
                        stack.Push((node.Children[i], depth + 1));
                continue;
            }

            if (filesVisited >= maxFiles) { fileCapReached = true; continue; }
            var cat = ClassifyCloudFile(node.RawAttributes, insideSyncRoot: true);
            if (cat == CloudFileCategory.UnknownReparse) { skippedUnknown++; continue; }
            filesVisited++;
            var sz = Math.Max(0, node.Bytes);
            if (IsLocalAvailableCategory(cat)) { localBytes += sz; localFiles++; }
            else { cloudBytes += sz; cloudOnlyFiles++; }
        }
        return new CloudWalkStats(filesVisited, localBytes, cloudBytes, localFiles, cloudOnlyFiles, skippedUnknown, depthCapped, fileCapReached);
    }

    /// <summary>Live recall-free scan of one sync root: reads ONLY FileSystemInfo attributes and cached
    /// directory-index Length — never opens a FileStream, never traverses reparse directories.</summary>
    public static CloudFolderSummary ScanSyncRoot(string rootPath, string? providerLabel = null, CancellationToken ct = default)
    {
        if (!IsValidSyncRootPath(rootPath))
            throw new ArgumentException("Invalid or unsafe cloud sync root path.", nameof(rootPath));
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));

        long localBytes = 0, cloudBytes = 0;
        var filesVisited = 0;
        var localFiles = 0;
        var cloudOnlyFiles = 0;
        var skippedUnknown = 0;
        var truncated = false;
        var topLocal = new List<(string Path, long Bytes)>();

        // AttributesToSkip = 0 is deliberate: cloud placeholders CARRY ReparsePoint and must be seen.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };

        var dirs = new Stack<(string Full, int Depth)>();
        dirs.Push((fullRoot, 0));
        while (dirs.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = dirs.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                if ((filesVisited & 0x1FF) == 0) ct.ThrowIfCancellationRequested();
                var raw = (int)entry.Attributes;
                if (entry is DirectoryInfo di)
                {
                    if ((raw & FileAttributeReparsePoint) != 0) continue; // NEVER descend reparse dirs
                    if (depth >= MaxDepth) { truncated = true; continue; }
                    dirs.Push((di.FullName, depth + 1));
                    continue;
                }

                if (filesVisited >= MaxCloudFiles) { truncated = true; break; }
                var cat = ClassifyCloudFile(raw, insideSyncRoot: true);
                if (cat == CloudFileCategory.UnknownReparse) { skippedUnknown++; continue; }

                long len = 0;
                try { if (entry is FileInfo fi) len = fi.Length; } catch { len = 0; }
                filesVisited++;
                if (IsLocalAvailableCategory(cat))
                {
                    localFiles++;
                    localBytes += len;
                    if (len > 0)
                    {
                        var item = (entry.FullName, len);
                        if (topLocal.Count < 30 || len >= topLocal[^1].Bytes)
                        {
                            var pos = 0;
                            while (pos < topLocal.Count && topLocal[pos].Bytes >= len) pos++;
                            topLocal.Insert(pos, item);
                            if (topLocal.Count > 30) topLocal.RemoveAt(topLocal.Count - 1);
                        }
                    }
                }
                else { cloudOnlyFiles++; cloudBytes += len; }
            }
            if (filesVisited >= MaxCloudFiles) { truncated = true; break; }
        }

        var topItems = topLocal.Select(x => new CloudLocalFileItem(x.Path, x.Bytes, Loc.Tr("доступно локально (≈)"))).ToArray();
        return new CloudFolderSummary(fullRoot, providerLabel ?? Path.GetFileName(fullRoot), localBytes, cloudBytes,
            filesVisited, localFiles, cloudOnlyFiles, skippedUnknown, truncated, topItems);
    }

    /// <summary>Quick metadata-only probe (maxEntries cap) used to verify a user-picked folder
    /// actually contains Cloud Files items before treating it as an облачная папка.</summary>
    public static bool ContainsCloudAttributes(string folderPath, int maxEntries = 5000)
        => SampleCloudAttributes(folderPath, maxEntries) == CloudSample.Found;

    internal enum CloudSample { NoneFound, Incomplete, Found }

    internal static CloudSample SampleCloudAttributes(string folderPath, int maxEntries)
    {
        var incomplete = false;
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath) || SafeFileOps.IsReparsePoint(folderPath))
            return CloudSample.Incomplete;
        var opt = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((folderPath, 0));
        var count = 0;
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            try
            {
                foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opt))
                {
                    var raw = (int)e.Attributes;
                    if ((raw & (FileAttributeOffline | FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0)
                        return CloudSample.Found;
                    if (e is DirectoryInfo di)
                    {
                        if ((raw & FileAttributeReparsePoint) != 0 || depth >= 2) incomplete = true;
                        else stack.Push((di.FullName, depth + 1));
                    }
                    if (++count >= maxEntries) return CloudSample.Incomplete;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { incomplete = true; }
        }
        return incomplete ? CloudSample.Incomplete : CloudSample.NoneFound;
    }
}
