using System.Security.Cryptography;
using Wc.Core.Platform;

namespace Wc.Core.Status;

public sealed record DuplicateGroup(long FileSizeBytes, string Sha256Hex, IReadOnlyList<string> Paths)
{
    public long ReclaimableBytes => Paths.Count > 1 ? FileSizeBytes * (Paths.Count - 1) : 0;
}

public sealed record DuplicateScanResult(
    IReadOnlyList<DuplicateGroup> Groups,
    int ScannedFiles,
    bool Truncated)
{
    public long TotalReclaimableBytes => Groups.Sum(g => g.ReclaimableBytes);
}

/// <summary>
/// Read-only exact duplicate file detector: size -> 4 KB prefix SHA-256 -> full SHA-256.
/// Strictly skips reparse points and never deletes or modifies any file.
/// </summary>
public static class DuplicateFinder
{
    private const int PartialHashBytes = 4096;

    public static DuplicateScanResult Find(
        string rootDir,
        long minBytes = 1,
        int maxFiles = 20_000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            return new([], 0, false);

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(rootDir);
        }
        catch
        {
            return new([], 0, false);
        }

        if (fullRoot.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(fullRoot))
            return new([], 0, false);
        if (HasReparsePointAncestor(fullRoot))
            return new([], 0, false);

        var bySize = new Dictionary<long, List<string>>();
        var pending = new Stack<string>();
        pending.Push(fullRoot);
        var scanned = 0;
        var visitedEntries = 0;
        var maxVisitedEntries = Math.Max(maxFiles * 5, 100_000);
        var truncated = false;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            try
            {
                if (SafeFileOps.IsReparsePoint(dir)) continue;
                var dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
                if (string.Equals(dirName, "$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dirName, "System Volume Information", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++visitedEntries > maxVisitedEntries || scanned >= maxFiles) { truncated = true; break; }
                    try
                    {
                        var info = new FileInfo(file);
                        if ((info.Attributes & (FileAttributes.ReparsePoint | SafeFileOps.RemoteContentAttributes)) != 0)
                            continue;
                        if (info.Length < minBytes) continue;
                        scanned++;
                        if (!bySize.TryGetValue(info.Length, out var list))
                            bySize[info.Length] = list = [];
                        list.Add(info.FullName);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (truncated) break;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (++visitedEntries > maxVisitedEntries) { truncated = true; break; }
                    if (!SafeFileOps.IsReparsePoint(sub))
                        pending.Push(sub);
                }
                if (truncated) break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var groups = new List<DuplicateGroup>();
        foreach (var (size, paths) in bySize)
        {
            if (paths.Count < 2) continue;
            cancellationToken.ThrowIfCancellationRequested();

            var byPartial = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var p in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryComputeHash(p, size, PartialHashBytes, cancellationToken) is { } ph)
                {
                    if (!byPartial.TryGetValue(ph, out var list))
                        byPartial[ph] = list = [];
                    list.Add(p);
                }
            }

            foreach (var partialGroup in byPartial.Values)
            {
                if (partialGroup.Count < 2) continue;
                var byFull = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var p in partialGroup)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryComputeHash(p, size, maxBytes: null, cancellationToken) is { } fh)
                    {
                        if (!byFull.TryGetValue(fh, out var list))
                            byFull[fh] = list = [];
                        list.Add(p);
                    }
                }
                foreach (var (hash, dupes) in byFull)
                {
                    if (dupes.Count >= 2)
                    {
                        dupes.Sort(StringComparer.OrdinalIgnoreCase);
                        groups.Add(new(size, hash, dupes));
                    }
                }
            }
        }

        return new(
            groups.OrderByDescending(g => g.ReclaimableBytes).ToArray(),
            scanned,
            truncated);
    }

    private static bool HasReparsePointAncestor(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return true;
        var current = Path.TrimEndingDirectorySeparator(fullPath);
        var rootTrimmed = Path.TrimEndingDirectorySeparator(root);
        while (!string.IsNullOrEmpty(current) && !string.Equals(current, rootTrimmed, StringComparison.OrdinalIgnoreCase))
        {
            if (SafeFileOps.IsReparsePoint(current)) return true;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = Path.TrimEndingDirectorySeparator(parent);
        }
        return false;
    }

    private static string? TryComputeHash(string path, long expectedSize, int? maxBytes, CancellationToken ct)
    {
        try
        {
            using var fs = SafeFileOps.OpenLocalRead(path);
            if (fs.Length != expectedSize) return null;
            if (maxBytes is { } limit)
            {
                var toRead = (int)Math.Min(fs.Length, limit);
                var buffer = new byte[toRead];
                var read = fs.ReadAtLeast(buffer, toRead, throwOnEndOfStream: false);
                return Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read)));
            }
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunk = new byte[64 * 1024];
            int n;
            while ((n = fs.Read(chunk, 0, chunk.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hasher.AppendData(chunk, 0, n);
            }
            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
